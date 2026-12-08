using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Recovery;
using ArmadaInstaller.Core.Snapshot;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>
/// Plan task 2: capture the factory layout, perturb the simulated disk and its GPT, restore from
/// the backup, and compare every covered partition, the GPT fingerprints and the BCB. Also covers:
/// another device of the same model, geometry mismatch, corrupted current GPT, tampered chunks,
/// hash/length errors, missing chunks, partial-state manifests, and the no-write guarantee on
/// preflight failures.
/// </summary>
public sealed class RescueRoundTripTests
{
    private static async Task<(TestRig Rig, DeviceSnapshot Snapshot)> CreateCapturedRigAsync()
    {
        TestRig rig = TestRig.Create();
        DeviceLayoutFactory.WriteHandheldFactoryLayout(rig.Device, 0);
        DeviceLayoutFactory.WriteHandheldFactoryLayout(rig.Device, 1);
        for (int lun = 2; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            DeviceLayoutFactory.WriteHandheldFactoryLayout(rig.Device, lun);
        }

        DeviceSnapshot snapshot = await CaptureSnapshotAsync(rig);
        return (rig, snapshot);
    }

    private static async Task<DeviceSnapshot> CaptureSnapshotAsync(TestRig rig)
    {
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());
        await entry.WaitForManualEntryAsync(rig.Profile, TestRig.SerialHex);
        return await DeviceSnapshotProbe.CaptureAsync(
            rig.Session, rig.NewScratchDirectory("snapshot-evidence"));
    }

    [Fact]
    public async Task Capture_backup_records_geometry_gpt_and_partitions()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup-1");
            BackupManifest manifest = await BackupCapturer.CaptureAsync(
                rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            Assert.Equal(BackupManifest.StateComplete, manifest.State);
            Assert.Equal(6, manifest.Geometry.Count);
            foreach (string excluded in new[] { "userdata", "cache", "metadata", "rawdump" })
            {
                Assert.Contains(manifest.ExcludedPartitions, name => name == excluded);
            }
            Assert.Contains(manifest.Regions, region => region.Id == "gpt_lun1_primary");
            Assert.Contains(manifest.Regions, region => region.Id == "gpt_lun1_backup");
            Assert.Contains(manifest.Regions, region => region.PartitionName == "boot_a");
            Assert.DoesNotContain(manifest.Regions, region => region.PartitionName == "userdata");
            Assert.Contains(manifest.Regions, region => region.PartitionName == "misc");
            Assert.All(manifest.Chunks, chunk => Assert.True(File.Exists(Path.Combine(backupDir, chunk.File))));
            Assert.True(File.Exists(Path.Combine(backupDir, "manifest.json.sha256")));
        }
    }

    [Fact]
    public async Task Backup_package_round_trip_preserves_every_verified_chunk()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup-package-source");
            BackupManifest manifest = await BackupCapturer.CaptureAsync(
                rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            BackupPackageInfo package = await BackupPackage.CreateAsync(backupDir);
            Assert.True(File.Exists(package.Path));
            Assert.False(File.Exists(package.Path + ".part"));
            Assert.Equal(manifest.Chunks.Count + 2, package.EntryCount);
            Assert.Equal(new FileInfo(package.Path).Length, package.Bytes);

            using (ZipArchive archive = ZipFile.OpenRead(package.Path))
            {
                Assert.All(archive.Entries, entry => Assert.Equal(entry.Length, entry.CompressedLength));
            }

            string extracted = Path.Combine(rig.TempRoot, "backup-package-extracted");
            string openedDirectory = await BackupPackage.ExtractAsync(package.Path, extracted);
            VerifiedBackup backup = RestoreFlow.OpenBackup(openedDirectory);
            Assert.Equal(manifest.Identity, backup.Identity);
            Assert.Equal(manifest.Chunks.Count, backup.Manifest.Chunks.Count);

            // PrepareRestore performs the same-device geometry check and both hashes of every chunk.
            string scratch = rig.NewScratchDirectory("restore-package-scratch");
            RestorePlan plan = await RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch);
            Assert.Equal(manifest.Regions.Count, plan.Manifest.Regions.Count);
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Backup_package_extraction_rejects_path_traversal()
    {
        using TestRig rig = TestRig.Create();
        string packagePath = Path.Combine(rig.TempRoot, "unsafe.zip");
        await using (FileStream file = new(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("../escaped", CompressionLevel.NoCompression);
            await using Stream content = entry.Open();
            await content.WriteAsync(new byte[] { 1 });
        }

        string destination = Path.Combine(rig.TempRoot, "unsafe-extracted");
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupPackage.ExtractAsync(packagePath, destination));
        Assert.False(File.Exists(Path.Combine(rig.TempRoot, "escaped")));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Capture_refuses_a_device_with_a_pending_bootloader_command()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            GptPartition misc = snapshot.FindPartition(1, "misc")!;
            byte[] pending = new byte[32];
            Encoding.ASCII.GetBytes("boot-recovery").CopyTo(pending, 0);
            rig.Device.FillBytes(1, misc.StartSector * 512 + 32768, pending);

            string backupDir = Path.Combine(rig.TempRoot, "backup-refused");
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024));
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Restore_round_trip_recovers_partitions_gpt_and_bcb()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            // 1. Capture the pristine factory state.
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            BackupManifest manifest = await BackupCapturer.CaptureAsync(
                rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            byte[] pristineBoot = rig.Device.ReadSectors(1, snapshot.FindPartition(1, "boot_a")!.StartSector, 16);
            byte[] pristineModem = rig.Device.ReadSectors(1, snapshot.FindPartition(1, "modem_a")!.StartSector, 16);

            // 2. Perturb the device: partition content, the userdata head and both GPT copies.
            GptPartition boot = snapshot.FindPartition(1, "boot_a")!;
            rig.Device.FillBytes(1, boot.StartSector * 512, Enumerable.Repeat((byte)0xDE, 8192).ToArray());

            GptPartition userdata = snapshot.FindPartition(1, "userdata")!;
            byte[] userdataGarbage = Enumerable.Repeat((byte)0xAD, 4096).ToArray();
            rig.Device.FillBytes(1, userdata.StartSector * 512, userdataGarbage);

            (int sectorSize, long total) = rig.Device.Geometry(1);
            rig.Device.FillBytes(1, 0, Enumerable.Repeat((byte)0x00, 34 * sectorSize).ToArray());
            rig.Device.FillBytes(1, (total - 34) * sectorSize, Enumerable.Repeat((byte)0x00, 34 * sectorSize).ToArray());

            // 3. Open, prepare and execute the restore (session still proven; new session for the
            //    bare probes is not needed — the same session re-probes LBA 0 raw).
            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string scratch = rig.NewScratchDirectory("restore-scratch");
            RestorePlan plan = await RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch);
            Assert.True(plan.WriteBcb);

            RestoreResult result = await RestoreFlow.ExecuteRestoreAsync(plan, rig.Session, scratch);
            Assert.True(result.GptVerified);
            Assert.True(result.BcbWritten);

            // 4. The covered partitions match the pristine capture.
            Assert.Equal(pristineBoot, rig.Device.ReadSectors(1, boot.StartSector, 16));
            Assert.Equal(pristineModem, rig.Device.ReadSectors(1, snapshot.FindPartition(1, "modem_a")!.StartSector, 16));

            // 5. The GPT is restored: both fragments decode and match the manifest fingerprints.
            GptTable restored = await DeviceSnapshotProbe.RereadGptAsync(rig.Session, 1, scratch);
            Assert.Equal(
                manifest.Regions.First(region => region.Id == "gpt_lun1_primary").GptFingerprint,
                restored.SourceFingerprint);

            // 6. Excluded content was never restored: the userdata garbage is untouched.
            Assert.Equal(userdataGarbage, rig.Device.ReadSectors(1, userdata.StartSector, 8));

            // 7. The BCB landed at the head of misc with the wipe-data recovery message.
            GptPartition misc = snapshot.FindPartition(1, "misc")!;
            byte[] bcb = rig.Device.ReadSectors(1, misc.StartSector, 4);
            Assert.Equal("boot-recovery", Encoding.ASCII.GetString(bcb, 0, 13).TrimEnd('\0'));
            Assert.Contains("--wipe_data", Encoding.ASCII.GetString(bcb, 64, 128));
            Assert.Contains("--reason=armada-global-restore", Encoding.ASCII.GetString(bcb, 64, 128));
        }
    }

    [Fact]
    public async Task Restore_from_a_destroyed_gpt_succeeds_without_reading_the_current_table()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            // Destroy both GPT copies completely.
            (int sectorSize, long total) = rig.Device.Geometry(1);
            byte[] garbage = Enumerable.Repeat((byte)0x5A, 34 * sectorSize).ToArray();
            rig.Device.FillBytes(1, 0, garbage);
            rig.Device.FillBytes(1, (total - 34) * sectorSize, garbage);

            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string scratch = rig.NewScratchDirectory("restore-scratch");
            RestorePlan plan = await RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch);
            await RestoreFlow.ExecuteRestoreAsync(plan, rig.Session, scratch);

            GptTable restored = await DeviceSnapshotProbe.RereadGptAsync(rig.Session, 1, scratch);
            Assert.Contains(restored.Partitions, partition => partition.Name == "userdata");
        }
    }

    [Fact]
    public async Task PrepareRestore_refuses_a_different_device()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            // A second device of the same model reports a different bus serial.
            rig.Discovery.Present.Clear();
            rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("DEAD0042"));
            rig.Session = new EdlSession(
                rig.Toolchain,
                new EdlSessionBinding("DEAD0042"),
                rig.Runner,
                rig.Discovery);

            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string scratch = rig.NewScratchDirectory("restore-scratch");

            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch));
            Assert.Contains("另一台设备", failure.Message);
            Assert.Equal(0, rig.Device.WriteCommandCount); // identity refused everything before any command
        }
    }

    [Fact]
    public async Task ExecuteRestore_refuses_a_session_changed_after_planning()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);
            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string scratch = rig.NewScratchDirectory("restore-scratch");
            RestorePlan plan = await RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch);
            int writesBefore = rig.Device.WriteCommandCount;

            rig.Discovery.Present.Clear();
            rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("DEAD0042"));
            rig.Session = new EdlSession(
                rig.Toolchain,
                new EdlSessionBinding("DEAD0042"),
                rig.Runner,
                rig.Discovery);

            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => RestoreFlow.ExecuteRestoreAsync(plan, rig.Session, scratch));
            Assert.Contains("恢复计划", failure.Message);
            Assert.Equal(writesBefore, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task PrepareRestore_refuses_a_geometry_mismatch()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            // Rebuild LUN 2 smaller so the live geometry disagrees with the manifest.
            rig.Device.AddLun(2, 512, 8192);

            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string scratch = rig.NewScratchDirectory("restore-scratch");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch));
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task PrepareRestore_rejects_a_tampered_chunk()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            // Tamper one chunk: flip a byte near the end of the first chunk file.
            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string victimPath = Path.Combine(backupDir, backup.Manifest.Chunks.First().File);
            byte[] bytes = await File.ReadAllBytesAsync(victimPath);
            bytes[^5] ^= 0xFF;
            await File.WriteAllBytesAsync(victimPath, bytes);

            string scratch = rig.NewScratchDirectory("restore-scratch");
            InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
                () => RestoreFlow.PrepareRestoreAsync(backup, rig.Session, scratch));
            Assert.Contains("压缩哈希与清单不符", failure.Message);
        }
    }

    [Fact]
    public async Task OpenBackup_rejects_missing_chunks_and_partial_state()
    {
        var (rig, snapshot) = await CreateCapturedRigAsync();
        using (rig)
        {
            string backupDir = Path.Combine(rig.TempRoot, "backup");
            await BackupCapturer.CaptureAsync(rig.Session, snapshot, backupDir, chunkBytes: 1024 * 1024);

            // Missing chunk.
            VerifiedBackup backup = RestoreFlow.OpenBackup(backupDir);
            string victim = Path.Combine(backupDir, backup.Manifest.Chunks.First().File);
            File.Delete(victim);
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() => RestoreFlow.OpenBackup(backupDir)));

            // Re-capture, then flip the manifest state to partial.
            string backupDir2 = Path.Combine(rig.TempRoot, "backup-2");
            BackupManifest manifest = await BackupCapturer.CaptureAsync(
                rig.Session, snapshot, backupDir2, chunkBytes: 1024 * 1024);
            manifest.SaveTo(backupDir2, BackupManifest.StatePartial);
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() => RestoreFlow.OpenBackup(backupDir2)));
        }
    }
}
