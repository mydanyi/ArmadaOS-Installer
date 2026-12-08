using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;

namespace ArmadaInstaller.Core.Snapshot;

/// <summary>The captured evidence of one LUN: geometry, both GPT fragments and the decoded table.</summary>
public sealed class LunSnapshot
{
    public LunSnapshot(
        int lun,
        EdlGeometry geometry,
        byte[] primaryFragment,
        byte[] backupFragment,
        GptTable table)
    {
        Lun = lun;
        Geometry = geometry;
        PrimaryFragment = primaryFragment;
        BackupFragment = backupFragment;
        Table = table;
    }

    public int Lun { get; }
    public EdlGeometry Geometry { get; }
    public byte[] PrimaryFragment { get; }
    public byte[] BackupFragment { get; }
    public GptTable Table { get; }

    public IReadOnlyList<GptPartition> Partitions => Table.Partitions;

    public GptPartition? FindPartition(string name) =>
        Table.Partitions.FirstOrDefault(partition =>
            string.Equals(partition.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The read-only live view the installer records after every fresh physical connection: the device
/// binding, per-LUN geometry, the raw GPT fragments and their decoded fingerprints. Every plan
/// freezes a snapshot and every execution re-checks the snapshot before writing.
/// </summary>
public sealed class DeviceSnapshot
{
    public DeviceSnapshot(
        DeviceProfile profile,
        string serialHex,
        DateTimeOffset capturedUtc,
        IReadOnlyList<LunSnapshot> luns)
    {
        Profile = profile;
        SerialHex = serialHex;
        CapturedUtc = capturedUtc;
        Luns = luns;
    }

    public DeviceProfile Profile { get; }
    public string SerialHex { get; }
    public DateTimeOffset CapturedUtc { get; }
    public IReadOnlyList<LunSnapshot> Luns { get; }

    public LunSnapshot Lun(int lun) =>
        Luns.FirstOrDefault(candidate => candidate.Lun == lun)
            ?? throw new InvalidOperationException($"The snapshot has no LUN {lun}.");

    public LunSnapshot UserdataLun =>
        Lun(Profile.Storage.UserdataLun);

    public GptPartition? Userdata =>
        UserdataLun.FindPartition("userdata");

    public GptPartition? FindPartition(int lun, string name) => Lun(lun).FindPartition(name);
}

/// <summary>
/// Captures a fresh snapshot through a proven session. Every configured LUN is probed and its two
/// GPT fragments are read into the caller's evidence directory; a LUN whose GPT cannot be decoded
/// fails the capture with the parser's readable error.
/// </summary>
public static class DeviceSnapshotProbe
{
    /// <summary>
    /// Sectors read from each end for the GPT fragments. 34 sectors cover the protective MBR, the
    /// header and a 128-entry array at 512-byte sectors, and everything smaller at 4096-byte sectors.
    /// </summary>
    public const int GptFragmentSectors = 34;

    public static async Task<DeviceSnapshot> CaptureAsync(
        EdlSession session,
        string evidenceDirectory,
        IProgress<EdlTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(evidenceDirectory) || !Directory.Exists(evidenceDirectory))
        {
            throw new IOException("The snapshot requires an existing evidence directory.");
        }

        DeviceProfile profile = session.Toolchain.Profile;
        var luns = new List<LunSnapshot>();

        for (int lun = 0; lun < profile.Storage.LunCount; lun++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // App entry proves the loader before snapshot capture; an already-proven session uses warm probes.
            EdlProbeEvidence probe = await session.ProbeAsync(
                lun,
                initialLoader: lun == 0 && !session.HasInitialSaharaProof,
                cancellationToken).ConfigureAwait(false);

            long total = probe.Geometry.TotalSectors;
            if (total < GptFragmentSectors * 2)
            {
                throw new InvalidOperationException(
                    $"LUN {lun} has {total} sectors; too small to carry a GPT.");
            }

            string primaryPath = Path.Combine(
                evidenceDirectory, $"gpt-lun{lun}-primary-{Guid.NewGuid():N}.bin");
            string backupPath = Path.Combine(
                evidenceDirectory, $"gpt-lun{lun}-backup-{Guid.NewGuid():N}.bin");

            EdlReadEvidence primary = await session.ReadAsync(
                lun, 0, GptFragmentSectors, primaryPath, progress, null, cancellationToken).ConfigureAwait(false);
            EdlReadEvidence backup = await session.ReadAsync(
                lun,
                total - GptFragmentSectors,
                GptFragmentSectors,
                backupPath,
                progress,
                null,
                cancellationToken).ConfigureAwait(false);

            byte[] primaryBytes = await File.ReadAllBytesAsync(primaryPath, cancellationToken).ConfigureAwait(false);
            byte[] backupBytes = await File.ReadAllBytesAsync(backupPath, cancellationToken).ConfigureAwait(false);

            GptTable table = OriginalGptImporter.Parse(
                primaryBytes,
                backupBytes,
                probe.Geometry.SectorSize,
                probe.Geometry.TotalSectors * probe.Geometry.SectorSize);

            luns.Add(new LunSnapshot(lun, probe.Geometry, primaryBytes, backupBytes, table));
        }

        return new DeviceSnapshot(
            profile,
            session.Binding.BusSerialHex,
            DateTimeOffset.UtcNow,
            luns);
    }

    /// <summary>
    /// Re-reads the two GPT fragments of one LUN and returns the decoded table, for the
    /// "the partition table changed after inspection" re-check before any write.
    /// </summary>
    public static async Task<GptTable> RereadGptAsync(
        EdlSession session,
        int lun,
        string scratchDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        EdlGeometry geometry = session.GeometryOf(lun)
            ?? throw new InvalidOperationException($"LUN {lun} has not been probed in this session.");

        string primaryPath = Path.Combine(scratchDirectory, $"recheck-lun{lun}-primary-{Guid.NewGuid():N}.bin");
        string backupPath = Path.Combine(scratchDirectory, $"recheck-lun{lun}-backup-{Guid.NewGuid():N}.bin");

        await session.ReadAsync(lun, 0, GptFragmentSectors, primaryPath, null, null, cancellationToken).ConfigureAwait(false);
        await session.ReadAsync(
            lun,
            geometry.TotalSectors - GptFragmentSectors,
            GptFragmentSectors,
            backupPath,
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        byte[] primaryBytes = await File.ReadAllBytesAsync(primaryPath, cancellationToken).ConfigureAwait(false);
        byte[] backupBytes = await File.ReadAllBytesAsync(backupPath, cancellationToken).ConfigureAwait(false);

        try
        {
            File.Delete(primaryPath);
            File.Delete(backupPath);
        }
        catch (IOException)
        {
        }

        return OriginalGptImporter.Parse(
            primaryBytes,
            backupBytes,
            geometry.SectorSize,
            geometry.TotalSectors * geometry.SectorSize);
    }
}
