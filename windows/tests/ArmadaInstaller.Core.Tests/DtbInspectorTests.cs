using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class DtbInspectorTests
{
    private const string Model = "Synthetic 设备";

    [Theory]
    [InlineData(0u, (ushort)0)]
    [InlineData(90u, (ushort)90)]
    [InlineData(180u, (ushort)180)]
    [InlineData(270u, (ushort)270)]
    [InlineData(450u, (ushort)90)]
    public void Inspect_reads_exact_utf8_model_and_four_byte_rotation(uint value, ushort expected)
    {
        byte[] dtb = SyntheticFdt.Root(Model)
            .BeginNode("panel@0")
            .Property("rotation", value)
            .EndNode()
            .EndNode()
            .Build();

        DtbInspection result = DtbInspector.Inspect(dtb, Model);

        Assert.Equal(Model, result.Model);
        Assert.Equal(expected, result.Rotation);
    }

    [Theory]
    [InlineData(0UL, (ushort)0)]
    [InlineData(90UL, (ushort)90)]
    [InlineData(180UL, (ushort)180)]
    [InlineData(270UL, (ushort)270)]
    [InlineData(720UL, (ushort)0)]
    public void Inspect_reads_eight_byte_big_endian_rotation(ulong value, ushort expected)
    {
        byte[] dtb = SyntheticFdt.Root(Model)
            .BeginNode("panel-main")
            .Property("rotation", value)
            .EndNode()
            .EndNode()
            .Build();

        Assert.Equal(expected, DtbInspector.Inspect(dtb, Model).Rotation);
    }

    [Fact]
    public void Inspect_returns_ffff_without_panel_rotation()
    {
        byte[] dtb = SyntheticFdt.Root(Model)
            .BeginNode("panel@0")
            .StringProperty("status", "okay")
            .EndNode()
            .EndNode()
            .Build();

        Assert.Equal(DtbInspector.NoPanelRotation, DtbInspector.Inspect(dtb, Model).Rotation);
    }

    [Fact]
    public void Inspect_ignores_nonpanel_nodes_and_properties_of_panel_descendants()
    {
        byte[] dtb = SyntheticFdt.Root(Model)
            .BeginNode("display-panel")
            .Property("rotation", 90u)
            .EndNode()
            .BeginNode("panel-parent")
            .BeginNode("child")
            .Property("rotation", 180u)
            .EndNode()
            .EndNode()
            .BeginNode("panel@1")
            .Property("rotation", 270u)
            .EndNode()
            .EndNode()
            .Build();

        Assert.Equal((ushort)270, DtbInspector.Inspect(dtb, Model).Rotation);
    }

    [Fact]
    public void Inspect_preserves_openabl_first_supported_width_rotation_rule()
    {
        byte[] unsupportedThenValid = SyntheticFdt.Root(Model)
            .BeginNode("panel@0")
            .Property("rotation", new byte[3])
            .EndNode()
            .BeginNode("panel@1")
            .Property("rotation", 180UL)
            .EndNode()
            .EndNode()
            .Build();
        Assert.Equal((ushort)180, DtbInspector.Inspect(unsupportedThenValid, Model).Rotation);

        byte[] invalidAngleThenValid = SyntheticFdt.Root(Model)
            .BeginNode("panel@0")
            .Property("rotation", 45u)
            .EndNode()
            .BeginNode("panel@1")
            .Property("rotation", 90u)
            .EndNode()
            .EndNode()
            .Build();
        Assert.Equal(
            DtbInspector.NoPanelRotation,
            DtbInspector.Inspect(invalidAngleThenValid, Model).Rotation);
    }

    [Fact]
    public void Inspect_rejects_wrong_model_with_ordinal_exact_match()
    {
        byte[] dtb = SyntheticFdt.Root(Model.ToLowerInvariant()).EndNode().Build();

        InvalidDataException failure = Assert.Throws<InvalidDataException>(
            () => DtbInspector.Inspect(dtb, Model));
        Assert.Contains("does not exactly match", failure.Message);
    }

    [Fact]
    public void Inspect_does_not_accept_nested_model_as_root_model()
    {
        byte[] dtb = SyntheticFdt.RootWithoutModel()
            .BeginNode("panel@0")
            .StringProperty("model", Model)
            .EndNode()
            .EndNode()
            .Build();

        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(dtb, Model));
    }

    [Fact]
    public void Inspect_rejects_invalid_utf8_and_malformed_model_strings()
    {
        var malformed = new List<byte[]>
        {
            SyntheticFdt.RootWithoutModel()
                .Property("model", new byte[] { 0xC3, 0x28, 0 })
                .EndNode()
                .Build(),
            SyntheticFdt.RootWithoutModel()
                .Property("model", Encoding.UTF8.GetBytes(Model + "\0Other\0"))
                .EndNode()
                .Build(),
            SyntheticFdt.RootWithoutModel()
                .Property("model", Encoding.UTF8.GetBytes(Model))
                .EndNode()
                .Build(),
        };

        foreach (byte[] dtb in malformed)
        {
            Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(dtb, Model));
        }
    }

    [Fact]
    public void Inspect_rejects_bad_magic_tokens_offsets_lengths_and_block_boundaries()
    {
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(new byte[39], Model));

        byte[] badMagic = ValidDtb();
        badMagic[0] = 0;
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(badMagic, Model));

        byte[] excessiveTotal = ValidDtb();
        WriteBe32(excessiveTotal, 4, (uint)excessiveTotal.Length + 1);
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(excessiveTotal, Model));

        byte[] unknownToken = SyntheticFdt.Root(Model)
            .RawToken(0xDEADBEEF)
            .EndNode()
            .Build();
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(unknownToken, Model));

        // The root BEGIN_NODE occupies offsets 56..63, so its model property starts at 64.
        byte[] excessivePropertyLength = ValidDtb();
        WriteBe32(excessivePropertyLength, 68, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(excessivePropertyLength, Model));

        byte[] excessiveNameOffset = ValidDtb();
        WriteBe32(excessiveNameOffset, 72, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(excessiveNameOffset, Model));

        byte[] unterminatedPropertyName = ValidDtb();
        WriteBe32(unterminatedPropertyName, 32, 1);
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(unterminatedPropertyName, Model));

        byte[] excessiveStructureSize = ValidDtb();
        WriteBe32(excessiveStructureSize, 36, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => DtbInspector.Inspect(excessiveStructureSize, Model));
    }

    private static byte[] ValidDtb() => SyntheticFdt.Root(Model).EndNode().Build();

    private static void WriteBe32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
}
