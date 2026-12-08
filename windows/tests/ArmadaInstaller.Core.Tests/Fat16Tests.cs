using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArmadaInstaller.Core.Images;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>
/// FAT16 ESP read/rebuild coverage: BPB round-trips at 512/4096-byte sectors, cluster-chain reads
/// (exact-cluster, multi-cluster and partial-tail sizes), LFN plus subdirectory trees, short-name
/// conflict resolution, the 501 MiB → 512 MiB rebuild with preserved volume id, and the documented
/// failure boundaries (capacity, malformed BPB, duplicate paths, invalid geometry).
/// </summary>
public sealed class Fat16Tests
{
    private const long MiB = 1024 * 1024;

    // ------------------------------------------------------------------ format / parse identity

    [Fact]
    public void Format_then_parse_roundtrips_bpb_identity()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x1234ABCD);

        Fat16Volume volume = Fat16Volume.Parse(image);

        Assert.Equal(0x1234ABCDu, volume.VolumeId);
        Assert.Equal("ARMADA", volume.VolumeLabel);
        Assert.Equal(512, volume.BytesPerSector);
        Assert.Equal(16384, volume.ClusterBytes);
        Assert.Equal(512 * MiB, volume.TotalBytes);
        // 卷标项占用根目录第一项，但 ListRoot 必须把它过滤掉。
        Assert.Empty(volume.ListRoot());
        Assert.Equal("ARMADAW ", Encoding.ASCII.GetString(image, 3, 8));
        Assert.Equal("FAT16   ", Encoding.ASCII.GetString(image, 54, 8));
        Assert.Equal(0x55, image[510]);
        Assert.Equal(0xAA, image[511]);
    }

    [Theory]
    [InlineData(16384)]     // exactly one cluster
    [InlineData(32768)]     // exactly two clusters
    [InlineData(16507)]     // one cluster plus a 123-byte tail
    public void WriteFile_then_read_roundtrips_kernel_sizes(int size)
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x0000BEEF);
        byte[] content = Pattern(size, 0x5A);

        Fat16Format.WriteFile(image, "/KERNEL", content);

        Fat16Volume volume = Fat16Volume.Parse(image);
        Assert.Equal(content, volume.ReadFile("/KERNEL"));
        Fat16Entry entry = Assert.Single(volume.ListRoot());
        Assert.Equal("KERNEL", entry.ShortName);
        Assert.Equal(string.Empty, entry.LongName);
        Assert.False(entry.IsDirectory);
        Assert.Equal(size, entry.Size);
    }

    // ------------------------------------------------------- trees, long names, conflicts

    [Fact]
    public void Subdirectories_long_names_and_conflicts_roundtrip()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x00C0FFEE);
        byte[] efiPayload = Pattern(40000, 1);
        byte[] chinesePayload = Pattern(5000, 2);
        byte[] deepPayload = Pattern(123, 3);
        byte[] longNamePayload = Pattern(70000, 4);
        byte[] conflictA = Pattern(300, 5);
        byte[] conflictB = Pattern(301, 6);

        Fat16Format.WriteFile(image, "/EFI/BOOT/BOOTX64.EFI", efiPayload);
        Fat16Format.WriteFile(image, "/配置说明/内核参数说明文档.txt", chinesePayload);
        Fat16Format.WriteFile(image, "/a/b/c/d/deep.txt", deepPayload);
        Fat16Format.WriteFile(image, "/long/verylongfilename.exceeding83", longNamePayload);
        Fat16Format.WriteFile(image, "/conf/abcdefgh.txt", conflictA);
        Fat16Format.WriteFile(image, "/conf/abcdefghi.txt", conflictB);

        Fat16Volume volume = Fat16Volume.Parse(image);
        Assert.Equal(efiPayload, volume.ReadFile("/EFI/BOOT/BOOTX64.EFI"));
        Assert.Equal(chinesePayload, volume.ReadFile("/配置说明/内核参数说明文档.txt"));
        Assert.Equal(deepPayload, volume.ReadFile("/a/b/c/d/deep.txt"));
        Assert.Equal(longNamePayload, volume.ReadFile("/long/verylongfilename.exceeding83"));
        Assert.Equal(conflictA, volume.ReadFile("/conf/abcdefgh.txt"));
        Assert.Equal(conflictB, volume.ReadFile("/conf/abcdefghi.txt"));
        // Backslash separators and case-insensitive matching against the 8.3 short name.
        Assert.Equal(efiPayload, volume.ReadFile("\\efi\\boot\\bootx64.efi"));

        // 同名冲突：两个长名截断后撞上同一个 8.3 短名，第二个自动获得 ~1 尾缀。
        Fat16Entry confDir = volume.ListRoot().Single(e => e.ShortName == "CONF");
        Assert.Equal(2, confDir.Children.Count);
        Assert.Contains(confDir.Children, e => e.ShortName == "ABCDEFGH.TXT" && e.LongName == "abcdefgh.txt");
        Assert.Contains(confDir.Children, e => e.ShortName == "ABCDEF~1.TXT" && e.LongName == "abcdefghi.txt");

        Fat16Entry chineseDir = volume.ListRoot().Single(e => e.LongName == "配置说明");
        Fat16Entry document = Assert.Single(chineseDir.Children);
        Assert.Equal("内核参数说明文档.txt", document.LongName);
        Assert.Equal("________.TXT", document.ShortName);

        Fat16Entry longNameFile = volume.ListRoot().Single(e => e.ShortName == "LONG").Children.Single();
        Assert.Equal("verylongfilename.exceeding83", longNameFile.LongName);
        Assert.Equal("VERYLONG.EXC", longNameFile.ShortName);
    }

    [Fact]
    public void Four_kib_sectors_roundtrip()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 4096, 16384, "ARMADA", 0x0BADF00D);
        byte[] payload = Pattern(100000, 9);
        byte[] kernel = Pattern(16384, 10);

        Fat16Format.WriteFile(image, "/dir_one/内核镜像.img", payload);
        Fat16Format.WriteFile(image, "/KERNEL.BIN", kernel);

        Fat16Volume volume = Fat16Volume.Parse(image);
        Assert.Equal(4096, volume.BytesPerSector);
        Assert.Equal(16384, volume.ClusterBytes);
        Assert.Equal(payload, volume.ReadFile("/dir_one/内核镜像.img"));
        Assert.Equal(kernel, volume.ReadFile("/KERNEL.BIN"));
    }

    // ------------------------------------------------------- 501 MiB → 512 MiB rebuild

    [Fact]
    public void CopyPreservingVolumeId_rebuilds_tree_with_same_volume_id()
    {
        byte[] sourceImage = Fat16Format.Format(501 * MiB, 512, 16384, "ARMADA", 0xAABBCCDD);
        byte[] kernel = Pattern(120000, 11);
        byte[] boot = Pattern(4096, 12);
        byte[] readme = Pattern(777, 13);
        Fat16Format.WriteFile(sourceImage, "/KERNEL", kernel);
        Fat16Format.WriteFile(sourceImage, "/EFI/BOOT/BOOTX64.EFI", boot);
        Fat16Format.WriteFile(sourceImage, "/README.TXT", readme);
        Fat16Format.CreateDirectory(sourceImage, "/EMPTYDIR");

        Fat16Volume source = Fat16Volume.Parse(sourceImage);
        byte[] rebuiltImage = Fat16Volume.CopyPreservingVolumeId(source, 512 * MiB, 512);

        Fat16Volume rebuilt = Fat16Volume.Parse(rebuiltImage);
        Assert.Equal(0xAABBCCDDu, rebuilt.VolumeId);
        Assert.Equal("ARMADA", rebuilt.VolumeLabel);
        Assert.Equal(16384, rebuilt.ClusterBytes);
        AssertEntryTreeEqual(source.ListRoot(), rebuilt.ListRoot(), source, rebuilt, string.Empty);
        Assert.Contains(rebuilt.ListRoot(), e => e.IsDirectory && e.ShortName == "EMPTYDIR" && e.Children.Count == 0);
    }

    private static void AssertEntryTreeEqual(
        IReadOnlyList<Fat16Entry> expected,
        IReadOnlyList<Fat16Entry> actual,
        Fat16Volume expectedVolume,
        Fat16Volume actualVolume,
        string prefix)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Fat16Entry e = expected[i];
            Fat16Entry a = actual[i];
            Assert.Equal(e.ShortName, a.ShortName);
            Assert.Equal(e.LongName, a.LongName);
            Assert.Equal(e.IsDirectory, a.IsDirectory);
            Assert.Equal(e.Size, a.Size);
            string name = e.LongName.Length > 0 ? e.LongName : e.ShortName;
            string path = prefix.Length == 0 ? name : prefix + "/" + name;
            if (e.IsDirectory)
            {
                AssertEntryTreeEqual(e.Children, a.Children, expectedVolume, actualVolume, path);
            }
            else
            {
                Assert.Equal(expectedVolume.ReadFile(path), actualVolume.ReadFile(path));
            }
        }
    }

    // ------------------------------------------------------------------ failure boundaries

    [Fact]
    public void WriteFile_beyond_capacity_throws_IOException()
    {
        // 2 MiB / 16 KiB clusters leaves 126 free clusters; ask for one more.
        byte[] image = Fat16Format.Format(2 * MiB, 512, 16384, "TINY", 0x00000042);
        byte[] tooBig = new byte[127 * 16384];

        IOException failure = Assert.Throws<IOException>(
            () => Fat16Format.WriteFile(image, "/HUGE.BIN", tooBig));
        Assert.Contains("空间不足", failure.Message);
    }

    [Fact]
    public void WriteFile_rejects_existing_path_case_insensitively()
    {
        byte[] image = Fat16Format.Format(2 * MiB, 512, 16384, "TINY", 0x00000043);
        Fat16Format.WriteFile(image, "/A.TXT", Pattern(10, 1));

        Assert.Throws<IOException>(() => Fat16Format.WriteFile(image, "/a.txt", Pattern(10, 2)));
    }

    [Fact]
    public void Parse_rejects_unsupported_bytes_per_sector()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x00000007);
        image[11] = 0x00;
        image[12] = 0x04;   // 1024, little-endian

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => Fat16Volume.Parse(image));
        Assert.Contains("512 或 4096", failure.Message);
    }

    [Fact]
    public void Parse_rejects_non_16k_cluster_size()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x00000008);
        image[13] = 8;   // 8 × 512 = 4096-byte clusters

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => Fat16Volume.Parse(image));
        Assert.Contains("16384", failure.Message);
    }

    [Fact]
    public void Parse_rejects_non_fat16_filesystem_type()
    {
        byte[] image = Fat16Format.Format(512 * MiB, 512, 16384, "ARMADA", 0x00000009);
        Encoding.ASCII.GetBytes("FAT12   ").CopyTo(image, 54);

        Assert.Throws<InvalidDataException>(() => Fat16Volume.Parse(image));
    }

    [Fact]
    public void Format_rejects_invalid_geometry()
    {
        Assert.Throws<ArgumentException>(() => Fat16Format.Format(512 * MiB + 100, 512, 16384, "ARMADA", 1));
        Assert.Throws<ArgumentException>(() => Fat16Format.Format(512 * MiB, 1024, 16384, "ARMADA", 1));
        Assert.Throws<ArgumentException>(() => Fat16Format.Format(512 * MiB, 512, 10000, "ARMADA", 1));
    }

    private static byte[] Pattern(int size, int seed)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return data;
    }
}
