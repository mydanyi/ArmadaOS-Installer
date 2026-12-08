using System.IO.Compression;
using System.Security.Cryptography;

namespace ArmadaInstaller.Core.Recovery;

/// <summary>A verified single-file backup container. The payload chunks inside remain GZip streams.</summary>
public sealed record BackupPackageInfo(
    string Path,
    long Bytes,
    string Sha256,
    int EntryCount);

/// <summary>
/// Packages one complete <see cref="BackupCapturer"/> directory as a single ZIP file. Chunks are already
/// GZip-compressed, so the outer ZIP stores them without a second compression pass. The package is reopened
/// and every member is compared with the source length and SHA-256 before the final file name is published.
/// Restore extraction accepts only the same flat, stored layout; <see cref="RestoreFlow"/> still performs the
/// complete manifest, chunk and same-device verification afterwards.
/// </summary>
public static class BackupPackage
{
    private const int CopyBufferBytes = 1024 * 1024;
    private const string ManifestName = "manifest.json";
    private const string SidecarName = "manifest.json.sha256";

    public static async Task<BackupPackageInfo> CreateAsync(
        string backupDirectory,
        string? packagePath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            throw new DirectoryNotFoundException(CoreLocalization.T("Backup.PackageSourceDirectoryMissing"));
        }

        string directory = Path.GetFullPath(backupDirectory);
        BackupManifest manifest = BackupManifest.LoadFrom(directory);
        var names = new List<string> { ManifestName, SidecarName };
        names.AddRange(manifest.Chunks.Select(chunk => chunk.File).OrderBy(name => name, StringComparer.Ordinal));

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            ValidateFlatName(name);
            if (!unique.Add(name))
            {
                throw new InvalidDataException(CoreLocalization.T("Backup.DuplicateMemberName", name));
            }
        }

        if (Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly).Any())
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.PackageContainsSubdirectories"));
        }

        var actual = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actual.SetEquals(unique))
        {
            string[] missing = unique.Except(actual, StringComparer.OrdinalIgnoreCase).ToArray();
            string[] extra = actual.Except(unique, StringComparer.OrdinalIgnoreCase).ToArray();
            string separator = CoreLocalization.T("Backup.ListSeparator");
            throw new InvalidDataException(CoreLocalization.T(
                "Backup.PackageInventoryMismatch",
                string.Join(separator, missing),
                string.Join(separator, extra)));
        }

        packagePath ??= Path.Combine(
            Directory.GetParent(directory)?.FullName
                ?? throw new InvalidDataException(CoreLocalization.T("Backup.ParentDirectoryMissing")),
            new DirectoryInfo(directory).Name + ".zip");
        packagePath = Path.GetFullPath(packagePath);
        string partPath = packagePath + ".part";
        if (File.Exists(packagePath) || File.Exists(partPath))
        {
            throw new IOException(CoreLocalization.T("Backup.PackageTargetExists", packagePath));
        }

        var sourceEvidence = new Dictionary<string, (long Bytes, string Sha256)>(StringComparer.Ordinal);
        await using (FileStream package = new(
            partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string name in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string sourcePath = Path.Combine(directory, name);
                    if ((File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidDataException(CoreLocalization.T("Backup.MemberIsReparsePoint", name));
                    }

                    await using FileStream source = new(
                        sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                    await using Stream target = entry.Open();
                    sourceEvidence.Add(name, await CopyAndHashAsync(source, target, cancellationToken).ConfigureAwait(false));
                }
            }

            await package.FlushAsync(cancellationToken).ConfigureAwait(false);
            package.Flush(true);
        }

        await VerifyPackageAsync(partPath, sourceEvidence, cancellationToken).ConfigureAwait(false);
        long packageBytes = new FileInfo(partPath).Length;
        string packageSha256;
        await using (FileStream package = new(
            partPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            byte[] hash = await SHA256.HashDataAsync(package, cancellationToken).ConfigureAwait(false);
            packageSha256 = Convert.ToHexStringLower(hash);
        }

        File.Move(partPath, packagePath);
        return new BackupPackageInfo(
            packagePath, packageBytes, packageSha256, sourceEvidence.Count);
    }

    /// <summary>Extracts an app-produced package into a new, task-owned restore work directory.</summary>
    public static async Task<string> ExtractAsync(
        string packagePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            throw new FileNotFoundException(CoreLocalization.T("Backup.ZipFileMissing"), packagePath);
        }

        if ((File.GetAttributes(packagePath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.ZipIsReparsePoint"));
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory) || Directory.Exists(destinationDirectory))
        {
            throw new IOException(CoreLocalization.T("Backup.ExtractionTargetMustBeNew"));
        }

        string destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        try
        {
            await using FileStream package = new(
                Path.GetFullPath(packagePath), FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(package, ZipArchiveMode.Read);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateFlatName(entry.FullName);
                if (!names.Add(entry.FullName))
                {
                    throw new InvalidDataException(CoreLocalization.T("Backup.ZipDuplicateMember", entry.FullName));
                }
                if (entry.Length <= 0 || entry.CompressedLength != entry.Length)
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Backup.ZipMemberStorageInvalid", entry.FullName));
                }

                string outputPath = Path.Combine(destination, entry.FullName);
                await using Stream input = entry.Open();
                await using FileStream output = new(
                    outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await input.CopyToAsync(output, CopyBufferBytes, cancellationToken).ConfigureAwait(false);
                if (output.Length != entry.Length)
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Backup.ZipMemberLengthMismatch", entry.FullName));
                }
            }

            if (!names.Contains(ManifestName) || !names.Contains(SidecarName))
            {
                throw new InvalidDataException(CoreLocalization.T("Backup.ZipManifestOrSidecarMissing"));
            }

            return destination;
        }
        catch
        {
            try
            {
                Directory.Delete(destination, recursive: true);
            }
            catch
            {
                // Keep any extraction that could not be removed; it is never accepted as a restore source.
            }

            throw;
        }
    }

    private static async Task VerifyPackageAsync(
        string packagePath,
        IReadOnlyDictionary<string, (long Bytes, string Sha256)> sourceEvidence,
        CancellationToken cancellationToken)
    {
        await using FileStream package = new(
            packagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(package, ZipArchiveMode.Read);
        if (archive.Entries.Count != sourceEvidence.Count)
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.ZipEntryCountMismatch"));
        }

        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateFlatName(entry.FullName);
            if (!entries.TryAdd(entry.FullName, entry))
            {
                throw new InvalidDataException(CoreLocalization.T("Backup.ZipDuplicateMember", entry.FullName));
            }
        }

        foreach ((string name, (long bytes, string sha256)) in sourceEvidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(name, out ZipArchiveEntry? entry) ||
                entry.Length != bytes || entry.CompressedLength != bytes)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Backup.ZipMemberLengthOrStorageMismatch", name));
            }

            await using Stream content = entry.Open();
            byte[] hash = await SHA256.HashDataAsync(content, cancellationToken).ConfigureAwait(false);
            if (!Convert.ToHexStringLower(hash).Equals(sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(CoreLocalization.T("Backup.ZipMemberHashMismatch", name));
            }
        }
    }

    private static async Task<(long Bytes, string Sha256)> CopyAndHashAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[CopyBufferBytes];
        long total = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total = checked(total + read);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static void ValidateFlatName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.Contains('/') || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal) ||
            name.Contains(':') || Path.IsPathRooted(name))
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.UnsafeMemberName", name));
        }
    }
}
