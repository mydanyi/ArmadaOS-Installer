// Adapted from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/EdlToolchain.cs,
// GPL-3.0-or-later). The staging discipline is carried over: one fresh GUID directory, manifest
// as the first archive entry, strict outer-entry allowlist, per-file length and SHA-256 checks,
// and removal of the owned directory on failure or dispose. The fixed compiled-in pins were
// replaced by the manifest itself plus the device profile's reviewed loader materials.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// Staged, fully verified EDL toolchain. The loader owns exactly one fresh <c>edl-toolchain-GUID</c>
/// directory beneath the caller's explicit work root. It never launches processes, touches devices,
/// downloads anything or modifies its source archive.
/// </summary>
public sealed class EdlToolchain : IDisposable
{
    private const string ManifestEntryName = "manifest.json";
    private const string StagingDirectoryPrefix = "edl-toolchain-";
    private const string PlatformId = "windows-x64";
    private const int ManifestSchemaVersion = 1;
    private const long MaxEntryBytes = 512L * 1024 * 1024;
    private const int MaxArchiveEntries = 256;

    private static readonly string[] RequiredRoles = { "client", "usbLibrary" };

    private readonly string _stagingDirectory;
    private bool _disposed;

    private EdlToolchain(
        string stagingDirectory,
        string clientPath,
        string usbLibraryPath,
        string firehosePath,
        string profileId,
        string model,
        string hardwareId,
        DeviceProfile profile)
    {
        _stagingDirectory = stagingDirectory;
        ClientPath = clientPath;
        UsbLibraryPath = usbLibraryPath;
        FirehosePath = firehosePath;
        ProfileId = profileId;
        Model = model;
        HardwareId = hardwareId;
        Profile = profile;
    }

    public string ClientPath { get; }
    public string UsbLibraryPath { get; }
    public string FirehosePath { get; }
    public string StagingDirectory => _stagingDirectory;
    public string ProfileId { get; }
    public string Model { get; }
    public string HardwareId { get; }
    public DeviceProfile Profile { get; }

    /// <summary>
    /// Stages the toolchain archive. The archive's first entry must be <c>manifest.json</c>; every
    /// remaining entry must be claimed by the manifest, must match its declared length and SHA-256,
    /// and loader roles must additionally match the reviewed pins carried by the device profile.
    /// </summary>
    public static async Task<EdlToolchain> LoadAsync(
        Stream archive,
        DeviceProfile profile,
        string workRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(profile);
        profile.RequireComplete();

        if (string.IsNullOrWhiteSpace(workRoot))
        {
            throw new ArgumentException("An explicit, non-blank work root directory is required.", nameof(workRoot));
        }

        if (!archive.CanRead || !archive.CanSeek)
        {
            throw new ArgumentException(
                "The archive stream must be readable and seekable; the caller retains ownership of it.",
                nameof(archive));
        }

        cancellationToken.ThrowIfCancellationRequested();

        using ZipArchive zipArchive = new(archive, ZipArchiveMode.Read, leaveOpen: true);
        Dictionary<string, ZipArchiveEntry> outerEntries = IndexOuterEntries(zipArchive);

        ToolchainManifest manifest = ReadManifest(outerEntries);
        ValidateManifest(manifest, profile, outerEntries);

        string stagingDirectory = Path.Combine(
            Path.GetFullPath(workRoot),
            StagingDirectoryPrefix + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(stagingDirectory);

            foreach (ToolchainManifestEntry entry in manifest.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ExtractOneAsync(outerEntries[entry.Path], entry, stagingDirectory, cancellationToken)
                    .ConfigureAwait(false);
            }

            string clientPath = StagedPath(stagingDirectory, RolePath(manifest, "client"));
            string usbLibraryPath = StagedPath(stagingDirectory, RolePath(manifest, "usbLibrary"));
            string firehosePath = StagedPath(stagingDirectory, profile.LoaderEntryPath);

            return new EdlToolchain(
                stagingDirectory,
                clientPath,
                usbLibraryPath,
                firehosePath,
                manifest.ProfileId,
                manifest.Model,
                manifest.HardwareId,
                profile);
        }
        catch
        {
            TryDeleteOwnedDirectory(stagingDirectory);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TryDeleteOwnedDirectory(_stagingDirectory);
    }

    // ------------------------------------------------------------------ manifest

    private sealed record ToolchainManifestEntry(string Role, string Path, long Bytes, string Sha256);

    private sealed record ToolchainManifest(
        int SchemaVersion,
        string Platform,
        string ProfileId,
        string Model,
        string HardwareId,
        IReadOnlyList<ToolchainManifestEntry> Entries);

    private static Dictionary<string, ZipArchiveEntry> IndexOuterEntries(ZipArchive zipArchive)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ZipArchiveEntry entry in zipArchive.Entries)
        {
            string name = entry.FullName;

            if (name.Length == 0)
            {
                throw new InvalidDataException("The archive contains an entry with an empty name.");
            }

            if (!seenNames.Add(name))
            {
                throw new InvalidDataException(
                    "The archive contains a duplicate or case-colliding entry '" + name + "'.");
            }

            if (name.EndsWith("/", StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "The archive entry '" + name + "' is a directory entry, which is not allowed.");
            }

            ValidateRelativePath(name);

            if (entry.Length > MaxEntryBytes)
            {
                throw new InvalidDataException(
                    "The archive entry '" + name + "' exceeds the " + MaxEntryBytes + "-byte limit.");
            }

            entries.Add(name, entry);
        }

        if (entries.Count == 0)
        {
            throw new InvalidDataException("The toolchain archive is empty.");
        }

        if (entries.Count > MaxArchiveEntries)
        {
            throw new InvalidDataException("The toolchain archive carries too many entries.");
        }

        return entries;
    }

    private static void ValidateRelativePath(string name)
    {
        if (name.StartsWith("/", StringComparison.Ordinal) || name.StartsWith('\\') ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.Contains(':') || name.Split('/').Any(part => part.Length == 0))
        {
            throw new InvalidDataException(
                "The archive entry '" + name + "' is not a safe relative path.");
        }
    }

    private static ToolchainManifest ReadManifest(Dictionary<string, ZipArchiveEntry> outerEntries)
    {
        if (!outerEntries.TryGetValue(ManifestEntryName, out ZipArchiveEntry? manifestEntry))
        {
            throw new InvalidDataException(
                "The toolchain archive does not carry a '" + ManifestEntryName + "' entry.");
        }

        using Stream stream = manifestEntry.Open();
        using var reader = new StreamReader(stream);
        string json = reader.ReadToEnd();

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };

        ToolchainManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ToolchainManifest>(json, options)
                ?? throw new InvalidDataException("The toolchain manifest is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The toolchain manifest is not valid JSON.", exception);
        }

        if (manifest.SchemaVersion != ManifestSchemaVersion)
        {
            throw new InvalidDataException(
                "The toolchain manifest schema version " + manifest.SchemaVersion +
                " is not supported (expected " + ManifestSchemaVersion + ").");
        }

        if (!string.Equals(manifest.Platform, PlatformId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The toolchain manifest platform '" + manifest.Platform + "' is not '" + PlatformId + "'.");
        }

        if (manifest.Entries is null || manifest.Entries.Count == 0)
        {
            throw new InvalidDataException("The toolchain manifest lists no entries.");
        }

        var roles = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ToolchainManifestEntry entry in manifest.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Role) || !roles.Add(entry.Role))
            {
                throw new InvalidDataException(
                    "The toolchain manifest carries a missing or duplicate role '" + entry.Role + "'.");
            }

            if (string.IsNullOrWhiteSpace(entry.Path) || !paths.Add(entry.Path))
            {
                throw new InvalidDataException(
                    "The toolchain manifest carries a missing or duplicate path '" + entry.Path + "'.");
            }

            if (entry.Bytes <= 0 || entry.Bytes > MaxEntryBytes)
            {
                throw new InvalidDataException(
                    "The toolchain manifest entry '" + entry.Path + "' declares an unusable length.");
            }

            if (!IsSha256Hex(entry.Sha256))
            {
                throw new InvalidDataException(
                    "The toolchain manifest entry '" + entry.Path + "' declares an unusable SHA-256.");
            }

            ValidateRelativePath(entry.Path);
        }

        foreach (string required in RequiredRoles)
        {
            if (!roles.Contains(required))
            {
                throw new InvalidDataException(
                    "The toolchain manifest is missing the required role '" + required + "'.");
            }
        }

        return manifest;
    }

    private static void ValidateManifest(
        ToolchainManifest manifest,
        DeviceProfile profile,
        Dictionary<string, ZipArchiveEntry> outerEntries)
    {
        if (!string.Equals(manifest.ProfileId, profile.ProfileId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The toolchain manifest profile id '" + manifest.ProfileId +
                "' does not match the selected profile '" + profile.ProfileId + "'.");
        }

        if (!string.Equals(manifest.Model, profile.Model, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The toolchain manifest model '" + manifest.Model +
                "' does not match the selected profile model '" + profile.Model + "'.");
        }

        if (!string.Equals(manifest.HardwareId, profile.FullHardwareId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The toolchain manifest hardware id '" + manifest.HardwareId +
                "' does not match the selected profile hardware id '" + profile.FullHardwareId + "'.");
        }

        foreach (ToolchainManifestEntry entry in manifest.Entries)
        {
            if (!outerEntries.TryGetValue(entry.Path, out ZipArchiveEntry? archiveEntry))
            {
                throw new InvalidDataException(
                    "The toolchain manifest entry '" + entry.Path + "' is not present in the archive.");
            }

            if (archiveEntry.Length != entry.Bytes)
            {
                throw new InvalidDataException(
                    "The archive entry '" + entry.Path + "' is " + archiveEntry.Length +
                    " bytes, but the manifest declares " + entry.Bytes + ".");
            }
        }

        // Loader materials are reviewed evidence: the manifest must restate the profile's pins exactly.
        foreach (DeviceLoaderMaterial material in profile.Materials)
        {
            ToolchainManifestEntry? entry = manifest.Entries.FirstOrDefault(candidate =>
                string.Equals(candidate.Role, material.Role, StringComparison.Ordinal));

            if (entry is null)
            {
                throw new InvalidDataException(
                    "The toolchain manifest is missing the reviewed loader role '" + material.Role + "'.");
            }

            if (!string.Equals(entry.Path, material.RelativePath, StringComparison.Ordinal) ||
                entry.Bytes != material.Bytes ||
                !string.Equals(entry.Sha256, material.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "The toolchain manifest entry for loader role '" + material.Role +
                    "' does not match the reviewed pins of the device profile.");
            }
        }
    }

    private static string RolePath(ToolchainManifest manifest, string role)
    {
        ToolchainManifestEntry? entry = manifest.Entries.FirstOrDefault(candidate =>
            string.Equals(candidate.Role, role, StringComparison.Ordinal));

        return entry is null
            ? throw new InvalidDataException("The toolchain manifest is missing the role '" + role + "'.")
            : entry.Path;
    }

    // ------------------------------------------------------------------ extraction

    private static async Task ExtractOneAsync(
        ZipArchiveEntry archiveEntry,
        ToolchainManifestEntry manifestEntry,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        string targetPath = StagedPath(stagingDirectory, manifestEntry.Path);

        // The manifest may nest payloads below directories that do not exist yet.
        string? targetDirectory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
        }

        await using (Stream source = archiveEntry.Open())
        await using (FileStream target = new(
            targetPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous))
        {
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        using FileStream verify = new(targetPath, FileMode.Open, FileAccess.Read, FileShare.None);
        if (verify.Length != manifestEntry.Bytes)
        {
            throw new InvalidDataException(
                "The staged file '" + manifestEntry.Path + "' is " + verify.Length +
                " bytes, expected " + manifestEntry.Bytes + ".");
        }

        string actual = Sha256Text.HexOfStream(verify);
        if (!string.Equals(actual, manifestEntry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The staged file '" + manifestEntry.Path + "' has SHA-256 " + actual +
                ", expected " + manifestEntry.Sha256 + ".");
        }
    }

    private static string StagedPath(string stagingDirectory, string relativePath) =>
        Path.GetFullPath(Path.Combine(stagingDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static void TryDeleteOwnedDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // The staging directory is disposable cache; a locked file must not mask the original error.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } &&
        value.All(character => char.IsAsciiHexDigit(character));
}
