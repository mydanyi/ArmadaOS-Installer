using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Execution;
using ArmadaInstaller.Core.Snapshot;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class InternalInstallExecutionTests
{
    private sealed class TransferRecorder : IProgress<EdlTransferProgress>
    {
        public List<EdlTransferProgress> Events { get; } = new();
        public void Report(EdlTransferProgress value) => Events.Add(value);
    }

    private static async Task<(TestRig Rig, DeviceSnapshot Snapshot, FixtureImage Fixture)> CreateReadyRigAsync()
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
        FixtureImage fixture = FixtureImage.Build(rig.NewScratchDirectory("fixture"));
        return (rig, snapshot, fixture);
    }

    private static async Task<(
        TestRig Rig,
        InstallPlan Plan,
        GptPartitionSpec Misc)> CreateOpenAblPlanAsync(int sectorSize = 4096, byte language = 1, bool alreadySet = false)
    {
        TestRig rig = TestRig.Create(device =>
        {
            device.AddLun(1, sectorSize, 98_000_000L * 512 / sectorSize);
            device.AddLun(4, sectorSize, 16384);
        }, model: "Odin3 Portal", soc: "SM8750");
        IReadOnlyList<GptPartitionSpec> miscSpecs = Array.Empty<GptPartitionSpec>();
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.RemoveOpenAblGroups(original);
        UefiVarStoreFixture.SetGenerations(original, 38);
        if (alreadySet)
        {
            original = UefiVarStore.Rewrite(original, "AYN Odin 3 Portal", language, 270);
        }
        for (int lun = 0; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            if (lun == 1)
            {
                (miscSpecs, _, _) = DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device, lun, new[] { ("misc", 4096L) }, withUserdata: true);
            }
            else if (lun == 4)
            {
                var (specs, _, _) = DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device, lun, new[]
                    {
                        ("uefivarstore", original.LongLength / sectorSize),
                        ("abl_a", 1048576L / sectorSize),
                        ("abl_b", 1048576L / sectorSize),
                    }, withUserdata: false);
                rig.Device.WriteSectors(lun, specs.Single(p => p.Name == "uefivarstore").StartSector, original);
            }
            else
            {
                DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device, lun, new[] { ("xbl_a", 128L) }, withUserdata: false);
            }
        }

        GptPartitionSpec misc = miscSpecs.Single(partition => partition.Name == "misc");
        rig.Device.WriteSectors(1, misc.StartSector + misc.SectorCount - 8, DeviceLayoutFactory.Marker(0x5A));
        DeviceSnapshot snapshot = await DeviceSnapshotProbe.CaptureAsync(
            rig.Session, rig.NewScratchDirectory("snapshot-openabl"));
        FixtureImage fixture = FixtureImage.Build(
            rig.NewScratchDirectory("fixture-openabl"), includeOdin3OpenAbl: true);
        InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
            snapshot,
            fixture.Info,
            8,
            rig.NewScratchDirectory("plan-openabl"),
            openAblSession: rig.Session,
            openAblLanguage: language);
        return (rig, plan, misc);
    }

    [Fact]
    public async Task Execute_without_confirmation_writes_nothing()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));

            int writesBefore = rig.Device.WriteCommandCount;
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => InstallExecutor.ExecuteAsync(
                    plan, rig.Session, rig.NewScratchDirectory("scratch"), confirmed: false));
            Assert.Equal(writesBefore, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Execute_aborts_with_zero_writes_when_the_gpt_changed_after_planning()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));

            // Perturb the target LUN's GPT after planning.
            (int sectorSize, long totalSectors) = rig.Device.Geometry(1);
            rig.Device.FillBytes(1, 2 * sectorSize, DeviceLayoutFactory.Marker(0xEE));

            int writesBefore = rig.Device.WriteCommandCount;
            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => InstallExecutor.ExecuteAsync(
                    plan, rig.Session, rig.NewScratchDirectory("scratch"), confirmed: true));

            Assert.Contains("安装已中止，未写入任何数据", failure.Message);
            Assert.Equal(writesBefore, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Full_install_writes_payloads_commits_gpt_and_zeroes_userdata()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));

            // Baseline evidence of the untouched sibling LUN.
            byte[] lun2GptBefore = rig.Device.ReadSectors(2, 0, 34);
            var transfers = new TransferRecorder();

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("scratch"), confirmed: true,
                transferProgress: transfers);

            var expectedSizes = plan.EnumerateWrites().Select(write => write.LengthBytes).ToArray();
            foreach (var direction in new[] { EdlTransferDirection.Write, EdlTransferDirection.Read })
            {
                var checks = transfers.Events.Where(update => update.Direction == direction
                    && update.Phase != EdlTransferPhase.Transferring && update.CompletedBytes == 0);
                Assert.Equal(expectedSizes, checks.Select(update => update.TotalBytes));
                long rootSize = plan.PayloadWrites.Single(write => write.Id == "root").LengthBytes;
                Assert.Contains(transfers.Events, update => update.Direction == direction
                    && update.Phase == EdlTransferPhase.Transferring && update.TotalBytes == rootSize
                    && update.CompletedBytes > 0 && update.CompletedBytes < rootSize);
            }

            Assert.True(result.GptVerified);
            Assert.Contains(result.Items, item => item.Id == "esp" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "boot" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "root" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "userdata-zero" && item.Verified);
            Assert.All(result.Items, item => Assert.Equal(item.WriteSha256, item.ReadbackSha256));

            GptTable committed = await DeviceSnapshotProbe.RereadGptAsync(
                rig.Session, 1, rig.NewScratchDirectory("verify"));
            Assert.Equal(plan.NewTable.Count, committed.Partitions.Count);
            Assert.Contains(committed.Partitions, partition => partition.Name == "ARMADA");
            Assert.Contains(committed.Partitions, partition => partition.Name == "ARMADA_BOOT");
            Assert.Contains(committed.Partitions, partition => partition.Name == "ARMADA_ROOT");

            var userdataBefore = snapshot.Userdata!;
            var userdataAfter = committed.Partitions.First(partition => partition.Name == "userdata");
            Assert.True(userdataAfter.SectorCount < userdataBefore.SectorCount);
            Assert.Equal(userdataBefore.StartSector, userdataAfter.StartSector);
            Assert.Equal(userdataBefore.PartUuid, userdataAfter.PartUuid);

            var esp = committed.Partitions.First(partition => partition.Name == "ARMADA");
            byte[] espOnDevice = rig.Device.ReadSectors(1, esp.StartSector, 8);
            byte[] espPlanHead = new byte[4096];
            await using (FileStream espFile = new(plan.PayloadWrites[0].SourcePath, FileMode.Open, FileAccess.Read))
            {
                _ = await espFile.ReadAsync(espPlanHead.AsMemory(0, 4096));
            }

            Assert.Equal(espPlanHead, espOnDevice);

            var bootPartition = committed.Partitions.First(partition => partition.Name == "ARMADA_BOOT");
            byte[] bootOnDevice = rig.Device.ReadSectors(1, bootPartition.StartSector, fixture.BootBytes.Length / 512);
            Assert.Equal(TestRig.Sha256Hex(fixture.BootBytes), TestRig.Sha256Hex(bootOnDevice));

            var rootPartition = committed.Partitions.First(partition => partition.Name == "ARMADA_ROOT");
            byte[] rootOnDevice = rig.Device.ReadSectors(1, rootPartition.StartSector, fixture.RootBytes.Length / 512);
            Assert.Equal(TestRig.Sha256Hex(fixture.RootBytes), TestRig.Sha256Hex(rootOnDevice));

            byte[] head = rig.Device.ReadSectors(1, userdataBefore.StartSector, 16);
            Assert.All(head, b => Assert.Equal(0, b));

            byte[] lun2GptAfter = rig.Device.ReadSectors(2, 0, 34);
            Assert.Equal(lun2GptBefore, lun2GptAfter);
        }
    }

    [Fact]
    public async Task Full_install_reboots_only_after_every_write_and_gpt_check()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));
            string scratch = rig.NewScratchDirectory("scratch-reset");

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, scratch, confirmed: true, resetAfterVerified: true);

            Assert.True(result.GptVerified);
            Assert.True(result.ResetAccepted);
            Assert.Null(result.ResetFailure);
            Assert.Equal(6, result.Items.Count);
            Assert.All(result.Items, item => Assert.True(item.Verified));
            Assert.False(rig.Device.InEdlMode);
            Assert.False(rig.Session.HasInitialSaharaProof);

            string journalPath = Assert.Single(Directory.GetFiles(scratch, "install-journal-*.jsonl"));
            string[] journal = await File.ReadAllLinesAsync(journalPath);
            Assert.Equal(6, journal.Count(line => line.Contains("\"stage\":\"verified\"", StringComparison.Ordinal)));
            Assert.Single(journal, line => line.Contains("\"stage\":\"gpt-decoded\"", StringComparison.Ordinal));
            Assert.Contains("\"stage\":\"reset-accepted\"", journal[^1], StringComparison.Ordinal);
            Assert.DoesNotContain(journal, line => line.Contains("\"stage\":\"failed\"", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Full_install_reports_reset_failure_without_undervaluing_verified_writes()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));
            string scratch = rig.NewScratchDirectory("scratch-reset-failure");
            rig.Runner.FailNextReset = true;

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, scratch, confirmed: true, resetAfterVerified: true);

            Assert.True(result.GptVerified);
            Assert.False(result.ResetAccepted);
            Assert.False(string.IsNullOrWhiteSpace(result.ResetFailure));
            Assert.Equal(6, result.Items.Count);
            Assert.All(result.Items, item => Assert.True(item.Verified));
            Assert.True(rig.Device.InEdlMode);

            string journalPath = Assert.Single(Directory.GetFiles(scratch, "install-journal-*.jsonl"));
            string[] journal = await File.ReadAllLinesAsync(journalPath);
            Assert.Equal(6, journal.Count(line => line.Contains("\"stage\":\"verified\"", StringComparison.Ordinal)));
            Assert.Contains("\"stage\":\"reset-failed\"", journal[^1], StringComparison.Ordinal);
            Assert.Contains("\"writesVerified\":true", journal[^1], StringComparison.Ordinal);
            Assert.DoesNotContain(journal, line => line.Contains("\"stage\":\"failed\"", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Execute_records_a_journal_and_survives_failure_evidence()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));
            string scratch = rig.NewScratchDirectory("scratch");

            // Corrupt the first payload on disk: the executor must refuse before any device write.
            await File.WriteAllBytesAsync(plan.PayloadWrites[0].SourcePath, new byte[128]);

            IOException failure = await Assert.ThrowsAsync<IOException>(
                () => InstallExecutor.ExecuteAsync(plan, rig.Session, scratch, confirmed: true));
            Assert.Contains("不符", failure.Message);
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Execute_preflights_a_later_payload_hash_before_any_device_write()
    {
        var (rig, snapshot, fixture) = await CreateReadyRigAsync();
        using (rig)
        {
            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot, fixture.Info, 8, rig.NewScratchDirectory("plan"));
            string scratch = rig.NewScratchDirectory("scratch-late-payload");
            byte[] backup = await File.ReadAllBytesAsync(plan.GptBackupWrite.SourcePath);
            backup[backup.Length / 2] ^= 0x5A;
            await File.WriteAllBytesAsync(plan.GptBackupWrite.SourcePath, backup);

            IOException failure = await Assert.ThrowsAsync<IOException>(
                () => InstallExecutor.ExecuteAsync(plan, rig.Session, scratch, confirmed: true));

            Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, rig.Device.WriteCommandCount);
            string journalPath = Assert.Single(Directory.GetFiles(scratch, "install-journal-*.jsonl"));
            string[] journal = await File.ReadAllLinesAsync(journalPath);
            string failed = Assert.Single(journal, line => line.Contains("\"stage\":\"failed\"", StringComparison.Ordinal));
            Assert.Contains("\"stage\":\"local-payload-preflight\"", failed, StringComparison.Ordinal);
            Assert.Contains("\"writeCallInvoked\":false", failed, StringComparison.Ordinal);
            Assert.Contains("\"outcomeUnknown\":false", failed, StringComparison.Ordinal);
            Assert.DoesNotContain(journal, line => line.Contains("\"stage\":\"intent\"", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("openabl-abl-a")]
    [InlineData("openabl-abl-b")]
    [InlineData("openabl-settings-0")]
    [InlineData("openabl-settings-1")]
    public async Task Execute_aborts_before_any_write_when_an_openabl_original_changes(string writeId)
    {
        var (rig, plan, _) = await CreateOpenAblPlanAsync();
        using (rig)
        {
            InstallWriteItem changed = plan.OpenAblWrites.Single(write => write.Id == writeId);
            byte[] original = rig.Device.ReadSectors(changed.Lun, changed.StartSector, changed.SectorCount);
            original[original.Length / 2] ^= 0x69;
            rig.Device.WriteSectors(changed.Lun, changed.StartSector, original);
            int writesBefore = rig.Device.WriteCommandCount;
            string scratch = rig.NewScratchDirectory("scratch-openabl-drift-" + writeId);

            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => InstallExecutor.ExecuteAsync(plan, rig.Session, scratch, confirmed: true));

            Assert.Contains("原始内容", failure.Message, StringComparison.Ordinal);
            Assert.Equal(writesBefore, rig.Device.WriteCommandCount);
            string journalPath = Assert.Single(Directory.GetFiles(scratch, "install-journal-*.jsonl"));
            string[] journal = await File.ReadAllLinesAsync(journalPath);
            string failed = Assert.Single(journal, line => line.Contains("\"stage\":\"failed\"", StringComparison.Ordinal));
            Assert.Contains("\"stage\":\"device-preflight\"", failed, StringComparison.Ordinal);
            Assert.Contains("\"writeCallInvoked\":false", failed, StringComparison.Ordinal);
            Assert.DoesNotContain(journal, line => line.Contains("\"stage\":\"intent\"", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(4096, 1)]
    [InlineData(512, 0)]
    public async Task Full_install_writes_portal_uefi_banks_and_never_touches_misc(int sectorSize, byte language)
    {
        var (rig, plan, misc) = await CreateOpenAblPlanAsync(sectorSize, language);
        using (rig)
        {
            Assert.Equal(4, plan.OpenAblWrites.Count);
            Assert.NotNull(plan.OpenAblPreparation);
            var store = plan.Snapshot.FindPartition(4, "uefivarstore")!;
            byte[] original = rig.Device.ReadSectors(4, store.StartSector, store.SectorCount);
            byte[] miscBefore = rig.Device.ReadSectors(1, misc.StartSector, misc.SectorCount);
            Assert.Contains("AYN Odin 3 Portal", plan.ConfirmationSummary, StringComparison.Ordinal);
            Assert.Contains("270°", plan.ConfirmationSummary, StringComparison.Ordinal);
            Assert.Contains("内部存储启动 Linux", plan.ConfirmationSummary, StringComparison.Ordinal);
            Assert.Equal(plan.EnumerateWrites().Sum(w => w.LengthBytes) + 2 * original.LongLength, plan.ReadbackBytes);
            for (int index = 0; index < 2; index++)
            {
                var write = plan.OpenAblWrites[2 + index];
                Assert.Equal(4, write.Lun);
                Assert.Equal(store.StartSector + (102 + 7 * index) * 4096 / sectorSize, write.StartSector);
                Assert.Equal(7 * 4096 / sectorSize, write.SectorCount);
                Assert.Equal(28672, write.LengthBytes);
            }

            string scratch = rig.NewScratchDirectory("execute-openabl");
            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, scratch, confirmed: true);

            Assert.Equal(10, result.Items.Count);
            Assert.Equal(plan.EnumerateWrites().Select(write => write.Id), result.Items.Select(item => item.Id));
            Assert.All(result.Items, item => Assert.True(item.Verified));
            Assert.Equal(
                new[] { "openabl-abl-a", "openabl-abl-b", "openabl-settings-0", "openabl-settings-1" },
                result.Items.Take(4).Select(item => item.Id).ToArray());
            byte[] committed = rig.Device.ReadSectors(4, store.StartSector, store.SectorCount);
            var expected = new OpenAblTargetSettings(1, "AYN Odin 3 Portal", 270, "AYN Odin 3 Portal", language, 0, 1);
            Assert.Equal(expected, UefiVarStore.ReadTarget(committed));
            Assert.Equal(plan.OpenAblPreparation.TargetSettingsSha256, TestRig.Sha256Hex(committed).ToLowerInvariant());
            Assert.Equal(committed, await File.ReadAllBytesAsync(Path.Combine(scratch, "readback-uefivarstore.bin")));
            UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, committed);
            UefiVarStoreFixture.AssertDescriptorMetadataPreserved(original, committed);
            Assert.Equal(miscBefore, rig.Device.ReadSectors(1, misc.StartSector, misc.SectorCount));
            InstallWriteItem esp = plan.PayloadWrites.Single(w => w.Id == "esp");
            var installed = Fat16Volume.Parse(rig.Device.ReadSectors(esp.Lun, esp.StartSector, esp.SectorCount));
            Assert.Equal(sectorSize, installed.BytesPerSector);
            string entry = System.Text.Encoding.UTF8.GetString(installed.ReadFile(Assert.Single(plan.RootGrowthEntries)));
            Assert.Contains(" systemd.wants=systemd-growfs@var.service\n", entry);
            Assert.Contains("root=UUID=10325476-98ba-dcfe-8123-456789abcdef ", entry);
            string journal = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(scratch, "install-journal-*.jsonl")));
            Assert.Contains("\"rootGrowthOnBoot\"", journal);
            Assert.Contains("\"unit\":\"systemd-growfs@var.service\"", journal);
            Assert.Contains("\"stage\":\"openabl-settings-verified\"", journal);
            Assert.Contains("\"BootMode\":0,\"BootSource\":1", journal);
        }
    }

    [Fact]
    public async Task Openabl_settings_semantic_noop_has_no_device_write_item()
    {
        var (rig, plan, _) = await CreateOpenAblPlanAsync(alreadySet: true);
        using (rig)
        {
            var store = plan.Snapshot.FindPartition(4, "uefivarstore")!;
            byte[] original = rig.Device.ReadSectors(4, store.StartSector, store.SectorCount);
            Assert.Equal(2, plan.OpenAblWrites.Count);
            Assert.NotNull(plan.OpenAblPreparation);
            Assert.Equal(plan.OpenAblPreparation.OriginalSettingsSha256,
                plan.OpenAblPreparation.TargetSettingsSha256);

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("execute-openabl-noop"), confirmed: true);
            Assert.Equal(8, result.Items.Count);
            Assert.DoesNotContain(result.Items, item => item.Id.StartsWith("openabl-settings", StringComparison.Ordinal));
            Assert.Equal(original, rig.Device.ReadSectors(4, store.StartSector, store.SectorCount));
        }
    }

    [Fact]
    public async Task Already_configured_store_still_gets_a_full_drift_check_before_first_write()
    {
        var (rig, plan, _) = await CreateOpenAblPlanAsync(alreadySet: true);
        using (rig)
        {
            var store = plan.Snapshot.FindPartition(4, "uefivarstore")!;
            rig.Device.WriteSectors(4, store.StartSector, DeviceLayoutFactory.Marker(0x44));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("drift"), confirmed: true));
            Assert.Contains("uefivarstore", error.Message);
            Assert.Equal(0, rig.Device.WriteCommandCount);
        }
    }

    [Fact]
    public async Task Failed_first_bank_readback_stops_before_second_bank_or_os_writes()
    {
        var (rig, plan, _) = await CreateOpenAblPlanAsync();
        using (rig)
        {
            var first = plan.OpenAblWrites[2];
            rig.Device.ReadbackOverrides[(first.Lun, first.StartSector, first.SectorCount)] = new byte[first.LengthBytes];
            await Assert.ThrowsAsync<IOException>(() => InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("failed-bank"), confirmed: true));
            Assert.Equal(3, rig.Device.WriteCommandCount);
            Assert.True(rig.Device.InEdlMode);
        }
    }

    [Fact]
    public async Task Mismatched_full_store_readback_blocks_os_writes_after_individual_banks_pass()
    {
        var (rig, plan, _) = await CreateOpenAblPlanAsync();
        using (rig)
        {
            var store = plan.Snapshot.FindPartition(4, "uefivarstore")!;
            rig.Device.ReadbackOverrides[(4, store.StartSector, store.SectorCount)] =
                rig.Device.ReadSectors(4, store.StartSector, store.SectorCount);
            var error = await Assert.ThrowsAsync<IOException>(() => InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("stale-store"), confirmed: true));
            Assert.Contains("UEFI", error.Message);
            Assert.Equal(4, rig.Device.WriteCommandCount);
            Assert.True(rig.Device.InEdlMode);
        }
    }
}
