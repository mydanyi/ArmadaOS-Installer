using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ArmadaInstaller.Core.Edl;

/// <summary>How the trusted profile reaches Firehose: one bundled loader or a Sahara XML program set.</summary>
public enum EdlLoaderKind
{
    Single,
    SaharaXml,
}

/// <summary>
/// One reviewed loader payload of a trusted EDL profile. Metadata only: nothing here is read from,
/// staged into or uploaded to a device.
/// </summary>
public sealed class DeviceLoaderMaterial
{
    public DeviceLoaderMaterial(string role, uint? imageId, string relativePath, long bytes, string sha256)
    {
        Role = role;
        ImageId = imageId;
        RelativePath = relativePath;
        Bytes = bytes;
        Sha256 = sha256;
    }

    /// <summary>Logical role, for example <c>firehose</c> or a numbered loader image.</summary>
    public string Role { get; }

    /// <summary>Programmer image id when the payload declares one; null for the Sahara XML itself.</summary>
    public uint? ImageId { get; }

    /// <summary>Archive-relative path of the payload inside the profile's tool archive.</summary>
    public string RelativePath { get; }

    /// <summary>Reviewed payload length in bytes.</summary>
    public long Bytes { get; }

    /// <summary>Reviewed lowercase 64-hex SHA-256 digest.</summary>
    public string Sha256 { get; }
}

/// <summary>Storage geometry rules the live device must satisfy before any write is accepted.</summary>
public sealed class DeviceStorageConfig
{
    /// <summary>Number of UFS LUNs the reviewed device exposes (Freedom prototypes use six).</summary>
    public int LunCount { get; init; } = 6;

    /// <summary>
    /// Optional per-LUN expected logical sector sizes, keyed by LUN number. A probe of a configured LUN
    /// whose sector size disagrees fails before any write. Absent entries accept 512 or 4096.
    /// </summary>
    public IReadOnlyDictionary<int, int> ExpectedSectorSizes { get; init; } =
        new Dictionary<int, int>();

    /// <summary>LUN that carries the Android <c>userdata</c> partition (the capacity-slider source).</summary>
    public int UserdataLun { get; init; }
}

/// <summary>Rescue backup coverage rules, limited by real-device evidence.</summary>
public sealed class DeviceBackupConfig
{
    /// <summary>
    /// Exact (case-insensitive) partition names whose content is never captured. The GPT entries stay in
    /// the captured tables; only their payload is skipped.
    /// </summary>
    public IReadOnlyList<string> ExcludedPartitions { get; init; } = new[]
    {
        "userdata", "cache", "metadata", "rawdump",
    };

    /// <summary>
    /// Partition names that must be captured even when a generic rule would skip them
    /// (<c>super</c>, boot chain, modem and WLAN firmware and similar machine-critical content).
    /// The final coverage list is always produced from a verified GPT plus this configuration.
    /// </summary>
    public IReadOnlyList<string> RequiredPartitions { get; init; } = new[]
    {
        "xbl", "xbl_config", "abl", "tz", "hyp", "devcfg", "qupfw", "boot", "dtbo", "vbmeta",
        "vbmeta_system", "recovery", "modem", "bluetooth", "dsp", "keymaster", "multiimgoem",
        "uefisecapp", "imagefv", "qc_misc", "misc", "logfs", "apdp", "fsc", "super",
    };
}

/// <summary>Android initialization behaviour after a restore, limited by reviewed firmware evidence.</summary>
public sealed class DeviceAndroidInitConfig
{
    /// <summary>
    /// <c>bcb-wipe-data</c>: after a successful restore, write the wipe-data BCB into the misc partition
    /// so the first Android boot re-initializes user data. <c>none</c>: no automatic initialization.
    /// </summary>
    public string Strategy { get; init; } = "bcb-wipe-data";

    /// <summary>LUN carrying the misc partition used for the BCB.</summary>
    public int MiscLun { get; init; }

    /// <summary>Exact name of the misc partition.</summary>
    public string MiscPartitionName { get; init; } = "misc";

    /// <summary>Byte offset of the BCB inside the misc partition (the Android standard is 32768).</summary>
    public long MiscByteOffset { get; init; } = 32768;
}

/// <summary>
/// One immutable, reviewed EDL device profile, loaded from a JSON document under <c>windows/profiles/</c>.
/// <para>
/// Unlike the Freedom static registry, profiles are data: the installer ships or reads them, and the
/// catalog accepts only complete, internally consistent entries. A complete profile is still checked
/// against the actual device identity before any device work; completeness describes the static
/// configuration only.
/// </para>
/// </summary>
public sealed class DeviceProfile
{
    public DeviceProfile(
        string profileId,
        string model,
        string soc,
        string? fullHardwareId,
        IReadOnlyList<string> allowedDisplayIds,
        EdlLoaderKind loaderKind,
        string loaderEntryPath,
        IReadOnlyList<DeviceLoaderMaterial> materials,
        DeviceStorageConfig storage,
        DeviceBackupConfig backup,
        DeviceAndroidInitConfig androidInit,
        string? sourceReview = null,
        string? loaderSourceDirectory = null)
    {
        ProfileId = profileId;
        Model = model;
        Soc = soc;
        FullHardwareId = fullHardwareId;
        AllowedDisplayIds = allowedDisplayIds;
        LoaderKind = loaderKind;
        LoaderEntryPath = loaderEntryPath;
        Materials = new ReadOnlyCollection<DeviceLoaderMaterial>(
            new List<DeviceLoaderMaterial>(materials ?? throw new ArgumentNullException(nameof(materials))));
        Storage = storage ?? throw new ArgumentNullException(nameof(storage));
        Backup = backup ?? throw new ArgumentNullException(nameof(backup));
        AndroidInit = androidInit ?? throw new ArgumentNullException(nameof(androidInit));
        SourceReview = sourceReview;
        LoaderSourceDirectory = loaderSourceDirectory;
    }

    public string ProfileId { get; }
    public string Model { get; }
    public string Soc { get; }
    public string? FullHardwareId { get; }
    public IReadOnlyList<string> AllowedDisplayIds { get; }
    public EdlLoaderKind LoaderKind { get; }
    public string LoaderEntryPath { get; }
    public IReadOnlyList<DeviceLoaderMaterial> Materials { get; }
    public DeviceStorageConfig Storage { get; }
    public DeviceBackupConfig Backup { get; }
    public DeviceAndroidInitConfig AndroidInit { get; }

    /// <summary>
    /// Where the loader payloads, firmware bounds and partition rules were reviewed, so unsupported
    /// claims are traceable. Null only for test profiles.
    /// </summary>
    public string? SourceReview { get; }

    /// <summary>
    /// Runtime-only root for imported loader materials. Null means the normal bundled-assets root.
    /// This path is never deserialized from a profile JSON document.
    /// </summary>
    public string? LoaderSourceDirectory { get; }

    /// <summary>All loader/layout rules except a pre-known Sahara hardware id.</summary>
    public bool IsLoaderTemplate =>
        !string.IsNullOrWhiteSpace(ProfileId) &&
        !string.IsNullOrWhiteSpace(Model) &&
        !string.IsNullOrWhiteSpace(Soc) &&
        Materials.Count > 0 &&
        !string.IsNullOrWhiteSpace(LoaderEntryPath) &&
        Storage.LunCount > 0 &&
        Storage.UserdataLun >= 0 &&
        Storage.UserdataLun < Storage.LunCount;

    /// <summary>
    /// True when the static configuration is complete enough to attempt device work: a full hardware id,
    /// at least one loader material and a coherent storage/backup configuration.
    /// </summary>
    public bool IsComplete => IsLoaderTemplate && !string.IsNullOrWhiteSpace(FullHardwareId);

    /// <summary>
    /// Binds an imported loader/layout template to the full hardware id read from the present Sahara
    /// endpoint. A template that already declares a hardware id cannot be rebound to another one.
    /// </summary>
    public DeviceProfile BindHardwareIdentity(string hardwareIdHex)
    {
        if (string.IsNullOrWhiteSpace(hardwareIdHex) || hardwareIdHex.Length != 16 ||
            !hardwareIdHex.All(Uri.IsHexDigit) ||
            string.Equals(hardwareIdHex, "0000000000000000", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hardwareIdHex, "FFFFFFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A non-broadcast, sixteen-hex-digit Sahara hardware id is required.",
                nameof(hardwareIdHex));
        }

        if (FullHardwareId is not null &&
            !string.Equals(FullHardwareId, hardwareIdHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Profile '{ProfileId}' is bound to {FullHardwareId}, not the reported {hardwareIdHex}.");
        }

        return new DeviceProfile(
            ProfileId,
            Model,
            Soc,
            hardwareIdHex.ToUpperInvariant(),
            AllowedDisplayIds,
            LoaderKind,
            LoaderEntryPath,
            Materials,
            Storage,
            Backup,
            AndroidInit,
            SourceReview,
            LoaderSourceDirectory);
    }

    /// <summary>Throws when a profile lacks loader/layout data, even before a live HWID is bound.</summary>
    public void RequireLoaderTemplate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ProfileId)) missing.Add("profileId");
        if (string.IsNullOrWhiteSpace(Model)) missing.Add("model");
        if (string.IsNullOrWhiteSpace(Soc)) missing.Add("soc");
        if (Materials.Count == 0) missing.Add("loader materials");
        if (string.IsNullOrWhiteSpace(LoaderEntryPath)) missing.Add("loader entry path");
        if (Storage.LunCount <= 0) missing.Add("storage.lunCount");
        if (Storage.UserdataLun < 0 || Storage.UserdataLun >= Storage.LunCount)
        {
            missing.Add("storage.userdataLun in range");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Device profile '{ProfileId ?? "<none>"}' is incomplete; missing: {string.Join(", ", missing)}.");
        }
    }

    /// <summary>Throws when the profile is not complete; the message names every missing piece.</summary>
    public void RequireComplete()
    {
        RequireLoaderTemplate();
        if (string.IsNullOrWhiteSpace(FullHardwareId))
        {
            throw new InvalidOperationException(
                $"Device profile '{ProfileId ?? "<none>"}' is incomplete; missing: fullHardwareId.");
        }
    }

    // ------------------------------------------------------------------ JSON loading

    private sealed record MaterialDto(string Role, uint? ImageId, string Path, long Bytes, string Sha256);

    private sealed record ProfileDto(
        int SchemaVersion,
        string ProfileId,
        string Model,
        string Soc,
        string? FullHardwareId,
        IReadOnlyList<string>? AllowedDisplayIds,
        string LoaderKind,
        string LoaderEntryPath,
        IReadOnlyList<MaterialDto>? Materials,
        DeviceStorageConfig? Storage,
        DeviceBackupConfig? Backup,
        DeviceAndroidInitConfig? AndroidInit,
        string? SourceReview);

    /// <summary>Loads one profile document. Unknown members are ignored; a wrong schema version fails.</summary>
    public static DeviceProfile FromJson(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Disallow,
        };

        ProfileDto dto;
        try
        {
            dto = JsonSerializer.Deserialize<ProfileDto>(json, options)
                ?? throw new InvalidDataException("The device profile document is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The device profile document is not valid JSON.", exception);
        }

        if (dto.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"The device profile schema version {dto.SchemaVersion} is not supported (expected 1).");
        }

        if (dto.Materials is null || dto.Materials.Count == 0)
        {
            throw new InvalidDataException("The device profile carries no loader materials.");
        }

        var materials = dto.Materials
            .Select(material => new DeviceLoaderMaterial(
                material.Role, material.ImageId, material.Path, material.Bytes, material.Sha256))
            .ToList();

        var loaderKind = dto.LoaderKind switch
        {
            "single" => EdlLoaderKind.Single,
            "sahara-xml" => EdlLoaderKind.SaharaXml,
            _ => throw new InvalidDataException(
                $"Unknown loader kind '{dto.LoaderKind}' (expected 'single' or 'sahara-xml')."),
        };

        return new DeviceProfile(
            dto.ProfileId,
            dto.Model,
            dto.Soc,
            dto.FullHardwareId,
            dto.AllowedDisplayIds ?? Array.Empty<string>(),
            loaderKind,
            dto.LoaderEntryPath,
            materials,
            dto.Storage ?? new DeviceStorageConfig(),
            dto.Backup ?? new DeviceBackupConfig(),
            dto.AndroidInit ?? new DeviceAndroidInitConfig(),
            dto.SourceReview);
    }

    public static DeviceProfile FromFile(string path) => FromJson(File.ReadAllText(path));
}

/// <summary>
/// Registry of the device profiles this installer accepts. The catalog starts empty and is filled
/// from <c>windows/profiles/*.json</c> at startup (or by tests); the EDL detection maps a reported
/// hardware id through it. Only complete profiles are ever returned.
/// </summary>
public static class DeviceProfileCatalog
{
    private static readonly object Gate = new();
    private static readonly List<DeviceProfile> Profiles = new();

    /// <summary>Replaces the catalog content; used at startup and by tests.</summary>
    public static void ReplaceAll(IEnumerable<DeviceProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        lock (Gate)
        {
            Profiles.Clear();
            Profiles.AddRange(profiles);
        }
    }

    /// <summary>
    /// Models with loader-profile documents, not Armada's official supported-device list. Use
    /// <see cref="ArmadaDeviceCatalog.Devices"/> for official Armada support.
    /// </summary>
    public static IReadOnlyList<string> Models
    {
        get
        {
            lock (Gate)
            {
                return Profiles.Select(profile => profile.Model).ToList();
            }
        }
    }

    /// <summary>Returns a stable snapshot for hardware/profile resolution without exposing the registry.</summary>
    public static IReadOnlyList<DeviceProfile> GetProfiles()
    {
        lock (Gate)
        {
            return Profiles.ToList();
        }
    }

    public static DeviceProfile? FindByModel(string model)
    {
        lock (Gate)
        {
            return Profiles.FirstOrDefault(profile =>
                string.Equals(profile.Model, model, StringComparison.Ordinal) && profile.IsComplete);
        }
    }

    public static DeviceProfile? FindById(string profileId)
    {
        lock (Gate)
        {
            return Profiles.FirstOrDefault(profile =>
                string.Equals(profile.ProfileId, profileId, StringComparison.Ordinal));
        }
    }

    public static DeviceProfile? FindByHardwareId(string hardwareIdHex)
    {
        lock (Gate)
        {
            return Profiles.FirstOrDefault(profile =>
                profile.IsComplete &&
                string.Equals(profile.FullHardwareId, hardwareIdHex, StringComparison.OrdinalIgnoreCase));
        }
    }
}
