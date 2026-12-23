using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class UefiVarStoreTests
{
    [Fact]
    public void Real_sample_reads_original_openabl_target()
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();

        UefiVarStore.Validate(image);
        OpenAblTargetSettings target = UefiVarStore.ReadTarget(image);
        IReadOnlyList<OpenAblTargetSettings> banks = UefiVarStore.ReadTargets(image);

        Assert.Equal(2, banks.Count);
        Assert.Equal(1, target.SettingsSchema);
        Assert.Equal("AYN Odin 3", target.DeviceModel);
        Assert.Equal(90, target.DeviceModelRotation);
        Assert.Equal("AYN Odin 3", target.DeviceModelRotationFor);
        Assert.Equal(1, target.MenuLanguage);
        Assert.Equal(1, target.BootMode);
        Assert.Equal(1, target.BootSource);
        Assert.Equal(target, banks[0]);
        Assert.Equal(target, banks[1]);
        Assert.Equal(
            new Guid("8c5f2b7e-3a41-4d6c-9e2f-5b7a1c0d4e93"),
            UefiVarStore.OpenAblVendorGuid);
    }

    [Theory]
    [InlineData(0x0104)]
    [InlineData(0x0105)]
    public void Supported_descriptors_preserve_bank_metadata_and_allow_idempotent_setup(ushort version)
    {
        byte[] image = UefiVarStoreFixture.RelocateType4ToAppendedPages(UefiVarStoreFixture.LoadRealSample());
        UefiVarStoreFixture.RemoveOpenAblGroups(image);
        UefiVarStoreFixture.SetGenerations(image, 48);
        UefiVarStoreFixture.SetDescriptorVersion(image, version);

        byte[] target = UefiVarStore.Rewrite(image, "AYN Odin 2", 1, 90);

        var expected = new OpenAblTargetSettings(1, "AYN Odin 2", 90, "AYN Odin 2", 1, 0, 1);
        Assert.Equal(expected, UefiVarStore.ReadTarget(target));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(image, target);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(image, target);
        Assert.Equal(target, UefiVarStore.Rewrite(target, "AYN Odin 2", 1, 90));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mismatched_descriptor_revisions_are_rejected_even_with_valid_checksums(bool wholeBank)
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        var bank = UefiVarStoreFormat.Parse(image).Banks[1];
        int[] offsets = wholeBank
            ? new[] { bank.FirstDescriptorOffset, bank.LastDescriptorOffset }
            : new[] { bank.LastDescriptorOffset };
        foreach (int offset in offsets)
        {
            UefiVarStoreFixture.WriteU16(image, offset + 4, 0x0104);
            UefiVarStoreFixture.ResealDescriptorOnly(image, offset);
        }

        Assert.Throws<InvalidDataException>(() => UefiVarStore.Rewrite(image, "AYN Odin 2", 1, 90));
    }

    [Fact]
    public void Unknown_descriptor_revision_reports_the_actual_version()
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.SetDescriptorVersion(image, 0x0106);
        var error = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(image));
        Assert.Contains("0x0106", error.Message);
    }

    [Fact]
    public void Ptbl_relocation_proves_bank_offsets_are_discovered_dynamically()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        byte[] relocated = UefiVarStoreFixture.RelocateType4ToAppendedPages(original);
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(relocated);
        Assert.Equal(original.Length + UefiVarStoreFormat.PageSize, parsed.Banks[0].VariableOffset);
        Assert.Equal("AYN Odin 3", UefiVarStore.ReadTarget(relocated).DeviceModel);

        byte[] rewritten = UefiVarStore.Rewrite(relocated, "Relocated Store", 0, 180);

        Assert.Equal(
            new OpenAblTargetSettings(1, "Relocated Store", 180, "Relocated Store", 0, 0, 1),
            UefiVarStore.ReadTarget(rewritten));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(relocated, rewritten);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(relocated, rewritten);
    }

    [Fact]
    public void Rewrite_grows_model_selects_english_and_rotation_in_both_banks()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        byte[] untouched = (byte[])original.Clone();
        const string model = "AYN Odin 3 Portal";

        byte[] rewritten = UefiVarStore.Rewrite(original, model, UefiVarStore.EnglishLanguage, 270);

        Assert.NotSame(original, rewritten);
        Assert.Equal(untouched, original);
        var expected = new OpenAblTargetSettings(1, model, 270, model, 0, 0, 1);
        Assert.Equal(expected, UefiVarStore.ReadTarget(rewritten));
        Assert.All(UefiVarStore.ReadTargets(rewritten), target => Assert.Equal(expected, target));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, rewritten);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(original, rewritten);

        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(rewritten);
        foreach (UefiVarStoreBank bank in parsed.Banks)
        {
            UefiVarStoreGroup group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid)!;
            Assert.Equal(Encoding.UTF8.GetBytes(model), group.FindVariable("DeviceModel")!.Data);
            Assert.Equal(new byte[] { 0x0E, 0x01 }, group.FindVariable("DeviceModelRotation")!.Data);
            Assert.Equal(Encoding.UTF8.GetBytes(model), group.FindVariable("DeviceModelRotationFor")!.Data);
            Assert.Equal(new byte[] { 0 }, group.FindVariable("MenuLanguage")!.Data);
            Assert.Equal(new byte[] { 0 }, group.FindVariable("BootMode")!.Data);
            Assert.Equal(new byte[] { 1 }, group.FindVariable("BootSource")!.Data);
        }
    }

    [Fact]
    public void Rewrite_shrinks_model_selects_chinese_and_none_rotation()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();

        byte[] rewritten = UefiVarStore.Rewrite(original, "O3", UefiVarStore.ChineseLanguage,
            UefiVarStore.NoModelRotation);

        Assert.Equal(
            new OpenAblTargetSettings(1, "O3", 0xFFFF, "O3", 1, 0, 1),
            UefiVarStore.ReadTarget(rewritten));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, rewritten);
        UefiVarStoreFixture.AssertTargetAndTailPaddingZero(rewritten);
    }

    [Fact]
    public void Rewrite_semantic_noop_is_byte_for_byte_identical()
    {
        byte[] original = UefiVarStore.Rewrite(UefiVarStoreFixture.LoadRealSample(), "AYN Odin 3", 1, 90);

        byte[] rewritten = UefiVarStore.Rewrite(original, "AYN Odin 3", 1, 90);

        Assert.NotSame(original, rewritten);
        Assert.Equal(original, rewritten);
    }

    [Fact]
    public void Rewrite_accepts_96_utf8_bytes_and_rejects_97()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        string model96 = new('界', 32);
        string model97 = model96 + "a";
        Assert.Equal(96, Encoding.UTF8.GetByteCount(model96));
        Assert.Equal(97, Encoding.UTF8.GetByteCount(model97));

        byte[] rewritten = UefiVarStore.Rewrite(original, model96, 1, 180);

        Assert.Equal(model96, UefiVarStore.ReadTarget(rewritten).DeviceModel);
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(rewritten);
        foreach (UefiVarStoreBank bank in parsed.Banks)
        {
            Assert.Equal(96, bank.FindGroup(UefiVarStoreFormat.OpenAblGuid)!
                .FindVariable("DeviceModel")!.Data.Length);
        }

        ArgumentException failure = Assert.Throws<ArgumentException>(
            () => UefiVarStore.Rewrite(original, model97, 1, 180));
        Assert.Contains("1..96", failure.Message);
        Assert.Throws<ArgumentException>(
            () => UefiVarStore.Rewrite(original, new string('a', 97), 1, 180));
    }

    [Fact]
    public void Rewrite_rejects_empty_nul_malformed_text_and_unknown_language()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();

        Assert.Throws<ArgumentException>(() => UefiVarStore.Rewrite(original, string.Empty, 0, 0));
        Assert.Throws<ArgumentException>(() => UefiVarStore.Rewrite(original, "bad\0model", 0, 0));
        Assert.Throws<ArgumentException>(() => UefiVarStore.Rewrite(original, "\uD800", 0, 0));
        Assert.Throws<ArgumentNullException>(() => UefiVarStore.Rewrite(original, null!, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UefiVarStore.Rewrite(original, "Odin", 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UefiVarStore.Rewrite(original, "Odin", 1, 45));
        Assert.Throws<ArgumentNullException>(() => UefiVarStore.Rewrite(null!, "Odin", 0, 0));
    }

    [Fact]
    public void Rewrite_adds_absent_group_and_records_with_zero_opaque_fields()
    {
        byte[] withoutGroup = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.RemoveOpenAblGroups(withoutGroup);
        byte[] beforeRewrite = (byte[])withoutGroup.Clone();
        UefiVarStore.Validate(withoutGroup);
        Assert.Throws<InvalidDataException>(() => UefiVarStore.ReadTarget(withoutGroup));

        byte[] rewritten = UefiVarStore.Rewrite(withoutGroup, "New Device", 0, 180);

        Assert.Equal(beforeRewrite, withoutGroup);
        Assert.Equal(
            new OpenAblTargetSettings(1, "New Device", 180, "New Device", 0, 0, 1),
            UefiVarStore.ReadTarget(rewritten));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(withoutGroup, rewritten);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(withoutGroup, rewritten);
        UefiVarStoreFixture.AssertTargetAndTailPaddingZero(rewritten);

        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(rewritten);
        foreach (UefiVarStoreBank bank in parsed.Banks)
        {
            UefiVarStoreGroup group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid)!;
            Assert.Equal(7, group.Variables.Count);
            Assert.All(group.Variables, variable => Assert.Equal(new byte[8], variable.Opaque));
        }
    }

    [Fact]
    public void Rewrite_preserves_existing_opaque_fields_and_zeroes_record_and_tail_padding()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.SetOpaqueAndPaddingSentinels(original);
        byte[] beforeRewrite = (byte[])original.Clone();
        byte[] expectedOpaque = { 0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x7F };

        byte[] rewritten = UefiVarStore.Rewrite(original, "Q", 0, 0);

        Assert.Equal(beforeRewrite, original);
        Assert.Equal(expectedOpaque, UefiVarStoreFixture.ReadOpaque(rewritten, 0, "DeviceModel"));
        Assert.Equal(new byte[8], UefiVarStoreFixture.ReadOpaque(rewritten, 1, "DeviceModel"));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, rewritten);
        UefiVarStoreFixture.AssertTargetAndTailPaddingZero(rewritten);
    }

    [Fact]
    public void Rewrite_keeps_bank_specific_non_target_records_instead_of_copying_a_bank()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage oldParsed = UefiVarStoreFormat.Parse(original);
        byte[] oldBankZero = UefiVarStoreFixture.FindVariable(oldParsed.Banks[0], "RunCycles").Variable.Raw;
        byte[] oldBankOne = UefiVarStoreFixture.FindVariable(oldParsed.Banks[1], "RunCycles").Variable.Raw;
        Assert.NotEqual(oldBankZero, oldBankOne);

        byte[] rewritten = UefiVarStore.Rewrite(original, "Independent Banks", 1, 270);

        UefiVarStoreImage newParsed = UefiVarStoreFormat.Parse(rewritten);
        Assert.Equal(oldBankZero,
            UefiVarStoreFixture.FindVariable(newParsed.Banks[0], "RunCycles").Variable.Raw);
        Assert.Equal(oldBankOne,
            UefiVarStoreFixture.FindVariable(newParsed.Banks[1], "RunCycles").Variable.Raw);
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, rewritten);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(original, rewritten);
    }

    [Fact]
    public void Rewrite_rejects_second_bank_capacity_overflow_atomically()
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.FillBankWithNonTarget(original, 1);
        byte[] beforeRewrite = (byte[])original.Clone();

        IOException failure = Assert.Throws<IOException>(
            () => UefiVarStore.Rewrite(original, new string('G', 96), 0, 90));

        Assert.Contains("银行 1", failure.Message);
        Assert.Contains("容量不足", failure.Message);
        Assert.Equal(beforeRewrite, original);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(0, false, true)]
    [InlineData(1, true, true)]
    public void Strict_reader_and_rewriter_reject_bad_crc(
        int bankIndex, bool lastDescriptor, bool descriptorCrc)
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreBank bank = parsed.Banks[bankIndex];
        int descriptorOffset = lastDescriptor ? bank.LastDescriptorOffset : bank.FirstDescriptorOffset;

        if (descriptorCrc)
        {
            UefiVarStoreFixture.WriteU32(
                image,
                descriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset,
                UefiVarStoreFixture.ReadU32(
                    image, descriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset) ^ 1);
        }
        else
        {
            UefiVarStoreFixture.WriteU32(
                image,
                descriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset,
                UefiVarStoreFixture.ReadU32(
                    image, descriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset) ^ 1);
            // Isolate the VAR2 checksum failure from the DStr checksum that covers this field.
            UefiVarStoreFixture.ResealDescriptorOnly(image, descriptorOffset);
        }

        InvalidDataException readFailure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(image));
        Assert.Contains("CRC32", readFailure.Message);
        Assert.Throws<InvalidDataException>(() => UefiVarStore.Rewrite(image, "Odin", 0, 0));
    }

    [Theory]
    [InlineData("PTBL")]
    [InlineData("VAR2")]
    [InlineData("DStr")]
    public void Strict_reader_rejects_bad_magic(string magic)
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        int offset = 0;
        if (magic != "PTBL")
        {
            UefiVarStoreBank bank = UefiVarStoreFormat.Parse(image).Banks[0];
            offset = magic == "VAR2" ? bank.VariableOffset : bank.FirstDescriptorOffset;
        }

        image[offset] ^= 0xFF;

        Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(image));
        Assert.Throws<InvalidDataException>(() => UefiVarStore.Rewrite(image, "Odin", 0, 0));
    }

    [Fact]
    public void Strict_reader_rejects_used_group_record_and_name_lengths_even_when_resealed()
    {
        byte[] badUsed = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreBank usedBank = UefiVarStoreFormat.Parse(badUsed).Banks[0];
        UefiVarStoreFixture.WriteU32(badUsed, usedBank.VariableOffset + 8, (uint)usedBank.Capacity + 4);
        InvalidDataException usedFailure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(badUsed));
        Assert.Contains("UsedSize", usedFailure.Message);

        byte[] badGroup = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage groupParsed = UefiVarStoreFormat.Parse(badGroup);
        UefiVarStoreBank groupBank = groupParsed.Banks[0];
        int groupOffset = groupBank.VariableOffset + UefiVarStoreFormat.VariableHeaderSize;
        UefiVarStoreFixture.WriteU32(
            badGroup, groupOffset, UefiVarStoreFixture.ReadU32(badGroup, groupOffset) + 1);
        UefiVarStoreFixture.Reseal(badGroup, groupBank);
        InvalidDataException groupFailure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(badGroup));
        Assert.Contains("GroupSize", groupFailure.Message);

        byte[] badRecord = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage recordParsed = UefiVarStoreFormat.Parse(badRecord);
        UefiVarStoreVariableLocation record = UefiVarStoreFixture.FindVariable(
            recordParsed.Banks[0], "DeviceModel", UefiVarStoreFormat.OpenAblGuid);
        UefiVarStoreFixture.WriteU32(
            badRecord, record.RecordOffset, UefiVarStoreFixture.ReadU32(badRecord, record.RecordOffset) + 4);
        UefiVarStoreFixture.Reseal(badRecord, record.Bank);
        InvalidDataException recordFailure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(badRecord));
        Assert.Contains("RecordSize", recordFailure.Message);

        byte[] badName = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage nameParsed = UefiVarStoreFormat.Parse(badName);
        UefiVarStoreVariableLocation name = UefiVarStoreFixture.FindVariable(
            nameParsed.Banks[0], "DeviceModel", UefiVarStoreFormat.OpenAblGuid);
        UefiVarStoreFixture.WriteU16(badName, name.RecordOffset + 16, 23);
        UefiVarStoreFixture.Reseal(badName, name.Bank);
        InvalidDataException nameFailure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(badName));
        Assert.Contains("NameSize", nameFailure.Message);
    }

    [Fact]
    public void Strict_reader_and_rewriter_reject_duplicate_guid_and_name()
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.DuplicateDeviceModelInBankZero(image);

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => UefiVarStore.Validate(image));
        Assert.Contains("重复变量", failure.Message);
        Assert.Throws<InvalidDataException>(() => UefiVarStore.Rewrite(image, "Odin", 0, 0));
    }

    [Theory]
    [InlineData(38U)]
    [InlineData(44U)]
    public void Portal_descriptor_tags_follow_generation_and_survive_rewrite(uint generation)
    {
        byte[] original = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreFixture.RemoveOpenAblGroups(original);
        UefiVarStoreFixture.SetGenerations(original, generation);
        byte[] target = UefiVarStore.Rewrite(original, "AYN Odin 3 Portal", 1, 270);
        UefiVarStoreFixture.AssertDescriptorMetadataPreserved(original, target);
        Assert.Equal(new OpenAblTargetSettings(1, "AYN Odin 3 Portal", 270, "AYN Odin 3 Portal", 1, 0, 1),
            UefiVarStore.ReadTarget(target));
    }

    [Theory]
    [InlineData("tag")]
    [InlineData("generation")]
    [InlineData("attributes")]
    [InlineData("schema")]
    public void Rewrite_rejects_inconsistent_or_unsupported_store_even_when_resealed(string field)
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        var bank = UefiVarStoreFormat.Parse(image).Banks[1];
        int last = bank.LastDescriptorOffset;
        switch (field)
        {
            case "tag":
                image[last + 6] ^= 2;
                break;
            case "generation":
                image[last + 16] ^= 4;
                break;
            case "attributes":
                image[bank.VariableOffset + 16] ^= 1;
                break;
            case "schema":
                var schema = UefiVarStoreFixture.FindVariable(bank, "SettingsSchema", UefiVarStore.OpenAblVendorGuid);
                image[schema.RecordOffset + (int)UefiVarStoreFormat.Align4(18 + schema.Variable.NameBytes.Length)] = 2;
                break;
        }
        UefiVarStoreFixture.Reseal(image, bank);
        Assert.Throws<InvalidDataException>(() => UefiVarStore.Rewrite(image, "AYN Odin 3 Portal", 1, 270));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void Internal_install_overrides_auto_and_external_boot_sources_in_only_the_affected_bank(byte source)
    {
        byte[] original = UefiVarStore.Rewrite(UefiVarStoreFixture.LoadRealSample(), "AYN Odin 3 Portal", 1, 270);
        var banks = UefiVarStoreFormat.Parse(original).Banks;
        var setting = UefiVarStoreFixture.FindVariable(banks[1], "BootSource", UefiVarStore.OpenAblVendorGuid);
        original[setting.RecordOffset + (int)UefiVarStoreFormat.Align4(18 + setting.Variable.NameBytes.Length)] = source;
        UefiVarStoreFixture.Reseal(original, banks[1]);
        Assert.Throws<InvalidDataException>(() => UefiVarStore.ReadTarget(original));
        var target = UefiVarStore.Rewrite(original, "AYN Odin 3 Portal", 1, 270);
        Assert.Equal(1, UefiVarStore.ReadTarget(target).BootSource);
        Assert.True(original.AsSpan(0, banks[1].FirstDescriptorOffset).SequenceEqual(target.AsSpan(0, banks[1].FirstDescriptorOffset)));
        UefiVarStoreFixture.AssertNonTargetVariablesPreserved(original, target);
    }

    [Fact]
    public void ReadTargets_exposes_bank_mismatch_while_ReadTarget_rejects_it()
    {
        byte[] image = UefiVarStoreFixture.LoadRealSample();
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreVariableLocation language = UefiVarStoreFixture.FindVariable(
            parsed.Banks[1], "MenuLanguage", UefiVarStoreFormat.OpenAblGuid);
        int dataOffset = checked((int)UefiVarStoreFormat.Align4(18L + language.Variable.NameBytes.Length));
        image[language.RecordOffset + dataOffset] = 0;
        UefiVarStoreFixture.Reseal(image, language.Bank);

        IReadOnlyList<OpenAblTargetSettings> targets = UefiVarStore.ReadTargets(image);

        Assert.Equal(1, targets[0].MenuLanguage);
        Assert.Equal(0, targets[1].MenuLanguage);
        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => UefiVarStore.ReadTarget(image));
        Assert.Contains("不一致", failure.Message);
    }
}
