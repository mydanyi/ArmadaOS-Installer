using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.Core.Recovery;

/// <summary>One completed chunk capture, used for the progress surface.</summary>
public sealed record BackupChunkProgress(string RegionId, int ChunkIndex, long RawBytes, bool Verified);

/// <summary>
/// Captures the rescue backup of one snapshot: both GPT fragments of every configured LUN plus the
/// content of every non-excluded partition, chunked gzip with dual length/SHA-256 evidence, a
/// strict manifest with a hash sidecar, and a full read-verification pass before the backup is
/// marked <c>complete</c>. Interruption leaves the backup <c>partial</c> — unusable by design.
/// </summary>
public static class BackupCapturer
{
    public const long DefaultChunkBytes = 64L * 1024 * 1024;

    public static async Task<BackupManifest> CaptureAsync(
        EdlSession session,
        DeviceSnapshot snapshot,
        string backupDirectory,
        long chunkBytes = DefaultChunkBytes,
        IProgress<BackupChunkProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateChunkSize(chunkBytes);

        if (Directory.Exists(backupDirectory))
        {
            throw new IOException(CoreLocalization.T("Backup.DirectoryAlreadyExists", backupDirectory));
        }

        Directory.CreateDirectory(backupDirectory);

        DeviceProfile profile = snapshot.Profile;
        var identity = new BackupIdentity(
            profile.ProfileId,
            profile.Model,
            profile.FullHardwareId ?? string.Empty,
            snapshot.SerialHex,
            null);

        var geometry = snapshot.Luns
            .Select(lun => new BackupGeometryEntry(lun.Lun, lun.Geometry.SectorSize, lun.Geometry.TotalSectors))
            .ToList();

        // regions and chunks are appended as the capture proceeds; the manifest is rewritten after
        // every chunk so a crash leaves a partial, honestly-labelled manifest behind.
        var regions = new List<BackupRegion>();
        var chunks = new List<BackupChunk>();
        var manifest = new BackupManifest(
            BackupManifest.CurrentSchemaVersion,
            BackupManifest.StatePartial,
            DateTimeOffset.UtcNow,
            identity,
            geometry,
            regions,
            chunks,
            profile.Backup.ExcludedPartitions.ToList(),
            CoreLocalization.T("Backup.ManifestNotes"));

        try
        {
            // ---- misc head evidence: refuse a device with a pending bootloader command -----------
            // The misc partition is located by name across the six LUNs (the profile's MiscLun is
            // only a preferred hint), mirroring Freedom's capture-time Virtual A/B check: a fixed
            // LUN assumption would silently skip the check on layouts where misc lives elsewhere.
            LunSnapshot? miscLun = null;
            GptPartition? misc = null;
            foreach (LunSnapshot candidate in snapshot.Luns
                         .OrderBy(lun => lun.Lun == profile.AndroidInit.MiscLun ? 0 : 1)
                         .ThenBy(lun => lun.Lun))
            {
                GptPartition? found = candidate.FindPartition(profile.AndroidInit.MiscPartitionName);
                if (found is not null)
                {
                    miscLun = candidate;
                    misc = found;
                    break;
                }
            }

            if (misc is null || miscLun is null)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Backup.MiscPartitionMissing", profile.AndroidInit.MiscPartitionName));
            }

            {
                string scratch = Path.Combine(backupDirectory, ".bcb-check.bin");
                long bcbSectors = (2048 + miscLun.Geometry.SectorSize - 1) / miscLun.Geometry.SectorSize;
                long bcbStart = misc.StartSector + profile.AndroidInit.MiscByteOffset / miscLun.Geometry.SectorSize;
                await session.ReadAsync(
                    miscLun.Lun, bcbStart, bcbSectors, scratch, null, null, cancellationToken).ConfigureAwait(false);
                byte[] bcb = await File.ReadAllBytesAsync(scratch, cancellationToken).ConfigureAwait(false);
                File.Delete(scratch);
                bool commandPending = bcb.AsSpan(0, 32).ToArray().Any(b => b != 0);
                if (commandPending)
                {
                    throw new InvalidOperationException(CoreLocalization.T(
                        "Backup.PendingBootloaderCommand"));
                }
            }

            manifest.SaveTo(backupDirectory, BackupManifest.StatePartial);

            // ---- GPT fragments of every configured LUN --------------------------------------------
            foreach (LunSnapshot lun in snapshot.Luns)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var primaryRegion = new BackupRegion(
                    $"gpt_lun{lun.Lun}_primary", lun.Lun, "gpt-primary", null,
                    0, lun.PrimaryFragment.Length / lun.Geometry.SectorSize, null,
                    lun.Table.SourceFingerprint);
                var backupRegion = new BackupRegion(
                    $"gpt_lun{lun.Lun}_backup", lun.Lun, "gpt-backup", null,
                    lun.Geometry.TotalSectors - lun.BackupFragment.Length / lun.Geometry.SectorSize,
                    lun.BackupFragment.Length / lun.Geometry.SectorSize, null,
                    lun.Table.SourceFingerprint);

                regions.Add(primaryRegion);
                regions.Add(backupRegion);
                await CaptureRegionAsync(
                    session, backupDirectory, primaryRegion, lun.PrimaryFragment.Length,
                    chunkBytes, regions, chunks, manifest, progress, cancellationToken).ConfigureAwait(false);
                await CaptureRegionAsync(
                    session, backupDirectory, backupRegion, lun.BackupFragment.Length,
                    chunkBytes, regions, chunks, manifest, progress, cancellationToken).ConfigureAwait(false);
            }

            // ---- partition payloads (excluded names keep their GPT entry but skip content) --------
            foreach (LunSnapshot lun in snapshot.Luns)
            {
                foreach (GptPartition partition in lun.Table.Partitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    bool excluded = profile.Backup.ExcludedPartitions.Any(name =>
                        string.Equals(name, partition.Name, StringComparison.OrdinalIgnoreCase));
                    if (excluded || partition.SectorCount <= 0)
                    {
                        continue;
                    }

                    var region = new BackupRegion(
                        $"lun{lun.Lun}_part{partition.Number}", lun.Lun, "part", partition.Name,
                        partition.StartSector, partition.SectorCount, partition.PartUuid, null);
                    regions.Add(region);
                    await CaptureRegionAsync(
                        session, backupDirectory, region,
                        partition.SectorCount * (long)lun.Geometry.SectorSize,
                        chunkBytes, regions, chunks, manifest, progress, cancellationToken).ConfigureAwait(false);
                }
            }

            // ---- full verification pass before the backup becomes restorable ----------------------
            await VerifyAllChunksAsync(backupDirectory, manifest, regions, chunks, cancellationToken).ConfigureAwait(false);

            manifest = manifest with { Chunks = chunks.ToList(), State = BackupManifest.StateComplete };
            manifest.SaveTo(backupDirectory, BackupManifest.StateComplete);
            return manifest;
        }
        catch (Exception)
        {
            // Keep every artefact and the partial manifest: the failure reason stays on record.
            try
            {
                manifest.SaveTo(backupDirectory, BackupManifest.StatePartial);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    private static void ValidateChunkSize(long chunkBytes)
    {
        if (chunkBytes <= 0 || chunkBytes % SparseChunkMinimum != 0)
        {
            throw new ArgumentException(
                "The backup chunk size must be a positive multiple of 1 MiB.", nameof(chunkBytes));
        }
    }

    private const long SparseChunkMinimum = 1024L * 1024;

    private static async Task CaptureRegionAsync(
        EdlSession session,
        string backupDirectory,
        BackupRegion region,
        long regionBytes,
        long chunkBytes,
        List<BackupRegion> regions,
        List<BackupChunk> chunks,
        BackupManifest manifest,
        IProgress<BackupChunkProgress>? progress,
        CancellationToken cancellationToken)
    {
        LunSnapshot lun = sessionGeometrySource(session, region.Lun);
        int sectorSize = lun.Geometry.SectorSize;

        int chunkIndex = 0;
        for (long offset = 0; offset < regionBytes; offset += chunkBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long chunkRawBytes = Math.Min(chunkBytes, regionBytes - offset);
            long chunkSectors = chunkRawBytes / sectorSize;
            long startSector = region.StartSector + offset / sectorSize;

            string rawPath = Path.Combine(
                backupDirectory, $"{region.Id}-r{chunkIndex}.raw");
            await session.ReadAsync(
                region.Lun, startSector, chunkSectors, rawPath, null, null, cancellationToken).ConfigureAwait(false);

            byte[] rawBytes = await File.ReadAllBytesAsync(rawPath, cancellationToken).ConfigureAwait(false);
            string rawSha = Convert.ToHexStringLower(SHA256.HashData(rawBytes));

            string chunkName = $"{region.Lun}-{region.Role}-r{RegionIndexOf(regions, region.Id)}-c{chunkIndex}.gz";
            string gzPath = Path.Combine(backupDirectory, chunkName + ".part");

            await using (FileStream rawStream = new(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (FileStream gzStream = new(gzPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var gzip = new GZipStream(gzStream, CompressionLevel.Fastest))
            {
                await rawStream.CopyToAsync(gzip, cancellationToken).ConfigureAwait(false);
            }

            byte[] compressed = await File.ReadAllBytesAsync(gzPath, cancellationToken).ConfigureAwait(false);
            string compressedSha = Convert.ToHexStringLower(SHA256.HashData(compressed));

            // Verify what we wrote before it becomes a named chunk.
            await using (FileStream verify = new(gzPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await using (var gunzip = new GZipStream(verify, CompressionMode.Decompress))
            {
                using var backStream = new MemoryStream();
                await gunzip.CopyToAsync(backStream, cancellationToken).ConfigureAwait(false);
                byte[] roundTrip = backStream.ToArray();
                if (roundTrip.Length != rawBytes.Length ||
                    !Convert.ToHexStringLower(SHA256.HashData(roundTrip)).Equals(rawSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(CoreLocalization.T("Backup.ChunkRoundTripFailed", chunkName));
                }
            }

            File.Move(gzPath, Path.Combine(backupDirectory, chunkName));

            chunks.Add(new BackupChunk(
                region.Id, chunkIndex, chunkName, compressed.Length, compressedSha, rawBytes.Length, rawSha));
            progress?.Report(new BackupChunkProgress(region.Id, chunkIndex, rawBytes.Length, true));

            manifest = manifest with { Regions = regions.ToList(), Chunks = chunks.ToList() };
            manifest.SaveTo(backupDirectory, BackupManifest.StatePartial);

            File.Delete(rawPath);
            chunkIndex++;
        }
    }

    private static int RegionIndexOf(List<BackupRegion> regions, string regionId) =>
        regions.FindIndex(candidate => string.Equals(candidate.Id, regionId, StringComparison.Ordinal));

    private static LunSnapshot sessionGeometrySource(EdlSession session, int lun) =>
        session.GeometryOf(lun) is { } geometry
            ? new LunSnapshot(lun, geometry, Array.Empty<byte>(), Array.Empty<byte>(),
                new GptTable(null, geometry.SectorSize, geometry.TotalSectors * geometry.SectorSize, "00000000-0000-0000-0000-000000000000", 2, geometry.TotalSectors - 2, 128, Array.Empty<GptPartition>(), "unused"))
            : throw new InvalidOperationException($"LUN {lun} has not been probed in this session.");

    private static async Task VerifyAllChunksAsync(
        string backupDirectory,
        BackupManifest manifest,
        List<BackupRegion> regions,
        List<BackupChunk> chunks,
        CancellationToken cancellationToken)
    {
        foreach (BackupChunk chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string path = Path.Combine(backupDirectory, chunk.File);
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.None);
            if (stream.Length != chunk.CompressedBytes)
            {
                throw new IOException(CoreLocalization.T(
                    "Backup.ChunkLengthMismatchBeforeRestore", chunk.File));
            }

            string compressedSha;
            long rawLength;
            string rawSha;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[1024 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    _ = sha.TransformBlock(buffer, 0, read, null, 0);
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                compressedSha = Convert.ToHexStringLower(sha.Hash!);
            }

            stream.Seek(0, SeekOrigin.Begin);
            await using var gunzip = new GZipStream(stream, CompressionMode.Decompress);
            using var raw = new MemoryStream();
            await gunzip.CopyToAsync(raw, cancellationToken).ConfigureAwait(false);
            rawLength = raw.Length;
            rawSha = Convert.ToHexStringLower(SHA256.HashData(raw.ToArray()));

            if (!compressedSha.Equals(chunk.CompressedSha256, StringComparison.OrdinalIgnoreCase) ||
                rawLength != chunk.RawBytes ||
                !rawSha.Equals(chunk.RawSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(CoreLocalization.T(
                    "Backup.ChunkHashMismatchFullRead", chunk.File));
            }
        }
    }
}
