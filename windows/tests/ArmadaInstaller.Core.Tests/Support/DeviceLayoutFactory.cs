using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Tests.Support;
namespace ArmadaInstaller.Core.Tests.Support;

public static class DeviceLayoutFactory
{
    public const string UserdataName = "userdata";

    /// <summary>
    /// Writes a realistic factory GPT onto one LUN: small Android partitions first, userdata last,
    /// spanning the rest of the usable range. Returns the specs for assertions.
    /// </summary>
    public static (IReadOnlyList<GptPartitionSpec> Specs, byte[] PrimaryFragment, byte[] BackupFragment) WriteFactoryLayout(
        SimulatedEdlDevice device,
        int lun,
        IEnumerable<(string Name, long SectorCount)> partitionsBeforeUserdata,
        bool withUserdata = true)
    {
        var (sectorSize, totalSectors) = device.Geometry(lun);
        long firstUsable = 34;
        long lastUsable = totalSectors - 34;

        var specs = new List<GptPartitionSpec>();
        long cursor = firstUsable;
        int number = 1;
        foreach (var (name, sectorCount) in partitionsBeforeUserdata)
        {
            specs.Add(new GptPartitionSpec(
                number++, name, InstallLayout.LinuxType, NewGuid(name), cursor, sectorCount));
            cursor += sectorCount;
        }

        if (withUserdata)
        {
            specs.Add(new GptPartitionSpec(
                number++, UserdataName, InstallLayout.LinuxType, NewGuid(UserdataName), cursor, lastUsable - cursor + 1));
        }

        (byte[] primary, byte[] backup) = GptBuilder.Build(
            sectorSize, totalSectors, DiskGuid(lun), firstUsable, lastUsable, 128, specs);

        device.WriteSectors(lun, 0, primary);
        device.WriteSectors(lun, totalSectors - backup.Length / sectorSize, backup);

        // Mark every partition's head with a deterministic pattern so restore/tamper tests can
        // compare content without materialising whole partitions.
        foreach (GptPartitionSpec spec in specs)
        {
            byte[] marker = Marker(spec.Number);
            device.FillBytes(lun, spec.StartSector * sectorSize, marker);
        }

        return (specs, primary, backup);
    }

    /// <summary>The standard Android factory layout used by the rescue and install suites.</summary>
    public static IReadOnlyList<GptPartitionSpec> WriteHandheldFactoryLayout(SimulatedEdlDevice device, int lun)
    {
        var (sectorSize, totalSectors) = device.Geometry(lun);
        var (_, primary, backup) = WriteFactoryLayout(
            device,
            lun,
            new[]
            {
                ("xbl_a", 1024L),
                ("misc", 768L),
                ("modem_a", 2048L),
                ("boot_a", 2048L),
                ("abl_a", 512L),
            },
            withUserdata: lun == 1);

        GptTable table = OriginalGptImporter.Parse(
            primary, backup, sectorSize, totalSectors * sectorSize);
        return table.Partitions
            .Select(partition => new GptPartitionSpec(
                partition.Number,
                partition.Name,
                partition.TypeGuid,
                Guid.Parse(partition.PartUuid),
                partition.StartSector,
                partition.SectorCount,
                partition.Attributes))
            .ToList();
    }

    public static byte[] Marker(int number)
    {
        byte[] marker = new byte[4096];
        for (int index = 0; index < marker.Length; index++)
        {
            marker[index] = (byte)((number * 0x10 + index) & 0xFF);
        }

        return marker;
    }

    private static Guid NewGuid(string name)
    {
        // Deterministic per-name GUIDs keep the tests reproducible.
        byte[] seed = Encoding.UTF8.GetBytes("armada-test:" + name);
        byte[] hash = SHA256.HashData(seed);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static Guid DiskGuid(int lun) => NewGuid("disk-lun" + lun);
}

public static class InstallLayout
{
    public const string LinuxType = "0fc63daf-8483-4772-8e79-3d69d8477de4";
    public const string EspType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";
}

/// <summary>
/// Builds a synthetic "official image" gzip file with the verified three-partition MBR layout:
/// a FAT16 ESP (with the four required loader entries), an ext4-flavoured /boot partition and a
/// Btrfs-flavoured root partition.
/// </summary>
public sealed class FixtureImage
{
    public required string GzPath { get; init; }
    public required string GzSha256 { get; init; }
    public required long GzLength { get; init; }
    public required UpstreamImageInfo Info { get; init; }
    public required byte[] EspBytes { get; init; }
    public required byte[] BootBytes { get; init; }
    public required byte[] RootBytes { get; init; }

    public static FixtureImage Build(
        string directory,
        string version = "20261109",
        bool includeOdin3OpenAbl = false)
    {
        Directory.CreateDirectory(directory);

        byte[] esp = BuildEsp(includeOdin3OpenAbl ? 4 * 1024 * 1024 : 2 * 1024 * 1024, includeOdin3OpenAbl);
        byte[] boot = BuildBoot(1024 * 1024);
        byte[] root = BuildRoot(4 * 1024 * 1024);

        long espStart = 512;                       // MBR partitions start at LBA 1
        long bootStart = espStart + esp.Length;
        long rootStart = bootStart + boot.Length;

        byte[] mbr = new byte[512];
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        WriteMbrEntry(mbr, 0, 0x0C, 1, (uint)(esp.Length / 512));
        WriteMbrEntry(mbr, 1, 0x83, (uint)(bootStart / 512), (uint)(boot.Length / 512));
        WriteMbrEntry(mbr, 2, 0x83, (uint)(rootStart / 512), (uint)(root.Length / 512));

        string gzPath = Path.Combine(directory, $"armada-{version}.img.gz");
        long gzLength;
        string gzSha;
        using (FileStream gz = new(gzPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var gzip = new GZipStream(gz, CompressionLevel.Fastest))
        {
            gzip.Write(mbr);
            gzip.Write(esp);
            gzip.Write(boot);
            gzip.Write(root);
        }

        using (FileStream gzRead = new(gzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            gzLength = gzRead.Length;
            using SHA256 sha = SHA256.Create();
            gzSha = Convert.ToHexStringLower(sha.ComputeHash(gzRead));
        }

        uint espVolumeId = Fat16Volume.Parse(esp).VolumeId;
        var info = new UpstreamImageInfo(
            Path.GetFullPath(gzPath),
            gzLength,
            gzSha,
            null,
            Esp: new UpstreamPartitionRange(1, espStart, esp.Length, "esp-fat16", null, "ARMADA"),
            Boot: new UpstreamPartitionRange(2, bootStart, boot.Length, "boot-ext4",
                Convert.ToHexString(boot.AsSpan(1024 + 0x68, 16).ToArray()), "boot"),
            Root: new UpstreamPartitionRange(3, rootStart, root.Length, "root-btrfs",
                Convert.ToHexString(root.AsSpan(65536 + 32, 16).ToArray()), null),
            EspVolumeId: espVolumeId,
            EspVolumeLabel: "ARMADA",
            EspTopLevelEntries: new[] { "KERNEL", "DTBS", "LOADER", "OPENABL" },
            RootFsTotalBytes: root.Length,
            Version: version);

        return new FixtureImage
        {
            GzPath = gzPath,
            GzSha256 = gzSha,
            GzLength = gzLength,
            Info = info,
            EspBytes = esp,
            BootBytes = boot,
            RootBytes = root,
        };
    }

    public static byte[] BuildEsp(long totalBytes, bool includeOdin3OpenAbl = false)
    {
        byte[] image = Fat16Format.Format(totalBytes, 512, 16384, "ARMADA", 0x00C0FFEE);
        Fat16Format.WriteFile(image, "KERNEL", DeviceLayoutFactory.Marker(0x21));
        Fat16Format.WriteFile(image, "DTBS/qcom/test.dtb", DeviceLayoutFactory.Marker(0x22));
        Fat16Format.WriteFile(image, "LOADER/grubaa64.efi", DeviceLayoutFactory.Marker(0x23));
        Fat16Format.WriteFile(image, "LOADER/loader.conf", "default armada-*\n"u8.ToArray());
        Fat16Format.WriteFile(image, "LOADER/entries/armada-ostree-1.conf", Encoding.UTF8.GetBytes(
            $"title Armada\noptions root=UUID={Guid.ParseExact(RootUuidHex, "N"):D} rw ostree=/ostree/boot.1/default/test/0\n" +
            "linux /ostree/kernel\ninitrd /ostree/initrd\n"));
        Fat16Format.WriteFile(image, "OPENABL/flashinfo.txt", DeviceLayoutFactory.Marker(0x24));
        if (includeOdin3OpenAbl)
        {
            byte[] dtb = File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory, "Fixtures", "odin3.dtb"));
            byte[] abl = File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory, "Fixtures", "abl_signed-SM8750.elf"));
            byte[] sidecar = File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory, "Fixtures", "abl_signed-SM8750.elf.sha256"));
            Fat16Format.WriteFile(image, "DTBS/qcom/cq8725s-ayn-odin3.dtb", dtb);
            byte[] portal = SyntheticFdt.Root("AYN Odin 3 Portal").BeginNode("panel@0")
                .Property("rotation", 270U).EndNode().EndNode().Build();
            Fat16Format.WriteFile(image, "DTBS/qcom/cq8725s-ayn-odin3portal.dtb", portal);
            Fat16Format.WriteFile(image, "OPENABL/SM8750/abl_signed-SM8750.elf", abl);
            Fat16Format.WriteFile(
                image,
                "OPENABL/SM8750/abl_signed-SM8750.elf.sha256",
                sidecar);
        }

        return image;
    }

    public static byte[] BuildBoot(long totalBytes)
    {
        byte[] boot = new byte[totalBytes];
        // ext4 primary superblock at byte 1024: magic 0xEF53 at +0x38, UUID at +0x68, label at +0x78.
        int sb = 1024;
        boot[sb + 0x38] = 0x53;
        boot[sb + 0x39] = 0xEF;
        byte[] uuid = new byte[16];
        new Random(0xB007).NextBytes(uuid);
        uuid.CopyTo(boot, sb + 0x68);
        Encoding.ASCII.GetBytes("boot").CopyTo(boot, sb + 0x78);
        // Randomised content in the first 64 KiB so tamper detection has real bytes to compare.
        new Random(0x51).NextBytes(boot.AsSpan(2048, 64 * 1024));
        return boot;
    }

    internal const string RootUuidHex = "1032547698BADCFE8123456789ABCDEF";

    public static byte[] BuildRoot(long totalBytes)
    {
        byte[] root = new byte[totalBytes];
        // Btrfs primary superblock at byte 65536: fsid at +32, magic at +64, total_bytes at +112.
        int sb = 65536;
        Encoding.ASCII.GetBytes("_BHRfS_M").CopyTo(root, sb + 64);
        Convert.FromHexString(RootUuidHex).CopyTo(root, sb + 32);
        BitConverter.GetBytes(totalBytes).CopyTo(root, sb + 112);
        BitConverter.GetBytes(1L).CopyTo(root, sb + 136); // num_devices
        new Random(0x88).NextBytes(root.AsSpan(sb + 4096, 64 * 1024));
        return root;
    }

    private static void WriteMbrEntry(byte[] mbr, int index, byte type, uint startSector, uint sectors)
    {
        int offset = 446 + index * 16;
        mbr[offset + 4] = type;
        BitConverter.GetBytes(startSector).CopyTo(mbr, offset + 8);
        BitConverter.GetBytes(sectors).CopyTo(mbr, offset + 12);
    }
}
