using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.Core.Tests.Support;

/// <summary>
/// Wires one complete simulated rig: device, runner, endpoint discovery, staged toolchain and a
/// bound session. Every test starts from a small but realistic six-LUN UFS layout.
/// </summary>
public sealed class TestRig : IDisposable
{
    public const string SerialHex = "A1B2C3D4";
    public const string HardwareIdHex = "0011223344556677";

    public string TempRoot { get; }

    public SimulatedEdlDevice Device { get; }

    public SimulatedEdlRunner Runner { get; }

    public FakeEdlEndpointDiscovery Discovery { get; }

    public DeviceProfile Profile { get; }

    public EdlToolchain Toolchain { get; }

    public EdlSession Session { get; set; }

    private TestRig(
        string tempRoot,
        SimulatedEdlDevice device,
        SimulatedEdlRunner runner,
        FakeEdlEndpointDiscovery discovery,
        DeviceProfile profile,
        EdlToolchain toolchain,
        EdlSession session)
    {
        TempRoot = tempRoot;
        Device = device;
        Runner = runner;
        Discovery = discovery;
        Profile = profile;
        Toolchain = toolchain;
        Session = session;
    }

    /// <summary>Creates the default rig: LUN0 with 4096-byte sectors, LUN1..5 with 512-byte sectors.</summary>
    public static TestRig Create(
        Action<SimulatedEdlDevice>? configureLuns = null,
        string model = "ARMADA-TEST-GEN5",
        string soc = "SM8888-TEST")
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "armada-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        var device = new SimulatedEdlDevice(SerialHex, HardwareIdHex);
        device.AddLun(0, 4096, 8192);    // 32 MiB, 4096-byte logical sectors
        device.AddLun(1, 512, 98_000_000);   // ~46.7 GiB sparse userdata LUN, 512-byte sectors
        for (int lun = 2; lun < SimulatedEdlDevice.LunCount; lun++)
        {
            device.AddLun(lun, 512, 16384);   // 8 MiB each, 512-byte logical sectors
        }

        configureLuns?.Invoke(device);

        DeviceProfile profile = CreateProfile(model, soc);
        DeviceProfileCatalog.ReplaceAll(new[] { profile });

        var runner = new SimulatedEdlRunner(device);
        var discovery = new FakeEdlEndpointDiscovery
        {
            Present = { FakeEdlEndpointDiscovery.Endpoint(SerialHex) },
        };

        EdlToolchain toolchain = StageToolchain(tempRoot, profile);
        var session = new EdlSession(
            toolchain,
            new EdlSessionBinding(SerialHex),
            runner,
            discovery);

        return new TestRig(tempRoot, device, runner, discovery, profile, toolchain, session);
    }

    /// <summary>The deterministic firehose payload bytes; the profile pin references their hash.</summary>
    public static byte[] FirehoseBytes()
    {
        byte[] firehose = new byte[1024];
        for (int i = 0; i < firehose.Length; i++)
        {
            firehose[i] = (byte)(0x33 + (i % 7));
        }

        return firehose;
    }

    public static DeviceProfile CreateProfile(
        string model = "ARMADA-TEST-GEN5",
        string soc = "SM8888-TEST",
        string? hardwareId = HardwareIdHex,
        bool includeLoader = true) => new(
        "test-gen5",
        model,
        soc,
        hardwareId,
        Array.Empty<string>(),
        EdlLoaderKind.Single,
        includeLoader ? "loaders/firehose.bin" : string.Empty,
        includeLoader
            ? new[]
            {
                new DeviceLoaderMaterial(
                    "firehose",
                    36,
                    "loaders/firehose.bin",
                    1024,
                    Sha256Hex(FirehoseBytes())),
            }
            : Array.Empty<DeviceLoaderMaterial>(),
        new DeviceStorageConfig
        {
            LunCount = SimulatedEdlDevice.LunCount,
            UserdataLun = 1,
        },
        new DeviceBackupConfig(),
        new DeviceAndroidInitConfig
        {
            Strategy = "bcb-wipe-data",
            MiscLun = 1,
            MiscPartitionName = "misc",
            MiscByteOffset = 32768,
        },
        "synthetic test profile; never a real device");

    /// <summary>Builds a toolchain archive whose manifest and payload match the profile's pins.</summary>
    public static byte[] BuildToolchainArchive(DeviceProfile profile)
    {
        byte[] client = new byte[2048];
        byte[] usb = new byte[512];
        byte[] firehose = new byte[1024];
        FillDeterministic(client, 0x11);
        FillDeterministic(usb, 0x22);
        FillDeterministic(firehose, 0x33);

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, "manifest.json", JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                platform = "windows-x64",
                profileId = profile.ProfileId,
                model = profile.Model,
                hardwareId = profile.FullHardwareId,
                entries = new object[]
                {
                    new { role = "client", path = "tools/edl-ng.exe", bytes = client.Length, sha256 = Sha256Hex(client) },
                    new { role = "usbLibrary", path = "tools/libusb-1.0.dll", bytes = usb.Length, sha256 = Sha256Hex(usb) },
                    new
                    {
                        role = profile.Materials[0].Role,
                        path = profile.Materials[0].RelativePath,
                        bytes = profile.Materials[0].Bytes,
                        sha256 = profile.Materials[0].Sha256,
                    },
                },
            }));

            AddEntry(zip, "tools/edl-ng.exe", client);
            AddEntry(zip, "tools/libusb-1.0.dll", usb);
            AddEntry(zip, profile.Materials[0].RelativePath, firehose);
        }

        return stream.ToArray();
    }

    public static EdlToolchain StageToolchain(string tempRoot, DeviceProfile profile)
    {
        byte[] archive = BuildToolchainArchive(profile);
        using Stream stream = new MemoryStream(archive);
        return EdlToolchain.LoadAsync(
            stream,
            profile,
            Path.Combine(tempRoot, "work")).GetAwaiter().GetResult();
    }

    /// <summary>Runs the read-only manual entry plus the initial loader probe, the common warm-up.</summary>
    public async Task<EdlProbeEvidence> ProveSessionAsync(int lun = 1)
    {
        var entry = new EdlEntry("adb", Runner, Discovery, new SteppingTimeProvider());
        EdlEntryResult result = await entry.WaitForManualEntryAsync(Profile, SerialHex);
        AssertBlob(result.BusSerialHex, SerialHex);
        return await Session.ProbeAsync(lun, initialLoader: true);
    }

    public string NewScratchDirectory(string name)
    {
        string path = Path.Combine(TempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Writes a deterministic payload file and returns its verified handle.</summary>
    public VerifiedEdlFile WritePayloadFile(string directory, string name, long byteCount, byte fill)
    {
        string path = Path.Combine(directory, name);
        byte[] payload = new byte[byteCount];
        Array.Fill(payload, fill);
        File.WriteAllBytes(path, payload);
        return new VerifiedEdlFile(path, byteCount, Sha256Hex(payload));
    }

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static void FillDeterministic(byte[] data, byte seed)
    {
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(seed + (i % 7));
        }
    }

    private static void AddEntry(ZipArchive zip, string name, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }

    private static void AssertBlob(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Expected serial " + expected + ", got " + actual + ".");
        }
    }

    public void Dispose()
    {
        DeviceProfileCatalog.ReplaceAll(Array.Empty<DeviceProfile>());
        Toolchain.Dispose();
        try
        {
            Directory.Delete(TempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// A TimeProvider whose GetUtcNow advances by a large step on every call, so discovery windows
/// elapse in a handful of polls instead of ninety real seconds.
/// </summary>
public sealed class SteppingTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;

    public TimeSpan Step { get; set; } = TimeSpan.FromSeconds(30);

    private int _calls;

    public override DateTimeOffset GetUtcNow()
    {
        int calls = Interlocked.Increment(ref _calls);
        return _start + TimeSpan.FromTicks(Step.Ticks * calls);
    }
}
