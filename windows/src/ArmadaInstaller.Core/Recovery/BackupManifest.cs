using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArmadaInstaller.Core.Recovery;

/// <summary>The device identity a backup is bound to; restore compares all four fields.</summary>
public sealed record BackupIdentity(
    string ProfileId,
    string Model,
    string HardwareId,
    string BusSerialHex,
    string? AndroidSerial);

public sealed record BackupGeometryEntry(int Lun, int SectorSize, long TotalSectors);

/// <summary>One captured byte range. GPT fragments and partition payloads use the same model.</summary>
public sealed record BackupRegion(
    string Id,
    int Lun,
    string Role,
    string? PartitionName,
    long StartSector,
    long SectorCount,
    string? PartUuid,
    string? GptFingerprint);

/// <summary>One gzip chunk of a region, with both compressed and raw evidence.</summary>
public sealed record BackupChunk(
    string RegionId,
    int ChunkIndex,
    string File,
    long CompressedBytes,
    string CompressedSha256,
    long RawBytes,
    string RawSha256);

/// <summary>
/// Strict camelCase JSON with a <c>manifest.json.sha256</c> sidecar covering the manifest bytes.
/// Restore requires <see cref="State"/> to be <c>complete</c>; interrupted captures remain <c>partial</c>.
/// </summary>
public sealed record BackupManifest(
    int SchemaVersion,
    string State,
    DateTimeOffset CreatedAtUtc,
    BackupIdentity Identity,
    IReadOnlyList<BackupGeometryEntry> Geometry,
    IReadOnlyList<BackupRegion> Regions,
    IReadOnlyList<BackupChunk> Chunks,
    IReadOnlyList<string> ExcludedPartitions,
    string? Notes)
{
    public const int CurrentSchemaVersion = 1;
    public const string StateComplete = "complete";
    public const string StatePartial = "partial";

    public static BackupManifest LoadFrom(string directory)
    {
        string manifestPath = Path.Combine(directory, "manifest.json");
        string sidecarPath = Path.Combine(directory, "manifest.json.sha256");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.ManifestMissing"));
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);

        if (File.Exists(sidecarPath))
        {
            string expected = File.ReadAllText(sidecarPath).Trim();
            string actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifestBytes));
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(CoreLocalization.T("Backup.ManifestSidecarMismatch"));
            }
        }
        else
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.ManifestSidecarMissing"));
        }

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };

        BackupManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(manifestBytes, options)
                ?? throw new InvalidDataException(CoreLocalization.T("Backup.ManifestEmpty"));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.ManifestInvalidJson"), exception);
        }

        if (manifest.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Backup.UnsupportedSchema", manifest.SchemaVersion, CurrentSchemaVersion));
        }

        if (!string.Equals(manifest.State, StateComplete, StringComparison.Ordinal))
        {
            throw new InvalidDataException(CoreLocalization.T("Backup.StateNotComplete", manifest.State));
        }

        return manifest;
    }

    public void SaveTo(string directory, string state)
    {
        var withState = this with { State = state };
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        };
        string json = JsonSerializer.Serialize(withState, options);
        string manifestPath = Path.Combine(directory, "manifest.json");
        File.WriteAllText(manifestPath, json);
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifestPath)));
        File.WriteAllText(Path.Combine(directory, "manifest.json.sha256"), hash + "\n");
    }

    public BackupGeometryEntry GeometryOf(int lun) =>
        Geometry.FirstOrDefault(entry => entry.Lun == lun)
            ?? throw new InvalidDataException(CoreLocalization.T("Backup.GeometryMissing", lun));

    public IReadOnlyList<BackupChunk> ChunksOf(string regionId) =>
        Chunks.Where(chunk => string.Equals(chunk.RegionId, regionId, StringComparison.Ordinal))
            .OrderBy(chunk => chunk.ChunkIndex)
            .ToList();
}
