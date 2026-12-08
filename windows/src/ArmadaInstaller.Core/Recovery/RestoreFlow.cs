using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.Core.Recovery;

/// <summary>A backup that passed the strict open checks; the only restore source this installer accepts.</summary>
public sealed record VerifiedBackup(string Directory, BackupManifest Manifest)
{
    public BackupIdentity Identity => Manifest.Identity;
}

/// <summary>One restore step with its verification evidence (journal entry shape).</summary>
public sealed record RestoreExecutionItem(
    string RegionId,
    string Description,
    int Lun,
    long StartSector,
    long SectorCount,
    string WriteSha256,
    string ReadbackSha256,
    bool Verified);

public sealed record RestoreResult(
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    IReadOnlyList<RestoreExecutionItem> Items,
    bool GptVerified,
    bool BcbWritten,
    string JournalPath);

/// <summary>
/// The frozen restore plan: the verified backup bound to the live device, the exact write order
/// (partitions first, then per-LUN backup-GPT then primary-GPT, then the wipe-data BCB), and the
/// Android-initialisation impact statement shown to the user before confirmation.
/// </summary>
public sealed record RestorePlan(
    VerifiedBackup Backup,
    string ProfileId,
    string SerialHex,
    IReadOnlyList<BackupRegion> PartitionOrder,
    IReadOnlyList<(int Lun, BackupRegion BackupGpt, BackupRegion PrimaryGpt)> GptOrder,
    bool WriteBcb,
    string AndroidInitImpact,
    string ConfirmationSummary)
{
    public BackupManifest Manifest => Backup.Manifest;
}

/// <summary>
/// Opens, prepares and executes the 9008 restore. The device's current GPT is never read: the
/// captured fragments plus the manifest sector numbers are the restore basis, which is what makes
/// recovery from a destroyed partition table possible.
/// </summary>
public static class RestoreFlow
{
    // ------------------------------------------------------------------ open

    /// <summary>
    /// Offline validation: format, schema, state, chunk file inventory and plain-name rule. Chunk
    /// hashes are verified in <see cref="PrepareRestoreAsync"/>; this step is intentionally cheap.
    /// </summary>
    public static VerifiedBackup OpenBackup(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            throw new IOException(CoreLocalization.T("Restore.DirectoryMissing"));
        }

        BackupManifest manifest = BackupManifest.LoadFrom(directory);
        ValidateChunkFiles(directory, manifest);
        return new VerifiedBackup(directory, manifest);
    }

    private static void ValidateChunkFiles(string directory, BackupManifest manifest)
    {
        foreach (BackupChunk chunk in manifest.Chunks)
        {
            if (chunk.File.Contains('/') || chunk.File.Contains('\\') || chunk.File.Contains(".."))
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Restore.ChunkPathOutsideDirectory", chunk.File));
            }

            if (!File.Exists(Path.Combine(directory, chunk.File)))
            {
                throw new InvalidDataException(CoreLocalization.T("Restore.ChunkMissing", chunk.File));
            }

            if (chunk.RawBytes <= 0 || chunk.CompressedBytes <= 0)
            {
                throw new InvalidDataException(CoreLocalization.T("Restore.ChunkInvalidLengths", chunk.File));
            }
        }

        foreach (BackupRegion region in manifest.Regions)
        {
            long covered = manifest.ChunksOf(region.Id).Sum(chunk => chunk.RawBytes);
            long expected = region.SectorCount * manifest.GeometryOf(region.Lun).SectorSize;
            if (region.Role is "gpt-primary" or "gpt-backup" or "part")
            {
                if (covered != expected)
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Restore.RegionChunkLengthMismatch", region.Id, covered, expected));
                }
            }
        }
    }

    // ------------------------------------------------------------------ prepare

    /// <summary>
    /// Matches the backup against the live device and verifies every chunk hash offline. Geometry
    /// comes from a bare LBA-0 probe so a corrupted current GPT cannot block the rescue.
    /// </summary>
    public static async Task<RestorePlan> PrepareRestoreAsync(
        VerifiedBackup backup,
        EdlSession session,
        string scratchDirectory,
        IProgress<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(session);

        if (!Directory.Exists(scratchDirectory))
        {
            throw new IOException(CoreLocalization.T("Restore.PrepareScratchDirectoryMissing"));
        }

        DeviceProfile profile = session.Toolchain.Profile;
        BackupManifest manifest = backup.Manifest;

        // ---- same-device binding: all four identity fields must match ---------------------------
        if (!string.Equals(manifest.Identity.ProfileId, profile.ProfileId, StringComparison.Ordinal) ||
            !string.Equals(manifest.Identity.Model, profile.Model, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(CoreLocalization.T(
                "Restore.ModelMismatch",
                manifest.Identity.ProfileId,
                manifest.Identity.Model,
                profile.ProfileId,
                profile.Model));
        }

        if (!string.Equals(manifest.Identity.HardwareId, profile.FullHardwareId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(CoreLocalization.T("Restore.HardwareMismatch"));
        }

        if (!string.Equals(manifest.Identity.BusSerialHex, session.Binding.BusSerialHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(CoreLocalization.T(
                "Restore.SerialMismatch", manifest.Identity.BusSerialHex, session.Binding.BusSerialHex));
        }

        // ---- geometry: bare probe only ----------------------------------------------------------
        foreach (BackupGeometryEntry geometry in manifest.Geometry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report?.Report(CoreLocalization.T("Restore.ProbeGeometry", geometry.Lun));

            string probeFile = Path.Combine(scratchDirectory, $"probe-lun{geometry.Lun}-{Guid.NewGuid():N}.bin");
            bool initialLoader = geometry.Lun == 0 && !session.HasInitialSaharaProof;
            EdlProbeEvidence evidence = await session.ProbeRawGeometryAsync(
                geometry.Lun,
                initialLoader,
                probeFile,
                cancellationToken).ConfigureAwait(false);

            if (evidence.Geometry.SectorSize != geometry.SectorSize ||
                evidence.Geometry.TotalSectors != geometry.TotalSectors)
            {
                throw new InvalidOperationException(CoreLocalization.T(
                    "Restore.GeometryMismatch",
                    geometry.Lun,
                    evidence.Geometry.SectorSize,
                    evidence.Geometry.TotalSectors,
                    geometry.SectorSize,
                    geometry.TotalSectors));
            }
        }

        // ---- offline chunk verification ---------------------------------------------------------
        foreach (BackupChunk chunk in manifest.Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report?.Report(CoreLocalization.T("Restore.VerifyChunk", chunk.File));

            string path = Path.Combine(backup.Directory, chunk.File);
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.None);
            if (stream.Length != chunk.CompressedBytes)
            {
                throw new InvalidDataException(CoreLocalization.T("Restore.ChunkLengthMismatch", chunk.File));
            }

            string compressedSha = await HashStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            if (!compressedSha.Equals(chunk.CompressedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Restore.CompressedHashMismatch", chunk.File));
            }

            stream.Seek(0, SeekOrigin.Begin);
            await using var gunzip = new GZipStream(stream, CompressionMode.Decompress);
            (long rawLength, string rawSha) = await HashDecompressedAsync(gunzip, cancellationToken).ConfigureAwait(false);
            if (rawLength != chunk.RawBytes || !rawSha.Equals(chunk.RawSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Restore.DecompressedLengthOrHashMismatch", chunk.File));
            }
        }

        // ---- captured GPT fragments are the restore basis: decode each one once, offline ---------
        var gptOrder = new List<(int Lun, BackupRegion BackupGpt, BackupRegion PrimaryGpt)>();
        foreach (BackupGeometryEntry geometry in manifest.Geometry)
        {
            cancellationToken.ThrowIfCancellationRequested();

            BackupRegion? primary = manifest.Regions.FirstOrDefault(region =>
                string.Equals(region.Id, $"gpt_lun{geometry.Lun}_primary", StringComparison.Ordinal));
            BackupRegion? backupRegion = manifest.Regions.FirstOrDefault(region =>
                string.Equals(region.Id, $"gpt_lun{geometry.Lun}_backup", StringComparison.Ordinal));

            if (primary is null || backupRegion is null)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Restore.GptFragmentsMissing", geometry.Lun));
            }

            byte[] primaryBytes = await ExtractRegionBytesAsync(
                backup, primary, scratchDirectory, cancellationToken).ConfigureAwait(false);
            byte[] backupBytes = await ExtractRegionBytesAsync(
                backup, backupRegion, scratchDirectory, cancellationToken).ConfigureAwait(false);

            // Decoding is the offline GPT validation: a damaged capture fails here, before any write.
            _ = OriginalGptImporter.Parse(
                primaryBytes,
                backupBytes,
                geometry.SectorSize,
                geometry.TotalSectors * geometry.SectorSize);

            gptOrder.Add((geometry.Lun, backupRegion, primary));
        }

        var partitionOrder = manifest.Regions
            .Where(region => string.Equals(region.Role, "part", StringComparison.Ordinal))
            .OrderBy(region => region.Lun)
            .ThenBy(region => region.StartSector)
            .ToList();

        bool writeBcb = string.Equals(
            profile.AndroidInit.Strategy, "bcb-wipe-data", StringComparison.OrdinalIgnoreCase);

        string impact = writeBcb
            ? CoreLocalization.T("Restore.AndroidInitWipeData")
            : CoreLocalization.T("Restore.AndroidInitPreserved");

        string summary = CoreLocalization.T(
            "Restore.ConfirmationSummary",
            backup.Directory,
            manifest.Identity.ProfileId,
            manifest.Identity.Model,
            manifest.Identity.BusSerialHex,
            partitionOrder.Count,
            gptOrder.Count,
            impact);

        return new RestorePlan(
            backup,
            profile.ProfileId,
            session.Binding.BusSerialHex,
            partitionOrder,
            gptOrder,
            writeBcb,
            impact,
            summary);
    }

    // ------------------------------------------------------------------ execute

    /// <summary>
    /// Executes the restore with a journal on disk: every step records intent, acknowledgement and
    /// independent readback verification before the next step starts.
    /// </summary>
    public static async Task<RestoreResult> ExecuteRestoreAsync(
        RestorePlan plan,
        EdlSession session,
        string scratchDirectory,
        IProgress<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(session);

        if (!string.Equals(plan.ProfileId, session.Toolchain.Profile.ProfileId, StringComparison.Ordinal) ||
            !string.Equals(plan.SerialHex, session.Binding.BusSerialHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(CoreLocalization.T("Restore.SessionChanged"));
        }

        if (!Directory.Exists(scratchDirectory))
        {
            throw new IOException(CoreLocalization.T("Restore.ExecuteScratchDirectoryMissing"));
        }

        string journalPath = Path.Combine(
            scratchDirectory, $"restore-journal-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.jsonl");
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var items = new List<RestoreExecutionItem>();
        bool gptVerified = true;
        bool bcbWritten = false;

        await using (var journalWriter = new StreamWriter(journalPath, append: false))
        {
            async Task JournalAsync(string regionId, string stage, object payload)
            {
                await journalWriter.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new
                {
                    at = DateTimeOffset.UtcNow,
                    regionId,
                    stage,
                    payload,
                })).ConfigureAwait(false);
                await journalWriter.FlushAsync().ConfigureAwait(false);
            }

            // ---- phase 1: partition payloads ----------------------------------------------------
            foreach (BackupRegion region in plan.PartitionOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report?.Report(CoreLocalization.T(
                    "Restore.PartitionProgress", region.PartitionName, region.Lun));
                await JournalAsync(region.Id, "intent", new { lun = region.Lun, start = region.StartSector, count = region.SectorCount }).ConfigureAwait(false);

                byte[] payload = await ExtractRegionBytesAsync(
                    plan.Backup, region, scratchDirectory, cancellationToken).ConfigureAwait(false);

                string payloadPath = Path.Combine(
                    scratchDirectory, $"restore-{region.Id}-{Guid.NewGuid():N}.bin");
                await File.WriteAllBytesAsync(payloadPath, payload, cancellationToken).ConfigureAwait(false);

                var claim = new VerifiedEdlFile(
                    payloadPath, payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
                EdlReadbackEvidence evidence = await session.WriteAndVerifyAsync(
                    region.Lun, region.StartSector, claim, scratchDirectory, null, null, cancellationToken).ConfigureAwait(false);

                await JournalAsync(region.Id, "verified", new
                {
                    lun = region.Lun,
                    start = region.StartSector,
                    count = evidence.SectorCount,
                    sha256 = evidence.ActualSha256,
                }).ConfigureAwait(false);

                items.Add(new RestoreExecutionItem(
                    region.Id,
                    CoreLocalization.T("Restore.PartitionDescription", region.PartitionName),
                    region.Lun,
                    region.StartSector,
                    evidence.SectorCount,
                    evidence.Write.Sha256,
                    evidence.Readback.Sha256,
                    evidence.Verified));
            }

            // ---- phase 2: GPT fragments (backup first, then primary, per LUN) --------------------
            foreach ((int lun, BackupRegion backupGpt, BackupRegion primaryGpt) in plan.GptOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report?.Report(CoreLocalization.T("Restore.GptProgress", lun));

                foreach ((BackupRegion region, string journalLabel, string displayLabelKey) in new[]
                {
                    (backupGpt, "备份表", "Restore.GptBackupLabel"),
                    (primaryGpt, "主表", "Restore.GptPrimaryLabel"),
                })
                {
                    await JournalAsync(region.Id, "intent", new { lun, label = journalLabel }).ConfigureAwait(false);
                    byte[] fragment = await ExtractRegionBytesAsync(
                        plan.Backup, region, scratchDirectory, cancellationToken).ConfigureAwait(false);

                    string fragmentPath = Path.Combine(
                        scratchDirectory, $"restore-{region.Id}-{Guid.NewGuid():N}.bin");
                    await File.WriteAllBytesAsync(fragmentPath, fragment, cancellationToken).ConfigureAwait(false);

                    var claim = new VerifiedEdlFile(
                        fragmentPath, fragment.Length, Convert.ToHexStringLower(SHA256.HashData(fragment)));
                    EdlReadbackEvidence evidence = await session.WriteAndVerifyAsync(
                        lun, region.StartSector, claim, scratchDirectory, null, null, cancellationToken).ConfigureAwait(false);
                    await JournalAsync(region.Id, "verified", new { sha256 = evidence.ActualSha256 }).ConfigureAwait(false);

                    items.Add(new RestoreExecutionItem(
                        region.Id,
                        CoreLocalization.T(
                            "Restore.GptDescription", lun, CoreLocalization.T(displayLabelKey)),
                        lun,
                        region.StartSector,
                        evidence.SectorCount,
                        evidence.Write.Sha256,
                        evidence.Readback.Sha256,
                        evidence.Verified));
                }

                // Independent decode of the restored fragments against the captured fingerprint.
                BackupGeometryEntry geometry = plan.Manifest.GeometryOf(lun);
                GptTable restored = await DeviceSnapshotProbe.RereadGptAsync(
                    session, lun, scratchDirectory, cancellationToken).ConfigureAwait(false);

                string? expectedFingerprint = plan.Manifest.Regions
                    .First(region => string.Equals(region.Id, $"gpt_lun{lun}_primary", StringComparison.Ordinal))
                    .GptFingerprint;
                if (expectedFingerprint is not null &&
                    !string.Equals(restored.SourceFingerprint, expectedFingerprint, StringComparison.Ordinal))
                {
                    gptVerified = false;
                    throw new IOException(CoreLocalization.T("Restore.GptFingerprintMismatch", lun));
                }

                await JournalAsync($"gpt_lun{lun}", "fingerprint-verified", new
                {
                    fingerprint = restored.SourceFingerprint,
                }).ConfigureAwait(false);
            }

            // ---- phase 3: the wipe-data BCB, dead last -------------------------------------------
            if (plan.WriteBcb)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeviceProfile profile = session.Toolchain.Profile;
                report?.Report(CoreLocalization.T("Restore.WriteBcbProgress"));

                int bcbLun = await WriteBcbAsync(
                    session, profile, plan.Manifest, scratchDirectory, journalWriter, cancellationToken).ConfigureAwait(false);
                bcbWritten = bcbLun >= 0;
                items.Add(new RestoreExecutionItem(
                    "bcb-wipe-data", CoreLocalization.T("Restore.WriteBcbDescription"),
                    bcbLun, 0, 0, string.Empty, string.Empty, bcbWritten));
            }
        }

        return new RestoreResult(
            started,
            DateTimeOffset.UtcNow,
            items,
            gptVerified,
            bcbWritten,
            journalPath);
    }

    private static async Task<int> WriteBcbAsync(
        EdlSession session,
        DeviceProfile profile,
        BackupManifest manifest,
        string scratchDirectory,
        StreamWriter journalWriter,
        CancellationToken cancellationToken)
    {
        // The misc partition is located by name in the captured manifest (the profile's MiscLun is
        // only a preferred hint): the backup, not a static LUN assumption, is the restore basis.
        BackupRegion miscRegion = manifest.Regions.FirstOrDefault(region =>
                string.Equals(region.PartitionName, profile.AndroidInit.MiscPartitionName, StringComparison.OrdinalIgnoreCase) &&
                region.Lun == profile.AndroidInit.MiscLun)
            ?? manifest.Regions.First(region =>
                string.Equals(region.PartitionName, profile.AndroidInit.MiscPartitionName, StringComparison.OrdinalIgnoreCase));

        int lun = miscRegion.Lun;
        EdlGeometry geometry = session.GeometryOf(lun)
            ?? throw new InvalidOperationException($"LUN {lun} has not been probed in this session.");

        // The BCB block sits at the very start of misc; the 32768-byte offset in the profile is the
        // Virtual A/B metadata area that the capture-time check inspects.
        long bcbStartSector = miscRegion.StartSector;
        long writeSectors = (2048 + geometry.SectorSize - 1) / geometry.SectorSize;

        // Read, patch command + recovery fields, write back, verify.
        string readPath = Path.Combine(scratchDirectory, $"bcb-read-{Guid.NewGuid():N}.bin");
        await session.ReadAsync(lun, bcbStartSector, writeSectors, readPath, null, null, cancellationToken).ConfigureAwait(false);
        byte[] block = await File.ReadAllBytesAsync(readPath, cancellationToken).ConfigureAwait(false);

        PatchBcb(block, geometry.SectorSize);

        string writePath = Path.Combine(scratchDirectory, $"bcb-write-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(writePath, block, cancellationToken).ConfigureAwait(false);

        var claim = new VerifiedEdlFile(writePath, block.Length, Convert.ToHexStringLower(SHA256.HashData(block)));
        EdlReadbackEvidence evidence = await session.WriteAndVerifyAsync(
            lun, bcbStartSector, claim, scratchDirectory, null, null, cancellationToken).ConfigureAwait(false);

        await journalWriter.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.UtcNow,
            regionId = "bcb-wipe-data",
            stage = "verified",
            payload = new { sha256 = evidence.ActualSha256 },
        })).ConfigureAwait(false);
        await journalWriter.FlushAsync().ConfigureAwait(false);
        return lun;
    }

    /// <summary>Replaces only the command (0..32) and recovery (64..832) fields of the BCB block.</summary>
    internal static void PatchBcb(byte[] block, int sectorSize)
    {
        _ = sectorSize;
        Encoding.ASCII.GetBytes("boot-recovery").CopyTo(block.AsSpan(0, 13));

        // The recovery message: "recovery\n" plus the wipe-data arguments, NUL-terminated.
        string message = "recovery\n--wipe_data\n--reason=armada-global-restore\n";
        byte[] messageBytes = Encoding.ASCII.GetBytes(message);
        int recoveryOffset = 64;
        Array.Clear(block, recoveryOffset, 768);
        messageBytes.CopyTo(block, recoveryOffset);
    }

    // ------------------------------------------------------------------ helpers

    internal static async Task<byte[]> ExtractRegionBytesAsync(
        VerifiedBackup backup,
        BackupRegion region,
        string scratchDirectory,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<BackupChunk> chunks = backup.Manifest.ChunksOf(region.Id);
        using var output = new MemoryStream();

        foreach (BackupChunk chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(backup.Directory, chunk.File);
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var gunzip = new GZipStream(stream, CompressionMode.Decompress);
            await gunzip.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }

        byte[] bytes = output.ToArray();
        long expected = region.SectorCount * backup.Manifest.GeometryOf(region.Lun).SectorSize;
        if (bytes.LongLength != expected)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Restore.RegionExtractedLengthMismatch", region.Id, bytes.LongLength, expected));
        }

        return bytes;
    }

    private static async Task<string> HashStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _ = sha.TransformBlock(buffer, 0, read, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexStringLower(sha.Hash!);
    }

    private static async Task<(long Length, string Sha256)> HashDecompressedAsync(
        Stream decompressed, CancellationToken cancellationToken)
    {
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = await decompressed.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _ = sha.TransformBlock(buffer, 0, read, null, 0);
            total += read;
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return (total, Convert.ToHexStringLower(sha.Hash!));
    }
}
