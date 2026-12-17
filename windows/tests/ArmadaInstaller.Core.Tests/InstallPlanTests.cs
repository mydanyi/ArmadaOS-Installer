using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Execution;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.Snapshot;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class InstallPlanTests
{
    private static async Task<(TestRig Rig, DeviceSnapshot Snapshot)> CreateFactoryRigAsync()
    {
        TestRig rig = TestRig.Create();
        for (int lun = 0; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            DeviceLayoutFactory.WriteHandheldFactoryLayout(rig.Device, lun);
        }

        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());
        await entry.WaitForManualEntryAsync(rig.Profile, TestRig.SerialHex);
        DeviceSnapshot snapshot = await DeviceSnapshotProbe.CaptureAsync(
            rig.Session, rig.NewScratchDirectory("snapshot-evidence"));
        return (rig, snapshot);
    }

    private static DeviceSnapshot InstallExistingArmada(
        TestRig rig,
        DeviceSnapshot snapshot,
        int currentAndroidGiB = 12,
        bool wrongRootType = false)
    {
        GptPartition userdata = snapshot.Userdata!;
        LunSnapshot target = snapshot.UserdataLun;
        int sectorSize = target.Geometry.SectorSize;
        long oldUserdataEnd = userdata.StartSector + userdata.SectorCount;
        long userdataStartBytes = userdata.StartSector * (long)sectorSize;
        long alignedStart = (userdataStartBytes + InstallConstants.Mebibyte - 1) /
            InstallConstants.Mebibyte * InstallConstants.Mebibyte;
        long newUserdataEnd = (alignedStart + currentAndroidGiB * InstallConstants.Gibibyte) / sectorSize;
        long espSectors = InstallConstants.EspBytes / sectorSize;
        long bootSectors = InstallConstants.BootBytes / sectorSize;
        long rootEnd = oldUserdataEnd * (long)sectorSize / InstallConstants.Mebibyte *
            InstallConstants.Mebibyte / sectorSize;

        var specs = target.Table.Partitions
            .Where(partition => partition.Number != userdata.Number)
            .Select(partition => new GptPartitionSpec(
                partition.Number, partition.Name, partition.TypeGuid,
                Guid.Parse(partition.PartUuid), partition.StartSector, partition.SectorCount,
                partition.Attributes))
            .ToList();
        specs.Add(new GptPartitionSpec(
            userdata.Number, userdata.Name, userdata.TypeGuid, Guid.Parse(userdata.PartUuid),
            userdata.StartSector, newUserdataEnd - userdata.StartSector, userdata.Attributes));
        specs.Add(new GptPartitionSpec(
            userdata.Number + 1, "ARMADA", InstallConstants.EspTypeGuid, Guid.NewGuid(),
            newUserdataEnd, espSectors));
        specs.Add(new GptPartitionSpec(
            userdata.Number + 2, "ARMADA_BOOT", InstallConstants.LinuxTypeGuid, Guid.NewGuid(),
            newUserdataEnd + espSectors, bootSectors));
        specs.Add(new GptPartitionSpec(
            userdata.Number + 3, "ARMADA_ROOT",
            wrongRootType ? InstallConstants.EspTypeGuid : InstallConstants.LinuxTypeGuid,
            Guid.NewGuid(), newUserdataEnd + espSectors + bootSectors,
            rootEnd - newUserdataEnd - espSectors - bootSectors));

        (byte[] primary, byte[] backup) = GptBuilder.Build(
            sectorSize, target.Geometry.TotalSectors, Guid.Parse(target.Table.DiskGuid),
            target.Table.FirstUsableSector, target.Table.LastUsableSector, target.Table.EntryCount, specs);
        rig.Device.WriteSectors(target.Lun, 0, primary);
        rig.Device.WriteSectors(
            target.Lun, target.Geometry.TotalSectors - backup.Length / sectorSize, backup);
        // Match the live capture contract: fingerprints cover the full 34-sector fragments,
        // not the shorter arrays returned by GptBuilder.
        byte[] primaryEvidence = rig.Device.ReadSectors(
            target.Lun, 0, DeviceSnapshotProbe.GptFragmentSectors);
        byte[] backupEvidence = rig.Device.ReadSectors(
            target.Lun, target.Geometry.TotalSectors - DeviceSnapshotProbe.GptFragmentSectors,
            DeviceSnapshotProbe.GptFragmentSectors);
        GptTable updated = OriginalGptImporter.Parse(
            primaryEvidence, backupEvidence, sectorSize, target.Geometry.TotalSectors * sectorSize);
        var newLun = new LunSnapshot(
            target.Lun, target.Geometry, primaryEvidence, backupEvidence, updated);
        return new DeviceSnapshot(
            snapshot.Profile, snapshot.SerialHex, DateTimeOffset.UtcNow,
            snapshot.Luns.Select(lun => lun.Lun == target.Lun ? newLun : lun).ToList());
    }

    [Fact]
    public async Task Fresh_factory_layout_produces_the_upstream_slider_range()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            CapacityRange range = InstallPlanner.AssessLayout(snapshot);

            Assert.Equal(InstallLayoutState.Fresh, range.State);
            Assert.Equal(8, range.MinimumGiB);
            Assert.Null(range.RefusalReason);
            Assert.InRange(range.RecommendedGiB, range.MinimumGiB, range.MaximumGiB);
            Assert.Equal(Math.Min(range.MaximumGiB, 32), range.RecommendedGiB);

            // freeable = floorMiB(end) - ceilMiB(start); maximum = (freeable - RESERVE) / GiB.
            var userdata = snapshot.Userdata!;
            int sectorSize = range.SectorSize;
            long freeable = ((userdata.StartSector + userdata.SectorCount) * (long)sectorSize / (1024 * 1024)) * (1024 * 1024)
                - ((userdata.StartSector * (long)sectorSize + 1024 * 1024 - 1) / (1024 * 1024)) * (1024 * 1024);
            long expectedMaximum = (freeable - InstallConstants.ReserveBytes) / InstallConstants.Gibibyte;
            Assert.Equal(expectedMaximum, range.MaximumGiB);
            Assert.True(range.MaximumGiB >= 8);
        }
    }

    [Fact]
    public async Task Snapshot_capture_reuses_the_entry_probe_instead_of_uploading_twice()
    {
        TestRig rig = TestRig.Create();
        for (int lun = 0; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            DeviceLayoutFactory.WriteHandheldFactoryLayout(rig.Device, lun);
        }

        using (rig)
        {
            await rig.ProveSessionAsync();
            DeviceSnapshot snapshot = await DeviceSnapshotProbe.CaptureAsync(
                rig.Session, rig.NewScratchDirectory("snapshot-after-entry"));

            Assert.True(rig.Session.HasInitialSaharaProof);
            Assert.Equal(SimulatedEdlDevice.LunCount, snapshot.Luns.Count);
        }
    }

    [Fact]
    public async Task Occupied_tail_refuses_the_install()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            // Append a tail partition after userdata (an "already installed Linux" layout):
            // userdata is shortened and the freed tail hosts armada_old.
            var userdata = snapshot.Userdata!;
            var (sectorSize, totalSectors) = rig.Device.Geometry(1);
            var table = snapshot.Lun(1).Table;
            long tailStart = userdata.StartSector + userdata.SectorCount - 4096;
            var specs = table.Partitions
                .Where(partition => partition.Number != userdata.Number)
                .Select(partition => new GptPartitionSpec(
                    partition.Number, partition.Name, partition.TypeGuid,
                    Guid.Parse(partition.PartUuid), partition.StartSector, partition.SectorCount,
                    partition.Attributes))
                .ToList();
            specs.Add(new GptPartitionSpec(
                userdata.Number, "userdata", userdata.TypeGuid, Guid.Parse(userdata.PartUuid),
                userdata.StartSector, tailStart - userdata.StartSector, userdata.Attributes));
            specs.Add(new GptPartitionSpec(128, "armada_old", InstallLayout.LinuxType,
                Guid.NewGuid(), tailStart, table.LastUsableSector - tailStart + 1));

            (byte[] primary, byte[] backup) = GptBuilder.Build(
                sectorSize, totalSectors, Guid.Parse(table.DiskGuid),
                table.FirstUsableSector, table.LastUsableSector, table.EntryCount, specs);
            rig.Device.WriteSectors(1, 0, primary);
            rig.Device.WriteSectors(1, totalSectors - backup.Length / sectorSize, backup);

            GptTable updated = await DeviceSnapshotProbe.RereadGptAsync(rig.Session, 1, rig.NewScratchDirectory("recheck"));
            var newLun = new LunSnapshot(1, snapshot.Lun(1).Geometry,
                snapshot.Lun(1).PrimaryFragment, snapshot.Lun(1).BackupFragment, updated);
            var modified = new DeviceSnapshot(snapshot.Profile, snapshot.SerialHex, DateTimeOffset.UtcNow,
                snapshot.Luns.Select(lun => lun.Lun == 1 ? newLun : lun).ToList());

            CapacityRange range = InstallPlanner.AssessLayout(modified);
            Assert.Equal(InstallLayoutState.Occupied, range.State);
            Assert.Contains("armada_old", range.RefusalReason);
        }
    }

    [Fact]
    public async Task Supported_armada_tail_repartitions_and_executes_the_complete_plan()
    {
        var (rig, factory) = await CreateFactoryRigAsync();
        using (rig)
        {
            DeviceSnapshot existing = InstallExistingArmada(rig, factory);
            CapacityRange range = InstallPlanner.AssessLayout(existing);
            Assert.Equal(InstallLayoutState.Repartition, range.State);
            Assert.True(range.IsInstallable);
            Assert.Equal(12, range.CurrentAndroidGiB);
            Assert.Equal(12, range.RecommendedGiB);
            Assert.Null(range.RefusalReason);

            GptPartition[] oldTail = existing.UserdataLun.Table.Partitions
                .Where(partition => partition.Name.StartsWith("ARMADA", StringComparison.Ordinal))
                .OrderBy(partition => partition.StartSector)
                .ToArray();
            long oldRootEnd = oldTail[^1].StartSector + oldTail[^1].SectorCount;
            FixtureImage fixture = FixtureImage.Build(rig.NewScratchDirectory("fixture-repartition"));
            string work = rig.NewScratchDirectory("plan-repartition");

            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                existing, fixture.Info, 8, work);

            Assert.Equal(InstallLayoutState.Repartition, plan.Range.State);
            Assert.Equal(oldTail.Select(partition => partition.Number),
                plan.CreatedPartitions.Select(partition => partition.Number));
            Assert.Equal(oldRootEnd,
                plan.CreatedPartitions[^1].StartSector + plan.CreatedPartitions[^1].SectorCount);
            Assert.Equal(existing.UserdataLun.Table.Partitions.Count, plan.NewTable.Count);
            Assert.Equal(existing.Userdata!.PartUuid, plan.UserdataSpec.PartUuid.ToString("D"),
                ignoreCase: true);
            Assert.Contains("现有 ARMADA", plan.ConfirmationSummary);
            Assert.Contains("自动扩展到根分区大小", plan.ConfirmationSummary);
            Assert.Single(plan.RootGrowthEntries);

            // The real UI passes plan.WorkDirectory/scratch without creating it first.
            string executeScratch = Path.Combine(rig.TempRoot, "execute-repartition-not-created");
            Assert.False(Directory.Exists(executeScratch));
            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, executeScratch, confirmed: true);

            Assert.True(Directory.Exists(executeScratch));
            Assert.True(result.GptVerified);
            Assert.Equal(6, result.Items.Count);
            Assert.All(result.Items, item => Assert.True(item.Verified));
        }
    }

    [Fact]
    public async Task Armada_tail_with_the_wrong_type_is_never_repartitioned()
    {
        var (rig, factory) = await CreateFactoryRigAsync();
        using (rig)
        {
            DeviceSnapshot existing = InstallExistingArmada(rig, factory, wrongRootType: true);
            CapacityRange range = InstallPlanner.AssessLayout(existing);
            FixtureImage fixture = FixtureImage.Build(rig.NewScratchDirectory("fixture-wrong-tail"));

            Assert.Equal(InstallLayoutState.Occupied, range.State);
            Assert.False(range.IsInstallable);
            Assert.Contains("类型正确", range.RefusalReason);
            Assert.Throws<InvalidOperationException>(() => InstallPlanner.ReadSlider(
                range, existing, fixture.Info, 8));
        }
    }

    [Fact]
    public async Task Slider_reading_is_exact_and_the_root_meets_the_upstream_minimum()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            CapacityRange range = InstallPlanner.AssessLayout(snapshot);
            var image = FixtureImage.Build(rig.NewScratchDirectory("fixture")).Info;
            int slider = range.RecommendedGiB;

            SliderReading reading = InstallPlanner.ReadSlider(range, snapshot, image, slider);

            var userdata = snapshot.Userdata!;
            int sectorSize = range.SectorSize;
            long newEndSector = ((userdata.StartSector * (long)sectorSize + 1024 * 1024 - 1)
                / (1024 * 1024) * (1024 * 1024) + slider * InstallConstants.Gibibyte) / sectorSize;
            Assert.Equal((newEndSector - userdata.StartSector) * (long)sectorSize, reading.AndroidActualBytes);

            long espSectors = InstallConstants.EspBytes / sectorSize;
            long bootSectors = InstallConstants.BootBytes / sectorSize;
            long bootEndSector = newEndSector + espSectors + bootSectors;
            long endSector = (userdata.StartSector + userdata.SectorCount) * (long)sectorSize / (1024 * 1024)
                * (1024 * 1024) / sectorSize;
            Assert.Equal((endSector - bootEndSector) * (long)sectorSize, reading.RootPartitionBytes);
            Assert.True(reading.RootPartitionBytes >= InstallConstants.RootMinimumBytes);
            Assert.Equal(InstallConstants.EspBytes, reading.EspBytes);
            Assert.Equal(InstallConstants.BootBytes, reading.BootBytes);
            Assert.Equal(image.Root.LengthBytes, reading.RootSourceImageBytes);
            Assert.Equal(reading.RootPartitionBytes - image.Root.LengthBytes, reading.RootReserveBytes);

            Assert.Throws<InvalidOperationException>(
                () => InstallPlanner.ReadSlider(range, snapshot, image, range.MinimumGiB - 1));
            Assert.Throws<InvalidOperationException>(
                () => InstallPlanner.ReadSlider(range, snapshot, image, range.MaximumGiB + 1));
        }
    }

    [Fact]
    public async Task Gpt_fragments_round_trip_through_the_verified_parser()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            var image = FixtureImage.Build(rig.NewScratchDirectory("fixture")).Info;
            CapacityRange range = InstallPlanner.AssessLayout(snapshot);
            _ = image;

            var userdata = snapshot.Userdata!;
            var lun = snapshot.Lun(1);
            long newEndSector = ((userdata.StartSector * (long)range.SectorSize + 1024 * 1024 - 1)
                / (1024 * 1024) * (1024 * 1024) + range.RecommendedGiB * InstallConstants.Gibibyte)
                / range.SectorSize;
            long espSectors = InstallConstants.EspBytes / range.SectorSize;
            long bootSectors = InstallConstants.BootBytes / range.SectorSize;

            var specs = lun.Table.Partitions
                .Select(partition => new GptPartitionSpec(
                    partition.Number, partition.Name, partition.TypeGuid,
                    Guid.Parse(partition.PartUuid), partition.StartSector, partition.SectorCount,
                    partition.Attributes))
                .ToList();
            int lastNumber = specs.Max(spec => spec.Number);
            specs.RemoveAll(spec => spec.Number == userdata.Number);
            specs.Add(new GptPartitionSpec(userdata.Number, "userdata", userdata.TypeGuid,
                Guid.Parse(userdata.PartUuid), userdata.StartSector,
                newEndSector - userdata.StartSector, userdata.Attributes));
            specs.Add(new GptPartitionSpec(lastNumber + 1, "ARMADA", InstallConstants.EspTypeGuid,
                Guid.NewGuid(), newEndSector, espSectors));
            specs.Add(new GptPartitionSpec(lastNumber + 2, "ARMADA_BOOT", InstallConstants.LinuxTypeGuid,
                Guid.NewGuid(), newEndSector + espSectors, bootSectors));
            specs.Add(new GptPartitionSpec(lastNumber + 3, "ARMADA_ROOT", InstallConstants.LinuxTypeGuid,
                Guid.NewGuid(), newEndSector + espSectors + bootSectors,
                lun.Table.LastUsableSector - (newEndSector + espSectors + bootSectors) + 1));

            (byte[] primary, byte[] backup) = GptBuilder.Build(
                range.SectorSize, lun.Geometry.TotalSectors, Guid.Parse(lun.Table.DiskGuid),
                lun.Table.FirstUsableSector, lun.Table.LastUsableSector, lun.Table.EntryCount, specs);

            GptTable parsed = OriginalGptImporter.Parse(
                primary, backup, range.SectorSize, lun.Geometry.TotalSectors * range.SectorSize);
            Assert.Equal(lun.Table.DiskGuid, parsed.DiskGuid);
            Assert.Equal(lun.Table.EntryCount, parsed.EntryCount);
            Assert.Equal(specs.Count, parsed.Partitions.Count);
            foreach (GptPartitionSpec spec in specs)
            {
                GptPartition? partition = parsed.Partitions.FirstOrDefault(
                    candidate => candidate.Number == spec.Number);
                Assert.NotNull(partition);
                Assert.Equal(spec.Name, partition!.Name);
                Assert.Equal(spec.StartSector, partition.StartSector);
                Assert.Equal(spec.SectorCount, partition.SectorCount);
                Assert.Equal(spec.PartUuid.ToString("D"), partition.PartUuid, ignoreCase: true);
            }

            // A flipped byte in the entry array must be rejected by the checksum.
            byte[] tampered = (byte[])primary.Clone();
            tampered[2 * range.SectorSize + 16] ^= 0xFF;
            Assert.ThrowsAny<InvalidDataException>(() => OriginalGptImporter.Parse(
                tampered, backup, range.SectorSize, lun.Geometry.TotalSectors * range.SectorSize));
        }
    }

    [Fact]
    public async Task Gpt_builder_supports_4096_byte_sectors()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            var lun = snapshot.Lun(0);   // the rig's LUN 0 uses 4096-byte sectors
            var specs = lun.Table.Partitions.Select(partition => new GptPartitionSpec(
                partition.Number, partition.Name, partition.TypeGuid,
                Guid.Parse(partition.PartUuid), partition.StartSector, partition.SectorCount,
                partition.Attributes)).ToList();

            (byte[] primary, byte[] backup) = GptBuilder.Build(
                lun.Geometry.SectorSize, lun.Geometry.TotalSectors, Guid.Parse(lun.Table.DiskGuid),
                lun.Table.FirstUsableSector, lun.Table.LastUsableSector, lun.Table.EntryCount, specs);

            GptTable parsed = OriginalGptImporter.Parse(
                primary, backup, lun.Geometry.SectorSize,
                lun.Geometry.TotalSectors * lun.Geometry.SectorSize);
            Assert.Equal(specs.Count, parsed.Partitions.Count);
        }
    }

    [Fact]
    public async Task Planner_materialises_a_frozen_plan_with_hashed_payloads()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            FixtureImage fixture = FixtureImage.Build(rig.NewScratchDirectory("fixture"));
            string work = rig.NewScratchDirectory("plan-work");

            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, work);

            Assert.Equal(InstallLayoutState.Fresh, plan.Range.State);
            Assert.Equal(3, plan.CreatedPartitions.Count);
            Assert.Equal("ARMADA", plan.CreatedPartitions[0].Name);
            Assert.Equal("ARMADA_BOOT", plan.CreatedPartitions[1].Name);
            Assert.Equal("ARMADA_ROOT", plan.CreatedPartitions[2].Name);
            Assert.Equal(512L * 1024 * 1024, plan.CreatedPartitions[0].SectorCount * (long)plan.Range.SectorSize);
            Assert.Equal(1024L * 1024 * 1024, plan.CreatedPartitions[1].SectorCount * (long)plan.Range.SectorSize);
            Assert.True(plan.UserdataSpec.SectorCount < snapshot.Userdata!.SectorCount);

            Assert.All(plan.PayloadWrites, item =>
            {
                Assert.True(File.Exists(item.SourcePath));
                Assert.Equal(item.LengthBytes, new FileInfo(item.SourcePath).Length);
            });
            Assert.True(File.Exists(plan.GptPrimaryWrite.SourcePath));
            Assert.True(File.Exists(plan.GptBackupWrite.SourcePath));

            byte[] primary = await File.ReadAllBytesAsync(plan.GptPrimaryWrite.SourcePath);
            byte[] backup = await File.ReadAllBytesAsync(plan.GptBackupWrite.SourcePath);
            GptTable parsed = OriginalGptImporter.Parse(
                primary, backup, plan.Range.SectorSize,
                snapshot.UserdataLun.Geometry.TotalSectors * plan.Range.SectorSize);
            Assert.Equal(plan.NewTable.Count, parsed.Partitions.Count);

            Assert.Equal(InstallConstants.UserdataZeroBytes, plan.UserdataZeroWrite.LengthBytes);
            Assert.Contains("清除", plan.ConfirmationSummary);
        }
    }

    [Fact]
    public async Task Refuse_an_inconsistent_or_oversize_root_before_staging_any_payload()
    {
        var (rig, snapshot) = await CreateFactoryRigAsync();
        using (rig)
        {
            UpstreamImageInfo image = FixtureImage.Build(rig.NewScratchDirectory("fixture")).Info;
            string work = Path.Combine(rig.TempRoot, "not-staged");
            foreach (UpstreamImageInfo bad in new[]
            {
                image with { RootFsTotalBytes = 0 },
                image with { RootFsTotalBytes = image.Root.LengthBytes + 1 },
                image with { Root = image.Root with { LengthBytes = 64L * InstallConstants.Gibibyte } },
            })
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => InstallPlanner.PrepareInstallAsync(
                    snapshot, bad, 8, work));
            }
            Assert.False(Directory.Exists(work));
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public void Work_space_covers_both_payloads_and_readbacks_with_a_4k_padded_root()
    {
        var esp = new UpstreamPartitionRange(1, 512, 525336576, "esp", null, null);
        var boot = new UpstreamPartitionRange(2, 512 + esp.LengthBytes, 1073741824, "boot", null, null);
        var root = new UpstreamPartitionRange(3, boot.StartByte + boot.LengthBytes, 28841066496L - 512, "root", null, null);
        var image = new UpstreamImageInfo("test.img.gz", 0, "", null, esp, boot, root, 0, "", Array.Empty<string>(), 0, null);
        long expected = esp.LengthBytes + 2 * (536870912L + boot.LengthBytes + 28841066496L + 8388608L);
        Assert.Equal(expected, InstallPlanner.EstimateWorkBytes(image, 4096));
        Assert.Equal(expected - 1024, InstallPlanner.EstimateWorkBytes(image, 512));
        Assert.Throws<OverflowException>(() => InstallPlanner.EstimateWorkBytes(
            image with { Root = root with { LengthBytes = long.MaxValue } }, 4096));
    }

    [Fact]
    public void Root_payload_is_zero_padded_to_a_4k_sector()
    {
        string directory = Path.Combine(Path.GetTempPath(), "armada-pad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "root.img");
            byte[] original = new byte[4096 + 512];
            new Random(2609).NextBytes(original);
            File.WriteAllBytes(path, original);

            long padded = InstallPlanner.PadFileToSector(path, 4096);

            byte[] actual = File.ReadAllBytes(path);
            Assert.Equal(8192, padded);
            Assert.Equal(8192, actual.Length);
            Assert.Equal(original, actual[..original.Length]);
            Assert.All(actual.Skip(original.Length), value => Assert.Equal(0, value));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
