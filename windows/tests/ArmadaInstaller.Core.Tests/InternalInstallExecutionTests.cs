using System;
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

/// <summary>
/// Plan task 4: the full offline install flow against the simulated device — plan, zero-write
/// guarantees, GPT drift rejection, execution, readback evidence, and the unaffected-LUN guard.
/// </summary>
public sealed class InternalInstallExecutionTests
{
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
        GptPartitionSpec Misc)> CreateOpenAblPlanAsync()
    {
        TestRig rig = TestRig.Create(model: "Odin3", soc: "SM8750");
        IReadOnlyList<GptPartitionSpec> miscSpecs = Array.Empty<GptPartitionSpec>();
        for (int lun = 0; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            if (lun == 1)
            {
                (miscSpecs, _, _) = DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device, lun, new[] { ("misc", 4096L) }, withUserdata: true);
            }
            else if (lun == 2)
            {
                DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device,
                    lun,
                    new[]
                    {
                        ("abl_a", 4096L),
                        ("abl_b", 4096L),
                        ("uefivarstore", 1024L),
                    },
                    withUserdata: false);
            }
            else
            {
                DeviceLayoutFactory.WriteFactoryLayout(
                    rig.Device, lun, new[] { ("xbl_a", 128L) }, withUserdata: false);
            }
        }

        GptPartitionSpec misc = miscSpecs.Single(partition => partition.Name == "misc");
        long settingsSectors = OpenAblSettingsStore.StoreSize / 512;
        byte[] originalStore = OpenAblSettingsStore.FormatEmpty();
        originalStore = OpenAblSettingsStore.SetEntry(
            originalStore, "CustomFlag", new byte[] { 0x5A, 0x00, 0xA5 });
        rig.Device.WriteSectors(
            1,
            misc.StartSector + misc.SectorCount - settingsSectors,
            originalStore);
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
            openAblLanguage: OpenAblSettingsStore.ChineseLanguage);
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

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("scratch"), confirmed: true);

            Assert.True(result.GptVerified);
            Assert.Contains(result.Items, item => item.Id == "esp" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "boot" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "root" && item.Verified);
            Assert.Contains(result.Items, item => item.Id == "userdata-zero" && item.Verified);
            Assert.All(result.Items, item => Assert.Equal(item.WriteSha256, item.ReadbackSha256));

            // The committed table matches the plan exactly.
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

            // The ESP payload bytes landed in the ARMADA partition (first 4 KiB match the plan file).
            var esp = committed.Partitions.First(partition => partition.Name == "ARMADA");
            byte[] espOnDevice = rig.Device.ReadSectors(1, esp.StartSector, 8);
            byte[] espPlanHead = new byte[4096];
            await using (FileStream espFile = new(plan.PayloadWrites[0].SourcePath, FileMode.Open, FileAccess.Read))
            {
                _ = await espFile.ReadAsync(espPlanHead.AsMemory(0, 4096));
            }

            Assert.Equal(espPlanHead, espOnDevice);

            // The boot payload matches the fixture range byte for byte.
            var bootPartition = committed.Partitions.First(partition => partition.Name == "ARMADA_BOOT");
            byte[] bootOnDevice = rig.Device.ReadSectors(1, bootPartition.StartSector, fixture.BootBytes.Length / 512);
            Assert.Equal(TestRig.Sha256Hex(fixture.BootBytes), TestRig.Sha256Hex(bootOnDevice));

            // The root payload matches the fixture range byte for byte.
            var rootPartition = committed.Partitions.First(partition => partition.Name == "ARMADA_ROOT");
            byte[] rootOnDevice = rig.Device.ReadSectors(1, rootPartition.StartSector, fixture.RootBytes.Length / 512);
            Assert.Equal(TestRig.Sha256Hex(fixture.RootBytes), TestRig.Sha256Hex(rootOnDevice));

            // The userdata head is zeroed (the fresh-mode reset).
            byte[] head = rig.Device.ReadSectors(1, userdataBefore.StartSector, 16);
            Assert.All(head, b => Assert.Equal(0, b));

            // Uninvolved LUNs kept their GPT.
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
    [InlineData("openabl-settings")]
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

    [Fact]
    public async Task Full_install_flashes_openabl_and_writes_verified_model_language_and_rotation()
    {
        var (rig, plan, misc) = await CreateOpenAblPlanAsync();
        using (rig)
        {
            Assert.Equal(3, plan.OpenAblWrites.Count);
            Assert.NotNull(plan.OpenAblPreparation);
            Assert.Equal("AYN Odin 3", plan.OpenAblPreparation.Model);
            Assert.Equal(OpenAblSettingsStore.ChineseLanguage, plan.OpenAblPreparation.Language);
            InstallWriteItem settingsWrite = plan.OpenAblWrites.Single(
                write => write.Id == "openabl-settings");
            Assert.Equal(plan.OpenAblPreparation.TargetSettingsSha256, settingsWrite.Sha256);
            Assert.Equal(
                misc.StartSector + misc.SectorCount,
                settingsWrite.StartSector + settingsWrite.SectorCount);
            Assert.Equal(4096, settingsWrite.LengthBytes);
            Assert.Contains("AYN Odin 3", plan.ConfirmationSummary, StringComparison.Ordinal);
            byte[] miscHeadBefore = rig.Device.ReadSectors(1, misc.StartSector, 8);
            byte[] legacyVarStoreHeadBefore = rig.Device.ReadSectors(2,
                plan.Snapshot.FindPartition(2, "uefivarstore")!.StartSector, 8);

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("execute-openabl"), confirmed: true);

            Assert.Equal(9, result.Items.Count);
            Assert.All(result.Items, item => Assert.True(item.Verified));
            Assert.Equal(
                new[] { "openabl-abl-a", "openabl-abl-b", "openabl-settings" },
                result.Items.Take(3).Select(item => item.Id).ToArray());
            byte[] committedStore = rig.Device.ReadSectors(
                settingsWrite.Lun, settingsWrite.StartSector, settingsWrite.SectorCount);
            OpenAblMiscTarget settings = OpenAblSettingsStore.ReadTarget(committedStore);
            Assert.Equal("AYN Odin 3", settings.DeviceModel);
            Assert.Equal("AYN Odin 3", settings.DeviceModelRotationFor);
            Assert.Equal(plan.OpenAblPreparation.Rotation, settings.DeviceModelRotation);
            Assert.Equal("ZhHans", settings.MenuLanguage);
            Assert.Equal(OpenAblSettingsStore.AndroidBootMode, settings.BootMode);
            Assert.Equal(new byte[] { 0x5A, 0x00, 0xA5 },
                OpenAblSettingsStore.ReadEntry(committedStore, "CustomFlag"));
            Assert.Equal(await File.ReadAllBytesAsync(settingsWrite.SourcePath), committedStore);

            // Only misc's final 4 KiB changed. Android's BCB area and the legacy UEFI store are untouched.
            Assert.Equal(miscHeadBefore, rig.Device.ReadSectors(1, misc.StartSector, 8));
            Assert.Equal(legacyVarStoreHeadBefore, rig.Device.ReadSectors(2,
                plan.Snapshot.FindPartition(2, "uefivarstore")!.StartSector, 8));
        }
    }

    [Fact]
    public async Task Openabl_settings_semantic_noop_has_no_device_write_item()
    {
        var (rig, firstPlan, _) = await CreateOpenAblPlanAsync();
        using (rig)
        {
            InstallWriteItem firstSettings = firstPlan.OpenAblWrites.Single(
                write => write.Id == "openabl-settings");
            rig.Device.WriteSectors(
                firstSettings.Lun,
                firstSettings.StartSector,
                await File.ReadAllBytesAsync(firstSettings.SourcePath));
            DeviceSnapshot snapshot = await DeviceSnapshotProbe.CaptureAsync(
                rig.Session, rig.NewScratchDirectory("snapshot-openabl-noop"));

            InstallPlan plan = await InstallPlanner.PrepareInstallAsync(
                snapshot,
                firstPlan.Image,
                8,
                rig.NewScratchDirectory("plan-openabl-noop"),
                openAblSession: rig.Session,
                openAblLanguage: OpenAblSettingsStore.ChineseLanguage);

            Assert.Equal(2, plan.OpenAblWrites.Count);
            Assert.DoesNotContain(plan.OpenAblWrites, write => write.Id == "openabl-settings");
            Assert.NotNull(plan.OpenAblPreparation);
            Assert.Equal(plan.OpenAblPreparation.OriginalSettingsSha256,
                plan.OpenAblPreparation.TargetSettingsSha256);

            InstallExecutionResult result = await InstallExecutor.ExecuteAsync(
                plan, rig.Session, rig.NewScratchDirectory("execute-openabl-noop"), confirmed: true);
            Assert.Equal(8, result.Items.Count);
            Assert.DoesNotContain(result.Items, item => item.Id == "openabl-settings");
            Assert.Equal(await File.ReadAllBytesAsync(firstSettings.SourcePath),
                rig.Device.ReadSectors(
                    firstSettings.Lun, firstSettings.StartSector, firstSettings.SectorCount));
        }
    }
}
