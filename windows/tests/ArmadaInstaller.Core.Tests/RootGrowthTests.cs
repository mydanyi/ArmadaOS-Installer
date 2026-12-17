using System.Text;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class RootGrowthTests
{
    private const string Path = "loader/entries/armada-ostree-1.conf";
    private const string Request = "systemd.wants=systemd-growfs@var.service";
    private const string Root = "root=UUID=10325476-98ba-dcfe-8123-456789abcdef";
    private const string Entry = "title Armada\r\noptions " + Root + " rw\r\nlinux /vmlinuz\r\n" +
        "initrd /initramfs\r\noptions\tostree=/ostree/boot.1/default/a/0 quiet\r\n# leave this line alone";
    private static readonly Guid Uuid = Guid.ParseExact(FixtureImage.RootUuidHex, "N");

    [Fact]
    public void Growth_uses_writable_var_not_composefs_and_preserves_options_and_line_endings()
    {
        byte[] source = Encoding.UTF8.GetBytes(Entry);
        byte[] updated = RootGrowth.ConfigureEntry(source, Uuid, Path);
        Assert.Equal(Entry.Replace("quiet\r", "quiet " + Request + "\r"), Encoding.UTF8.GetString(updated));
        Assert.Equal(Entry, Encoding.UTF8.GetString(source));
        Assert.Same(updated, RootGrowth.ConfigureEntry(updated, Uuid, Path));
    }

    [Theory]
    [InlineData("root=UUID=ffffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("root=/dev/sda20")]
    [InlineData("")]
    [InlineData(Root + " root=/dev/sda20")]
    [InlineData(Root + " --")]
    [InlineData(Root + " systemd.mask=systemd-growfs@var.service")]
    [InlineData(Root + " " + Request + " " + Request)]
    public void Wrong_or_ambiguous_target_must_not_be_published_as_configured(string replacement)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Entry.Replace(Root, replacement));
        Assert.Throws<InvalidDataException>(() => RootGrowth.ConfigureEntry(bytes, Uuid, Path));
    }

    [Fact]
    public void Only_armada_entries_are_updated_including_rollback_and_missing_entries_stop_planning()
    {
        const string rollback = "loader/entries/armada-ostree-0.conf";
        const string other = "loader/entries/vendor.conf";
        byte[] source = Fat16Format.Format(2 * 1024 * 1024, 512, 16384, "ARMADA", 0x12345678);
        Fat16Format.WriteFile(source, other, "title Vendor\n"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => RootGrowth.RebuildEsp(
            Fat16Volume.Parse(source), FixtureImage.RootUuidHex, source.Length, 512, out _));
        Fat16Format.WriteFile(source, Path, Encoding.UTF8.GetBytes(Entry));
        Fat16Format.WriteFile(source, rollback, Encoding.UTF8.GetBytes(Entry.Replace("quiet", Request)));
        byte[] rebuilt = RootGrowth.RebuildEsp(Fat16Volume.Parse(source), FixtureImage.RootUuidHex,
            source.Length, 512, out var entries);
        var target = Fat16Volume.Parse(rebuilt);
        Assert.Equal(2, entries.Count);
        foreach (string path in new[] { Path, rollback })
        {
            string text = Encoding.UTF8.GetString(target.ReadFile(path));
            Assert.Single(text.Split((char[]?)null), arg => arg == Request);
        }
        Assert.Equal("title Vendor\n"u8.ToArray(), target.ReadFile(other));
        Assert.Equal(Encoding.UTF8.GetBytes(Entry), Fat16Volume.Parse(source).ReadFile(Path));
    }
}
