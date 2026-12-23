using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class RecoveryProfileFactoryTests
{
    private const string Selected = "[DEBUG] Bus Name: QUSB_BULK_CID:045A_SN:" + TestRig.SerialHex;
    private const string Warm = "[DEBUG] Device returned Firehose XML while probing Sahara command mode.";
    private const string IdentityLine = "ARMADA_EDL_IDENTITY_V1 serial=" + TestRig.SerialHex +
        " hwid=" + TestRig.HardwareIdHex;
    private static readonly ProcessResult Firehose = new(1, Selected, Warm);
    private static readonly ProcessResult ResetEdl = new(0, Selected +
        "\n[DEBUG] Power command 'Edl' sent successfully.\n[INFO] Device should now be resetting.", "");
    private static readonly ProcessResult Sahara = new(0, IdentityLine, "");

    private sealed class IdentityRunner(params ProcessResult[] results) : ICommandRunner
    {
        public List<ProcessCommand> Commands { get; } = new();
        public Action<ProcessCommand>? OnCommand { get; init; }

        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            OnCommand?.Invoke(command);
            return Task.FromResult(results[Commands.Count - 1]);
        }
    }

    private static Task<(EdlRawIdentity Identity, EdlEntryResult Entry)> DetectManual(TestRig rig, IdentityRunner runner, Func<string, bool> confirm)
    {
        var (endpoint, serial) = EdlEndpointReader.ReadEndpoint(rig.Discovery);
        return EdlHardwareDetection.DetectManualIdentityAsync(rig.Toolchain.ClientPath, runner, rig.Discovery,
            new EdlEntryResult(null, endpoint, serial), confirm, CancellationToken.None);
    }

    [Fact]
    public async Task Manual_Sahara_identity_does_not_request_reentry()
    {
        using var rig = TestRig.Create();
        var runner = new IdentityRunner(Sahara);
        var (identity, _) = await DetectManual(rig, runner, _ => throw new InvalidOperationException("Unexpected prompt"));
        Assert.Equal(TestRig.HardwareIdHex, identity.FullHardwareId);
        Assert.Contains("identify", Assert.Single(runner.Commands).Arguments);
    }

    [Fact]
    public async Task Manual_Firehose_reenters_once_then_reads_fresh_Sahara_identity()
    {
        using var rig = TestRig.Create();
        var afterReentry = FakeEdlEndpointDiscovery.Endpoint(TestRig.SerialHex, "5&98765432&0&2");
        var runner = new IdentityRunner(Firehose, ResetEdl, Firehose, Sahara)
        {
            OnCommand = command =>
            {
                if (command.Arguments.Contains("reset"))
                {
                    rig.Discovery.Present[0] = afterReentry;
                }
            },
        };
        int prompts = 0;
        var (identity, reconnected) = await DetectManual(rig, runner, serial =>
        {
            Assert.Equal(TestRig.SerialHex, serial);
            prompts++;
            return true;
        });
        Assert.Equal(1, prompts);
        Assert.Equal(afterReentry.DeviceInstanceId, identity.DeviceInstanceId);
        Assert.Equal(afterReentry, reconnected.Endpoint);
        Assert.Equal(TestRig.HardwareIdHex, identity.FullHardwareId);
        Assert.Collection(runner.Commands,
            probe => Assert.Contains("identify", probe.Arguments),
            reset => Assert.Equal(new[] { "reset", "--mode", "Edl", "--delay", "0", "--vid", "05C6", "--pid",
                "9008", "--loglevel", "Debug" }, reset.Arguments),
            retry => Assert.Contains("identify", retry.Arguments),
            ready => Assert.Contains("identify", ready.Arguments));
    }

    [Fact]
    public async Task Manual_Firehose_decline_leaves_device_in_place()
    {
        using var rig = TestRig.Create();
        var runner = new IdentityRunner(Firehose);
        await Assert.ThrowsAsync<FirehoseActiveException>(() => DetectManual(rig, runner, _ => false));
        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData(Selected, "Mode detected: Sahara/Firehose")]
    [InlineData(Selected, "Sahara command-mode handshake failed")]
    [InlineData("[DEBUG] Bus Name: QUSB_BULK_CID:045A_SN:ABABABAB", Warm)]
    [InlineData("[DEBUG] Found device on bus QUSB_BULK_CID:045A_SN:A1B2C3D4", Warm)]
    public async Task Manual_ambiguous_probe_or_unbound_serial_cannot_trigger_reset(string selected, string reason)
    {
        using var rig = TestRig.Create();
        var runner = new IdentityRunner(new ProcessResult(1, selected, reason));
        bool prompted = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DetectManual(rig, runner, _ => prompted = true));
        Assert.False(prompted);
        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData(1, "Power command 'Edl' sent successfully.\nDevice should now be resetting.")]
    [InlineData(0, "Power command 'Reset' sent successfully.\nDevice should now be resetting.")]
    [InlineData(0, "Device should now be resetting.")]
    public async Task Manual_unconfirmed_EDL_reentry_stops_without_another_reset(int code, string reply)
    {
        using var rig = TestRig.Create();
        var runner = new IdentityRunner(Firehose, new ProcessResult(code, Selected + "\n" + reply, ""));
        await Assert.ThrowsAsync<IOException>(() => DetectManual(rig, runner, _ => true));
        Assert.Equal(2, runner.Commands.Count);
    }

    [Fact]
    public void Real_odin2_recovery_folder_creates_a_bound_only_after_live_identify_template()
    {
        ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices.Single(item =>
            item.DisplayName == "AYN Odin 2");
        string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "odin2_2024-01-31");

        DeviceProfile template = RecoveryProfileFactory.CreateFromFolder(device, folder);

        Assert.True(template.IsLoaderTemplate);
        Assert.False(template.IsComplete);
        Assert.Equal("AYN Odin 2", template.Model);
        Assert.Equal("SM8550", template.Soc);
        Assert.Equal(6, template.Storage.LunCount);
        Assert.Equal(0, template.Storage.UserdataLun);
        Assert.Equal(0, template.AndroidInit.MiscLun);
        Assert.Equal("none", template.AndroidInit.Strategy);
        Assert.Equal(6, template.Storage.ExpectedSectorSizes.Count);
        Assert.All(template.Storage.ExpectedSectorSizes.Values, size => Assert.Equal(4096, size));
        DeviceLoaderMaterial loader = Assert.Single(template.Materials);
        Assert.Equal(1616740, loader.Bytes);
        Assert.Equal("b2a92da3eb6742e6e238faf614f5f48043d34581ca49e15d7703ec20db24aa80", loader.Sha256);
        Assert.Equal(folder, template.LoaderSourceDirectory);
        Assert.Same(template, ArmadaDeviceCatalog.FindProfileTemplate(device, new[] { template }));

        const string liveHardwareId = "001234e100000000";
        DeviceProfile bound = template.BindHardwareIdentity(liveHardwareId);
        Assert.True(bound.IsComplete);
        Assert.Equal(liveHardwareId.ToUpperInvariant(), bound.FullHardwareId);
        Assert.Equal(template.LoaderSourceDirectory, bound.LoaderSourceDirectory);
        Assert.Equal(loader.Sha256, bound.Materials.Single().Sha256);
        Assert.Throws<InvalidOperationException>(() => bound.BindHardwareIdentity("00abcdE100000000"));
    }

    [Fact]
    public async Task Raw_sahara_identity_does_not_require_a_pre_existing_profile()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfileCatalog.ReplaceAll(Array.Empty<DeviceProfile>());

        EdlRawIdentity identity = await EdlHardwareDetection.DetectRawIdentityAsync(
            rig.Toolchain.ClientPath, rig.Runner, rig.Discovery, TestRig.SerialHex);

        Assert.Equal(TestRig.SerialHex, identity.BusSerialHex);
        Assert.Equal(TestRig.HardwareIdHex, identity.FullHardwareId);
        Assert.Null(EdlHardwareDetection.ResolveKnownProfile(identity.FullHardwareId));
    }

    [Fact]
    public void Recovery_folder_rejects_multiple_loader_candidates_before_reading_xml()
    {
        string directory = Path.Combine(Path.GetTempPath(), "armada-recovery-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] elf = { 0x7F, 0x45, 0x4C, 0x46, 1, 2, 3 };
            File.WriteAllBytes(Path.Combine(directory, "xbl_s_devprg_ns.melf"), elf);
            File.WriteAllBytes(Path.Combine(directory, "prog_firehose_ddr.elf"), elf);
            ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices[0];

            InvalidDataException failure = Assert.Throws<InvalidDataException>(() =>
                RecoveryProfileFactory.CreateFromFolder(device, directory));
            Assert.Contains("loader", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Complete_lun_recovery_folder_uses_the_same_strict_gpt_decoder()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "prog_ufs_firehose_sm8250_lite_lp5.elf"),
                new byte[] { 0x7F, 0x45, 0x4C, 0x46, 1, 2, 3 });
            for (int lun = 0; lun < 6; lun++)
            {
                var partitions = new List<GptPartitionSpec>
                {
                    new(1, $"lun{lun}-data", "44444444-4444-4444-4444-444444444444",
                        Guid.NewGuid(), 8, 8),
                };
                if (lun == 0)
                {
                    partitions.Add(new GptPartitionSpec(2, "misc",
                        "55555555-5555-5555-5555-555555555555", Guid.NewGuid(), 16, 8));
                    partitions.Add(new GptPartitionSpec(3, "userdata",
                        "66666666-6666-6666-6666-666666666666", Guid.NewGuid(), 24, 16));
                }

                WriteCompleteLun(Path.Combine(directory, $"lun{lun}_complete.bin"), partitions);
            }

            ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices.Single(item =>
                item.DisplayName == "Retroid Pocket Flip2");
            DeviceProfile template = RecoveryProfileFactory.CreateFromFolder(device, directory);

            Assert.True(template.IsLoaderTemplate);
            Assert.False(template.IsComplete);
            Assert.Equal(device.DisplayName, template.Model);
            Assert.Equal(6, template.Storage.LunCount);
            Assert.Equal(0, template.Storage.UserdataLun);
            Assert.Equal(0, template.AndroidInit.MiscLun);
            Assert.All(template.Storage.ExpectedSectorSizes.Values, size => Assert.Equal(4096, size));
            Assert.Contains("Full-LUN", template.SourceReview, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Primary_only_lun_image_is_strictly_decoded_without_claiming_backup_coverage()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "prog_firehose.elf"),
                new byte[] { 0x7F, 0x45, 0x4C, 0x46 });
            WriteCompleteLun(Path.Combine(directory, "lun0_complete.bin"), new[]
            {
                new GptPartitionSpec(1, "misc", "55555555-5555-5555-5555-555555555555",
                    Guid.NewGuid(), 8, 8),
                new GptPartitionSpec(2, "userdata", "66666666-6666-6666-6666-666666666666",
                    Guid.NewGuid(), 16, 8),
            }, omitBackup: true);

            DeviceProfile template = RecoveryProfileFactory.CreateFromFolder(
                ArmadaDeviceCatalog.Devices[0], directory);
            Assert.True(template.IsLoaderTemplate);
            Assert.Equal(0, template.Storage.UserdataLun);
            Assert.Contains("primary-only", template.SourceReview, StringComparison.Ordinal);
            Assert.Contains("Live primary and backup GPT", template.SourceReview, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Complete_lun_recovery_folder_rejects_gaps_and_mixed_formats()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "prog_firehose.elf"),
                new byte[] { 0x7F, 0x45, 0x4C, 0x46 });
            File.WriteAllBytes(Path.Combine(directory, "lun0_complete.bin"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(directory, "lun2_complete.bin"), Array.Empty<byte>());
            ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices[0];
            Assert.Throws<InvalidDataException>(() =>
                RecoveryProfileFactory.CreateFromFolder(device, directory));

            File.Delete(Path.Combine(directory, "lun2_complete.bin"));
            File.WriteAllText(Path.Combine(directory, "rawprogram0.xml"), "<data />");
            InvalidDataException mixed = Assert.Throws<InvalidDataException>(() =>
                RecoveryProfileFactory.CreateFromFolder(device, directory));
            Assert.Contains("rawprogram", mixed.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Complete_lun_recovery_folder_rejects_damaged_backup_or_primary_gpt()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "prog_firehose.elf"),
                new byte[] { 0x7F, 0x45, 0x4C, 0x46 });
            string image = Path.Combine(directory, "lun0_complete.bin");
            WriteCompleteLun(image, new[]
            {
                new GptPartitionSpec(1, "misc", "55555555-5555-5555-5555-555555555555",
                    Guid.NewGuid(), 8, 8),
                new GptPartitionSpec(2, "userdata", "66666666-6666-6666-6666-666666666666",
                    Guid.NewGuid(), 16, 8),
            });
            using (FileStream stream = File.OpenWrite(image))
            {
                stream.Position = stream.Length - 4096;
                stream.WriteByte(0);
            }

            Assert.Throws<InvalidDataException>(() => RecoveryProfileFactory.CreateFromFolder(
                ArmadaDeviceCatalog.Devices[0], directory));

            using (var stream = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Position = stream.Length - 4096;
                stream.WriteByte((byte)'E');
                stream.Position = 4096 + 56; // disk GUID: header CRC must now fail
                int original = stream.ReadByte();
                stream.Position = 4096 + 56;
                stream.WriteByte((byte)(original ^ 1));
            }

            Assert.Throws<InvalidDataException>(() => RecoveryProfileFactory.CreateFromFolder(
                ArmadaDeviceCatalog.Devices[0], directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "armada-full-lun-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void WriteCompleteLun(
        string path, IReadOnlyList<GptPartitionSpec> partitions, bool omitBackup = false)
    {
        const int sectorSize = 4096;
        const long totalSectors = 256;
        (byte[] primary, byte[] backup) = GptBuilder.Build(
            sectorSize, totalSectors, Guid.NewGuid(), 6, totalSectors - 7, 128, partitions);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.SetLength((omitBackup ? 128 : totalSectors) * sectorSize);
        stream.Position = 0;
        stream.Write(primary);
        if (!omitBackup)
        {
            stream.Position = stream.Length - backup.Length;
            stream.Write(backup);
        }
    }
}
