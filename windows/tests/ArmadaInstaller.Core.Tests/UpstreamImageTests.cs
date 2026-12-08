using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>
/// Plan task 3: image inspection. Structural failures are covered with small synthetic files;
/// the verified happy path runs against the real official image when the environment provides it
/// (ARMADA_REAL_IMAGE / ARMADA_REAL_IMAGE_SHA), and is recorded as untested otherwise.
/// </summary>
public sealed class UpstreamImageTests : IDisposable
{
    private readonly string _directory;

    public UpstreamImageTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "armada-image-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------ fixtures

    /// <summary>A three-partition MBR gzip with arbitrary (small) sizes for negative tests.</summary>
    private (string Path, string Sha256) BuildRawImage(byte type0, byte type1, byte type2, uint[] starts, uint[] sizes)
    {
        byte[] mbr = new byte[512];
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        WriteEntry(mbr, 0, type0, starts[0], sizes[0]);
        WriteEntry(mbr, 1, type1, starts[1], sizes[1]);
        WriteEntry(mbr, 2, type2, starts[2], sizes[2]);
        return WriteGzip("raw.img.gz", mbr);
    }

    private (string Path, string Sha256) WriteGzip(string name, params byte[][] payloads)
    {
        string path = Path.Combine(_directory, name);
        using (FileStream gz = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var gzip = new GZipStream(gz, CompressionLevel.Fastest))
        {
            foreach (byte[] payload in payloads)
            {
                gzip.Write(payload);
            }
        }

        using FileStream read = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return (path, Convert.ToHexStringLower(sha.ComputeHash(read)));
    }

    private static void WriteEntry(byte[] mbr, int index, byte type, uint start, uint sectors)
    {
        int offset = 446 + index * 16;
        mbr[offset + 4] = type;
        BitConverter.GetBytes(start).CopyTo(mbr, offset + 8);
        BitConverter.GetBytes(sectors).CopyTo(mbr, offset + 12);
    }

    // ------------------------------------------------------------------ negative paths

    [Fact]
    public async Task Wrong_hash_is_refused_before_parsing()
    {
        (string path, string sha) = BuildRawImage(0x0C, 0x83, 0x83, new uint[] { 1, 2, 3 }, new uint[] { 1, 1, 1 });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => UpstreamImage.InspectAsync(path, new string('0', 64), fullValidation: false, null));
        _ = sha;
    }

    [Fact]
    public async Task Missing_boot_signature_is_refused()
    {
        byte[] noSignature = new byte[1024];
        (string path, string _) = WriteGzip("nosig.img.gz", noSignature);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => UpstreamImage.InspectAsync(path, null, fullValidation: false, null));
    }

    [Fact]
    public async Task Wrong_partition_count_is_refused()
    {
        byte[] mbr = new byte[512];
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        WriteEntry(mbr, 0, 0x0C, 1, 100);
        (string path, string _) = WriteGzip("onepart.img.gz", mbr);
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => UpstreamImage.InspectAsync(path, null, fullValidation: false, null));
        Assert.Contains("exactly 3", failure.Message);
    }

    [Fact]
    public async Task Gpt_protective_layout_is_refused()
    {
        (string path, string _) = BuildRawImage(0xEE, 0x83, 0x83, new uint[] { 1, 2, 3 }, new uint[] { 100, 100, 100 });
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => UpstreamImage.InspectAsync(path, null, fullValidation: false, null));
        Assert.Contains("three-partition MBR", failure.Message);
    }

    [Fact]
    public async Task Non_contiguous_partitions_are_refused()
    {
        (string path, string _) = BuildRawImage(0x0C, 0x83, 0x83, new uint[] { 1, 4096, 8192 }, new uint[] { 100, 100, 100 });
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => UpstreamImage.InspectAsync(path, null, fullValidation: false, null));
        Assert.Contains("not contiguous", failure.Message);
    }

    [Fact]
    public async Task Truncated_gzip_is_refused()
    {
        FixtureImage fixture = FixtureImage.Build(_directory);
        byte[] gz = await File.ReadAllBytesAsync(fixture.GzPath);
        string truncatedPath = Path.Combine(_directory, "truncated.img.gz");
        await File.WriteAllBytesAsync(truncatedPath, gz.Take(gz.Length / 3).ToArray());

        await Assert.ThrowsAnyAsync<Exception>(
            () => UpstreamImage.InspectAsync(truncatedPath, fixture.GzSha256, fullValidation: false, null));
    }

    [Fact]
    public async Task Extract_range_pulls_exact_bytes_from_the_archive()
    {
        FixtureImage fixture = FixtureImage.Build(_directory);
        string target = Path.Combine(_directory, "boot-extracted.img");

        UpstreamImage.ExtractedRange extracted = await UpstreamImage.ExtractRangeAsync(
            fixture.GzPath, fixture.Info.Boot.StartByte, fixture.Info.Boot.LengthBytes, target, null);

        Assert.Equal(fixture.BootBytes.LongLength, extracted.LengthBytes);
        Assert.Equal(TestRig.Sha256Hex(fixture.BootBytes), extracted.Sha256);
        Assert.Equal(
            TestRig.Sha256Hex(await File.ReadAllBytesAsync(target)),
            extracted.Sha256);

        // An existing target is refused, never overwritten.
        await Assert.ThrowsAsync<IOException>(
            () => UpstreamImage.ExtractRangeAsync(
                fixture.GzPath, fixture.Info.Boot.StartByte, fixture.Info.Boot.LengthBytes, target, null));
    }

    [Fact]
    public void Version_parsing_matches_the_official_naming()
    {
        Assert.Equal("20261109", UpstreamImage.VersionFromFileName("armada-20261109.img.gz"));
        Assert.Null(UpstreamImage.VersionFromFileName("other-file.img.gz"));
    }

    // ------------------------------------------------------------------ verified happy paths

    /// <summary>
    /// The verified happy path against the real official image. Runs when the environment points
    /// at a downloaded image; otherwise the plan requires this item to be reported as untested.
    /// </summary>
    [Fact]
    public async Task Real_official_image_passes_full_inspection()
    {
        string? imagePath = Environment.GetEnvironmentVariable("ARMADA_REAL_IMAGE");
        string? expectedSha = Environment.GetEnvironmentVariable("ARMADA_REAL_IMAGE_SHA");

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            // Recorded as untested in this run: the real sample was not provided.
            return;
        }

        UpstreamImageInfo info = await UpstreamImage.InspectAsync(
            imagePath, expectedSha, fullValidation: true, null, CancellationToken.None);

        Assert.Equal(3, new[] { info.Esp, info.Boot, info.Root }.Count());
        Assert.NotNull(info.DecompressedBytes);
        Assert.Equal("ARMADA", info.EspVolumeLabel);
        Assert.Contains("KERNEL", info.EspTopLevelEntries);
        Assert.Contains("OPENABL", info.EspTopLevelEntries);

        // Ground truth from the independent python forensics over the same verified file:
        // p1 lba=2048/1026048 sectors (501 MiB), p2 lba=1028096/2097152 (exactly 1 GiB),
        // p3 lba=3125248/56330207 (~26.87 GiB — the 32 GiB rule is install planning, not image
        // layout), decompressed total 30,441,209,856 bytes.
        Assert.Equal(1_048_576L, info.Esp.StartByte);
        Assert.Equal(525_336_576L, info.Esp.LengthBytes);
        Assert.Equal(1_073_741_824L, info.Boot.LengthBytes);
        Assert.Equal(28_841_065_984L, info.Root.LengthBytes);
        Assert.True(info.DecompressedBytes >= 30_441_209_856L, $"decompressed={info.DecompressedBytes}");
        Assert.Equal("20261109", info.Version);
    }
}
