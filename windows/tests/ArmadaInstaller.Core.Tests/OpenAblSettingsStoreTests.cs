using System.Buffers.Binary;
using System.Text;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>Offline conformance tests for OpenABL v1.2 Core/SettingsStore; no device is accessed.</summary>
public sealed class OpenAblSettingsStoreTests
{
    [Fact]
    public void Empty_store_matches_the_upstream_header_and_independent_crc_vector()
    {
        byte[] store = OpenAblSettingsStore.FormatEmpty();

        Assert.Equal(4096, store.Length);
        Assert.Equal("OABLVARS", Encoding.ASCII.GetString(store, 0, 8));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(store.AsSpan(8, 2)));
        Assert.Equal(4096, BinaryPrimitives.ReadUInt16LittleEndian(store.AsSpan(10, 2)));
        // zlib.crc32(bytes[16..4095]) = 0x11DDF14F for this independently constructed empty store.
        Assert.Equal(new byte[] { 0x4F, 0xF1, 0xDD, 0x11 }, store.Skip(12).Take(4).ToArray());
        Assert.Equal("1f90bfecef98fd6ee33205e1a4f65f6d96a7d38962d2aebc69e80bbd15510acd",
            TestRig.Sha256Hex(store));
        OpenAblSettingsStore.Validate(store);
    }

    [Fact]
    public void Chinese_rewrite_uses_v1_2_misc_values_and_android_boot_mode()
    {
        byte[] original = new byte[OpenAblSettingsStore.StoreSize];
        byte[] target = OpenAblSettingsStore.Rewrite(
            original, "AYN Odin 3", OpenAblSettingsStore.ChineseLanguage, 270);

        Assert.NotEqual(original, target);
        OpenAblMiscTarget settings = OpenAblSettingsStore.ReadTarget(target);
        Assert.Equal("AYN Odin 3", settings.DeviceModel);
        Assert.Equal("AYN Odin 3", settings.DeviceModelRotationFor);
        Assert.Equal(270, settings.DeviceModelRotation);
        Assert.Equal("ZhHans", settings.MenuLanguage);
        Assert.Equal(1, settings.BootMode);
        Assert.Equal(new[] { (byte)1 }, OpenAblSettingsStore.ReadEntry(target, "BootMode"));
        Assert.Equal("ZhHans", Encoding.ASCII.GetString(
            OpenAblSettingsStore.ReadEntry(target, "MenuLanguage")));
        Assert.Equal(270, BinaryPrimitives.ReadUInt16LittleEndian(
            OpenAblSettingsStore.ReadEntry(target, "DeviceModelRotation")));
    }

    [Fact]
    public void English_is_the_v1_2_default_and_deletes_a_stored_chinese_symbol()
    {
        byte[] chinese = OpenAblSettingsStore.Rewrite(
            new byte[OpenAblSettingsStore.StoreSize], "Retroid Pocket 5",
            OpenAblSettingsStore.ChineseLanguage, 0xFFFF);
        byte[] english = OpenAblSettingsStore.Rewrite(
            chinese, "Retroid Pocket 5", OpenAblSettingsStore.EnglishLanguage, 0xFFFF);

        OpenAblMiscTarget settings = OpenAblSettingsStore.ReadTarget(english);
        Assert.Equal("En", settings.MenuLanguage);
        Assert.Equal(1, settings.BootMode);
        Assert.Throws<InvalidDataException>(() =>
            OpenAblSettingsStore.ReadEntry(english, "MenuLanguage"));
    }

    [Fact]
    public void Valid_non_target_records_survive_and_a_semantic_noop_is_byte_identical()
    {
        byte[] original = OpenAblSettingsStore.FormatEmpty();
        original = OpenAblSettingsStore.SetEntry(original, "CustomFlag", new byte[] { 0, 1, 0xFF });
        original = OpenAblSettingsStore.SetEntry(original, "AblMode", new byte[] { 1 });

        byte[] target = OpenAblSettingsStore.Rewrite(
            original, "AYANEO Pocket DS", OpenAblSettingsStore.ChineseLanguage, 180);
        Assert.Equal(new byte[] { 0, 1, 0xFF },
            OpenAblSettingsStore.ReadEntry(target, "CustomFlag"));
        Assert.Equal(new byte[] { 1 }, OpenAblSettingsStore.ReadEntry(target, "AblMode"));

        byte[] repeated = OpenAblSettingsStore.Rewrite(
            target, "AYANEO Pocket DS", OpenAblSettingsStore.ChineseLanguage, 180);
        Assert.Equal(target, repeated);
    }

    [Fact]
    public void Damaged_magic_store_is_replaced_and_resealed_instead_of_failing_validation()
    {
        byte[] damaged = OpenAblSettingsStore.Rewrite(
            new byte[OpenAblSettingsStore.StoreSize], "AYN Thor",
            OpenAblSettingsStore.EnglishLanguage, 0);
        damaged[100] ^= 0x80;

        byte[] replaced = OpenAblSettingsStore.Rewrite(
            damaged, "AYN Thor", OpenAblSettingsStore.ChineseLanguage, 90);

        OpenAblSettingsStore.Validate(replaced);
        Assert.Equal("ZhHans", OpenAblSettingsStore.ReadTarget(replaced).MenuLanguage);
        Assert.Equal(90, OpenAblSettingsStore.ReadTarget(replaced).DeviceModelRotation);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(255)]
    public void Invalid_installer_language_is_refused(byte language)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAblSettingsStore.Rewrite(
            new byte[OpenAblSettingsStore.StoreSize], "Odin3", language, 0));
    }
}
