using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>
/// Plan task 1: zero devices, double devices, re-enumeration of the same device, device swap,
/// handshake and read failures, 512/4096-byte LUNs, error boundaries, fake ACKs and readback
/// mismatches. Every assertion about device writes reads the simulated device's command log, and
/// the read-only entry paths must not produce a single write command.
/// </summary>
public sealed class EdlSessionTests
{
    // ------------------------------------------------------------------ entry and identity

    [Fact]
    public async Task ManualEntry_with_zero_devices_times_out_without_commands()
    {
        using TestRig rig = TestRig.Create();
        rig.Discovery.Present.Clear();

        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        await Assert.ThrowsAsync<TimeoutException>(
            () => entry.WaitForManualEntryAsync(rig.Profile, TestRig.SerialHex));

        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Equal(0, rig.Device.Commands.Count);
    }

    [Fact]
    public async Task ManualEntry_with_two_devices_fails_immediately()
    {
        using TestRig rig = TestRig.Create();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("BEEF0042", "5&AAAA&0&2"));

        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => entry.WaitForManualEntryAsync(rig.Profile));

        Assert.Contains("Expected exactly one present EDL device instance, found 2.", failure.Message);
        Assert.Equal(0, rig.Runner.Invocations);
    }

    [Fact]
    public async Task ManualEntry_with_conflicting_descriptions_fails()
    {
        using TestRig rig = TestRig.Create();
        // Same PnP instance, two interfaces disagreeing about the bus serial.
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(TestRig.SerialHex));
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("BEEF0042"));

        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => entry.WaitForManualEntryAsync(rig.Profile));
        Assert.Equal(0, rig.Runner.Invocations);
    }

    [Fact]
    public async Task Session_survives_re_enumeration_of_the_same_device()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        // The PnP instance id changes (USB port change) but the bus serial stays the same.
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(TestRig.SerialHex, "5&FFFF&0&9"));

        EdlProbeEvidence warm = await rig.Session.ProbeAsync(1, initialLoader: false);
        Assert.Equal(TestRig.SerialHex, warm.BusSerialHex);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Session_fails_after_device_swap()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        rig.Device.Commands.Clear();
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("BEEF0042"));

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: false));

        Assert.Contains("reports bus serial BEEF0042, expected A1B2C3D4", failure.Message);
        Assert.Equal(0, rig.Device.Commands.Count);
    }

    [Fact]
    public async Task Session_fails_when_the_proven_serial_changes_between_operations()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint("BEEF0042"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: false));
    }

    // ------------------------------------------------------------------ handshake and read failures

    [Fact]
    public async Task Initial_probe_with_hard_error_fails_and_leaves_session_unproven()
    {
        using TestRig rig = TestRig.Create();
        rig.Runner.Failure = SimulatedFailure.HardErrorLine;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: true));

        Assert.False(rig.Session.HasInitialSaharaProof);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Initial_probe_with_nak_fails()
    {
        using TestRig rig = TestRig.Create();
        rig.Runner.Failure = SimulatedFailure.Nak;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: true));
        Assert.False(rig.Session.HasInitialSaharaProof);
    }

    [Fact]
    public async Task Initial_probe_with_wrong_selected_serial_fails()
    {
        using TestRig rig = TestRig.Create();
        rig.Runner.Failure = SimulatedFailure.WrongSelectedSerial;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: true));
        Assert.False(rig.Session.HasInitialSaharaProof);
    }

    [Fact]
    public async Task Warm_probe_before_initial_proof_is_rejected_without_running()
    {
        using TestRig rig = TestRig.Create();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(1, initialLoader: false));
        Assert.Equal(0, rig.Runner.Invocations);
    }

    [Fact]
    public async Task Second_initial_probe_is_rejected()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.ProbeAsync(2, initialLoader: true));
    }

    [Fact]
    public async Task Initial_probe_accepts_a_live_bound_profile_without_a_complete_catalog_entry()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile template = TestRig.CreateProfile(hardwareId: null);
        DeviceProfileCatalog.ReplaceAll(new[] { template });

        EdlProbeEvidence evidence = await rig.Session.ProbeAsync(1, initialLoader: true);

        Assert.True(rig.Session.HasInitialSaharaProof);
        Assert.Equal(TestRig.HardwareIdHex, rig.Session.HardwareIdentity?.Profile.FullHardwareId);
        Assert.Same(rig.Profile, rig.Session.HardwareIdentity?.Profile);
        Assert.Equal(512, evidence.Geometry.SectorSize);
    }

    [Fact]
    public async Task Adb_reboot_entry_proves_the_soc_serial()
    {
        using TestRig rig = TestRig.Create();
        rig.Device.InEdlMode = false;   // reboot first, the endpoint appears afterwards
        var discovery = rig.Discovery;

        var entry = new EdlEntry("adb", rig.Runner, discovery, new SteppingTimeProvider());

        // EnterAsync issues the reboot and then waits; model the device appearing after the reboot
        // by replacing the (empty while not in EDL) endpoint set before the first poll.
        var android = new AndroidEntryIdentity("2718281828", rig.Profile.Model);

        // The identity derives a bus serial from the SoC serial; the device must report it.
        // Patch the device serial and endpoint to the derived value before entering.
        rig.Device.InEdlMode = true;
        string expected = EdlSerial.ExpectedBusSerial("2718281828");
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(expected));

        EdlEntryResult result = await entry.WaitForPresentAsync(android, rig.Profile);
        Assert.Equal(expected, result.BusSerialHex);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Known_android_bus_serial_is_matched_after_the_single_reboot()
    {
        using TestRig rig = TestRig.Create();
        const string expected = "01234567";
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(expected));
        var runner = new RebootOnlyRunner();
        var entry = new EdlEntry("adb", runner, rig.Discovery, new SteppingTimeProvider());

        EdlEntryResult result = await entry.EnterWithKnownBusSerialAsync(
            new AndroidEntryIdentity("0123abcd", rig.Profile.Model), rig.Profile, expected);

        Assert.Equal(expected, result.BusSerialHex);
        Assert.Equal(1, runner.Invocations);
        Assert.Equal(new[] { "reboot", "edl" }, runner.Arguments);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    private sealed class RebootOnlyRunner : ICommandRunner
    {
        public int Invocations { get; private set; }
        public string[] Arguments { get; private set; } = Array.Empty<string>();

        public Task<ProcessResult> RunAsync(
            ProcessCommand command, CancellationToken cancellationToken = default)
        {
            Invocations++;
            Arguments = command.Arguments.ToArray();
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    [Fact]
    public async Task Adb_reboot_entry_rejects_a_foreign_model()
    {
        using TestRig rig = TestRig.Create();
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        var android = new AndroidEntryIdentity("2718281828", "OTHER-MODEL");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => entry.WaitForPresentAsync(android, rig.Profile));
        Assert.Equal(0, rig.Runner.Invocations);
    }

    // ------------------------------------------------------------------ geometry: 512 / 4096

    [Fact]
    public async Task Probe_reports_4096_and_512_byte_luns_as_evidence()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync(lun: 0);

        EdlGeometry lun0 = rig.Session.GeometryOf(0)!;
        Assert.Equal(4096, lun0.SectorSize);

        EdlProbeEvidence lun1 = await rig.Session.ProbeAsync(1, initialLoader: false);
        Assert.Equal(512, lun1.Geometry.SectorSize);
        Assert.Equal(8192, lun0.TotalSectors);
        Assert.Equal(98_000_000, lun1.Geometry.TotalSectors);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Probe_of_a_lun_outside_the_profile_fails_before_any_command()
    {
        DeviceProfile narrow = new(
            "test-gen5-narrow",
            "ARMADA-TEST-GEN5",
            "SM8888-TEST",
            TestRig.HardwareIdHex,
            Array.Empty<string>(),
            EdlLoaderKind.Single,
            "loaders/firehose.bin",
            new[]
            {
                new DeviceLoaderMaterial(
                    "firehose", 36, "loaders/firehose.bin", 1024, TestRig.Sha256Hex(TestRig.FirehoseBytes())),
            },
            new DeviceStorageConfig
            {
                LunCount = 4,
                UserdataLun = 1,
            },
            new DeviceBackupConfig(),
            new DeviceAndroidInitConfig(),
            null);

        using TestRig rig = TestRig.Create();
        // Replace the toolchain/profile with the narrow profile.
        EdlToolchain toolchain = TestRig.StageToolchain(rig.TempRoot, narrow);
        using (toolchain)
        {
            var session = new EdlSession(
                toolchain,
                new EdlSessionBinding(TestRig.SerialHex),
                rig.Runner,
                rig.Discovery);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => session.ProbeAsync(4, initialLoader: true));
            Assert.Equal(0, rig.Runner.Invocations);
        }
    }

    [Fact]
    public async Task Probe_with_a_pinned_sector_size_mismatch_fails()
    {
        DeviceProfile pinned = new(
            "test-gen5-pinned",
            "ARMADA-TEST-GEN5",
            "SM8888-TEST",
            TestRig.HardwareIdHex,
            Array.Empty<string>(),
            EdlLoaderKind.Single,
            "loaders/firehose.bin",
            new[]
            {
                new DeviceLoaderMaterial(
                    "firehose", 36, "loaders/firehose.bin", 1024, TestRig.Sha256Hex(TestRig.FirehoseBytes())),
            },
            new DeviceStorageConfig
            {
                LunCount = SimulatedEdlDevice.LunCount,
                UserdataLun = 1,
                ExpectedSectorSizes = new System.Collections.Generic.Dictionary<int, int>
                {
                    [0] = 512,   // the device reports 4096 for LUN 0
                },
            },
            new DeviceBackupConfig(),
            new DeviceAndroidInitConfig(),
            null);

        using TestRig rig = TestRig.Create();
        EdlToolchain toolchain = TestRig.StageToolchain(rig.TempRoot, pinned);
        using (toolchain)
        {
            var session = new EdlSession(
                toolchain,
                new EdlSessionBinding(TestRig.SerialHex),
                rig.Runner,
                rig.Discovery);

            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => session.ProbeAsync(0, initialLoader: true));

            Assert.Contains("requires 512 bytes", failure.Message);
            Assert.False(session.HasInitialSaharaProof);
        }
    }

    // ------------------------------------------------------------------ error boundaries

    [Fact]
    public async Task Read_beyond_the_lun_end_fails_before_any_command()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        int invocationsBefore = rig.Runner.Invocations;
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Session.ReadAsync(
            1, 98_000_000, 512, Path.Combine(rig.TempRoot, "out.bin")));

        Assert.Equal(invocationsBefore, rig.Runner.Invocations);
    }

    [Fact]
    public async Task Read_with_existing_output_path_fails_before_any_command()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string existing = Path.Combine(rig.NewScratchDirectory("reads"), "existing.bin");
        File.WriteAllBytes(existing, new byte[16]);

        int invocationsBefore = rig.Runner.Invocations;
        await Assert.ThrowsAsync<IOException>(() => rig.Session.ReadAsync(1, 0, 8, existing));
        Assert.Equal(invocationsBefore, rig.Runner.Invocations);
    }

    [Fact]
    public async Task Write_with_mismatching_claimed_hash_fails_before_any_command()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string path = Path.Combine(rig.NewScratchDirectory("payloads"), "payload.bin");
        byte[] payload = new byte[8 * 512];
        new Random(7).NextBytes(payload);
        File.WriteAllBytes(path, payload);

        var claim = new VerifiedEdlFile(path, payload.Length, new string('0', 64));

        int invocationsBefore = rig.Runner.Invocations;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.WriteAsync(1, 0, claim));
        Assert.Equal(invocationsBefore, rig.Runner.Invocations);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Write_with_a_length_not_multiple_of_sector_size_fails()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string path = Path.Combine(rig.NewScratchDirectory("payloads"), "ragged.bin");
        byte[] payload = new byte[1000];
        File.WriteAllBytes(path, payload);
        var claim = new VerifiedEdlFile(path, payload.Length, TestRig.Sha256Hex(payload));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Session.WriteAsync(1, 0, claim));
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Write_that_cannot_complete_reports_an_unknown_outcome()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        var payload = rig.WritePayloadFile(
            rig.NewScratchDirectory("payloads"), "crash.bin", 8 * 512, 0x5A);
        rig.Runner.Failure = SimulatedFailure.Hang;

        IOException failure = await Assert.ThrowsAsync<IOException>(
            () => rig.Session.WriteAsync(1, 0, payload));

        Assert.Contains("outcome unknown", failure.Message);
        Assert.False(rig.Session.HasInitialSaharaProof);
    }

    [Fact]
    public async Task Write_with_a_wrong_described_range_is_rejected()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        var payload = rig.WritePayloadFile(
            rig.NewScratchDirectory("payloads"), "wrong.bin", 8 * 512, 0x66);
        rig.Runner.Failure = SimulatedFailure.WrongWriteRange;

        // A write whose validation fails after invocation is an unknown outcome and clears the proof.
        IOException failure = await Assert.ThrowsAsync<IOException>(
            () => rig.Session.WriteAsync(1, 0, payload));
        Assert.Contains("outcome unknown", failure.Message);
        Assert.False(rig.Session.HasInitialSaharaProof);
    }

    // ------------------------------------------------------------------ write / verify happy paths

    [Fact]
    public async Task Write_and_verify_round_trip_updates_the_device()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string scratch = rig.NewScratchDirectory("verify");
        VerifiedEdlFile payload = rig.WritePayloadFile(scratch, "good.bin", 16 * 512, 0xC3);

        EdlReadbackEvidence evidence = await rig.Session.WriteAndVerifyAsync(1, 4096, payload, scratch);

        Assert.True(evidence.Verified);
        Assert.Equal(16 * 512, evidence.Length);
        Assert.Equal(4096, evidence.StartSector);

        byte[] deviceBytes = rig.Device.ReadSectors(1, 4096, 16);
        Assert.Equal(payload.Sha256, TestRig.Sha256Hex(deviceBytes));
        Assert.Equal(1, rig.Device.WriteCommandCount);

        // The readback is a real device read, not a copy of the written file.
        Assert.NotEqual(evidence.Write.Command.StandardOutput, evidence.Readback.Command.StandardOutput);
    }

    [Fact]
    public async Task Write_and_verify_detects_a_fake_ack()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string scratch = rig.NewScratchDirectory("verify");
        VerifiedEdlFile payload = rig.WritePayloadFile(scratch, "fake.bin", 8 * 512, 0x77);
        rig.Runner.Failure = SimulatedFailure.FakeWriteAck;

        IOException failure = await Assert.ThrowsAsync<IOException>(
            () => rig.Session.WriteAndVerifyAsync(1, 0, payload, scratch));

        Assert.Contains("not verified", failure.Message);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }

    [Fact]
    public async Task Write_and_verify_detects_corrupted_readback()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        string scratch = rig.NewScratchDirectory("verify");
        VerifiedEdlFile payload = rig.WritePayloadFile(scratch, "flip.bin", 8 * 512, 0x11);

        // Whatever the session reads back from this range comes back flipped.
        rig.Device.ReadbackOverrides[(1, 0, 8)] = new byte[8 * 512];

        IOException failure = await Assert.ThrowsAsync<IOException>(
            () => rig.Session.WriteAndVerifyAsync(1, 0, payload, scratch));

        Assert.Contains("not verified", failure.Message);
        Assert.Equal(1, rig.Device.WriteCommandCount);
    }

    // ------------------------------------------------------------------ erase and reset

    [Fact]
    public async Task Erase_clears_the_requested_range_and_is_logged()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        rig.Device.FillBytes(1, 0, Enumerable.Repeat((byte)0xAA, 4096).ToArray());

        EdlEraseEvidence evidence = await rig.Session.EraseAsync(1, 0, 8);

        Assert.Equal(8, evidence.SectorCount);
        Assert.All(rig.Device.ReadSectors(1, 0, 8), b => Assert.Equal(0, b));
        Assert.Single(rig.Device.Commands.Where(command => command.Op == "erase-sector"));
    }

    [Fact]
    public async Task Reset_clears_the_proof_and_the_endpoint_disappears()
    {
        using TestRig rig = TestRig.Create();
        await rig.ProveSessionAsync();

        EdlResetEvidence reset = await rig.Session.ResetAsync();

        Assert.True(reset.CommandAccepted);
        Assert.False(rig.Session.HasInitialSaharaProof);
        Assert.False(rig.Device.InEdlMode);
        Assert.False(rig.Runner.LoaderLoaded);
        Assert.Null(rig.Session.GeometryOf(0));
    }

    // ------------------------------------------------------------------ read-only guarantee

    [Fact]
    public async Task Read_only_flow_never_writes_the_device()
    {
        using TestRig rig = TestRig.Create();

        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());
        await entry.WaitForManualEntryAsync(rig.Profile, TestRig.SerialHex);
        await rig.Session.ProbeAsync(1, initialLoader: true);

        string outPath = Path.Combine(rig.NewScratchDirectory("reads"), "lun1.bin");
        await rig.Session.ReadAsync(1, 0, 64, outPath);

        Assert.Equal(0, rig.Device.Commands.Count);
        Assert.Equal(0, rig.Device.WriteCommandCount);
    }
}
