using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ArmadaInstaller.Core.OpenAbl;
using Xunit;

namespace ArmadaInstaller.Core.Tests.Support;

internal sealed record UefiVarStoreVariableLocation(
    UefiVarStoreBank Bank,
    UefiVarStoreGroup Group,
    UefiVarStoreVariable Variable,
    int GroupRelativeOffset,
    int RecordRelativeOffset)
{
    public int GroupOffset => Bank.VariableOffset + GroupRelativeOffset;

    public int RecordOffset => Bank.VariableOffset + RecordRelativeOffset;
}

internal sealed record UefiVarStoreVariableSnapshot(Guid VendorGuid, string Name, byte[] Raw);

/// <summary>Mutates only in-memory test copies and uses the production decoder to locate every field.</summary>
internal static class UefiVarStoreFixture
{
    public const string FixtureFileName = "uefivarstore-before-openabl.bin";
    public const string ExpectedSha256 = "2e6bd4bf12126521154ca3503e2d65b7193a34aaf75772a02ac0cd0b9fbbfcd8";

    public static byte[] LoadRealSample()
    {
        byte[] image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", FixtureFileName));
        Assert.Equal(524288, image.Length);
        Assert.Equal(ExpectedSha256, Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant());
        return image;
    }

    public static UefiVarStoreVariableLocation FindVariable(
        UefiVarStoreBank bank, string name, Guid? vendorGuid = null)
    {
        int groupRelativeOffset = UefiVarStoreFormat.VariableHeaderSize;
        foreach (UefiVarStoreGroup group in bank.Groups)
        {
            int recordRelativeOffset = groupRelativeOffset + UefiVarStoreFormat.GroupHeaderSize;
            foreach (UefiVarStoreVariable variable in group.Variables)
            {
                if ((!vendorGuid.HasValue || group.VendorGuid == vendorGuid.Value) &&
                    string.Equals(variable.Name, name, StringComparison.Ordinal))
                {
                    return new UefiVarStoreVariableLocation(
                        bank, group, variable, groupRelativeOffset, recordRelativeOffset);
                }

                recordRelativeOffset += variable.Raw.Length;
            }

            groupRelativeOffset += group.Raw.Length;
        }

        throw new InvalidDataException($"Test image bank {bank.Index} has no variable named {name}.");
    }

    public static int FindGroupRelativeOffset(UefiVarStoreBank bank, Guid vendorGuid)
    {
        int offset = UefiVarStoreFormat.VariableHeaderSize;
        foreach (UefiVarStoreGroup group in bank.Groups)
        {
            if (group.VendorGuid == vendorGuid)
            {
                return offset;
            }

            offset += group.Raw.Length;
        }

        throw new InvalidDataException($"Test image bank {bank.Index} has no group {vendorGuid}.");
    }

    public static void RemoveOpenAblGroups(byte[] image)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        foreach (UefiVarStoreBank bank in parsed.Banks)
        {
            UefiVarStoreGroup group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid)!;
            int groupRelativeOffset = FindGroupRelativeOffset(bank, group.VendorGuid);
            int groupOffset = bank.VariableOffset + groupRelativeOffset;
            int trailingBytes = bank.UsedSize - groupRelativeOffset - group.Raw.Length;
            Buffer.BlockCopy(
                image, groupOffset + group.Raw.Length, image, groupOffset, trailingBytes);

            int newUsedSize = bank.UsedSize - group.Raw.Length;
            WriteU32(image, bank.VariableOffset + 8, (uint)newUsedSize);
            Array.Clear(image, bank.VariableOffset + newUsedSize, bank.Capacity - newUsedSize);
            Reseal(image, bank);
        }
    }

    public static void SetDescriptorVersion(byte[] image, ushort version)
    {
        foreach (var bank in UefiVarStoreFormat.Parse(image).Banks)
        {
            foreach (int offset in new[] { bank.FirstDescriptorOffset, bank.LastDescriptorOffset })
            {
                WriteU16(image, offset + 4, version);
                ResealDescriptorOnly(image, offset);
            }
        }
    }

    public static void SetGenerations(byte[] image, uint firstGeneration)
    {
        foreach (var bank in UefiVarStoreFormat.Parse(image).Banks)
        {
            uint generation = firstGeneration + (uint)bank.Index;
            foreach (int offset in new[] { bank.FirstDescriptorOffset, bank.LastDescriptorOffset })
            {
                WriteU16(image, offset + 6, (ushort)(generation & 3));
                WriteU32(image, offset + 16, generation);
                ResealDescriptorOnly(image, offset);
            }
        }
    }

    public static void FillBankWithNonTarget(byte[] image, int bankIndex)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreBank bank = parsed.Banks[bankIndex];
        int groupRelativeOffset = FindGroupRelativeOffset(bank, UefiVarStoreFormat.OpenAblGuid);
        UefiVarStoreGroup group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid)!;
        int freeBytes = bank.Capacity - bank.UsedSize;

        // "Filler" has NameSize=14: RecordSize=36+align4(DataSize). Choosing a
        // four-byte-aligned DataSize makes this record consume all remaining free bytes.
        int dataSize = freeBytes - 36;
        Assert.True(dataSize >= 0 && dataSize % 4 == 0);
        byte[] filler = NewRecord("Filler", new byte[dataSize]);
        Assert.Equal(freeBytes, filler.Length);

        int groupEndRelative = groupRelativeOffset + group.Raw.Length;
        int trailingBytes = bank.UsedSize - groupEndRelative;
        Buffer.BlockCopy(
            image,
            bank.VariableOffset + groupEndRelative,
            image,
            bank.VariableOffset + groupEndRelative + freeBytes,
            trailingBytes);
        Buffer.BlockCopy(
            filler, 0, image, bank.VariableOffset + groupEndRelative, filler.Length);
        WriteU32(
            image,
            bank.VariableOffset + groupRelativeOffset,
            (uint)(group.Raw.Length + filler.Length));
        WriteU32(image, bank.VariableOffset + 8, (uint)bank.Capacity);
        Reseal(image, bank);
        UefiVarStore.Validate(image);
    }

    public static void DuplicateDeviceModelInBankZero(byte[] image)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreBank bank = parsed.Banks[0];
        UefiVarStoreVariableLocation location = FindVariable(
            bank, "DeviceModel", UefiVarStoreFormat.OpenAblGuid);
        byte[] duplicate = location.Variable.Raw;
        int insertionOffset = location.RecordOffset + duplicate.Length;
        int oldUsedEnd = bank.VariableOffset + bank.UsedSize;
        Assert.True(bank.UsedSize + duplicate.Length <= bank.Capacity);

        Buffer.BlockCopy(
            image, insertionOffset, image, insertionOffset + duplicate.Length, oldUsedEnd - insertionOffset);
        Buffer.BlockCopy(duplicate, 0, image, insertionOffset, duplicate.Length);
        WriteU32(image, location.GroupOffset, (uint)(location.Group.Raw.Length + duplicate.Length));
        int newUsedSize = bank.UsedSize + duplicate.Length;
        WriteU32(image, bank.VariableOffset + 8, (uint)newUsedSize);
        Array.Clear(image, bank.VariableOffset + newUsedSize, bank.Capacity - newUsedSize);
        Reseal(image, bank);
    }

    public static void SetOpaqueAndPaddingSentinels(byte[] image)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreBank bank = parsed.Banks[0];
        UefiVarStoreVariableLocation location = FindVariable(
            bank, "DeviceModel", UefiVarStoreFormat.OpenAblGuid);
        byte[] opaque = { 0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x7F };
        Buffer.BlockCopy(opaque, 0, image, location.RecordOffset + 4, opaque.Length);
        image[location.RecordOffset + location.Variable.Raw.Length - 1] = 0xA5;
        image[bank.VariableOffset + bank.Capacity - 1] = 0xA6;
        Reseal(image, bank);
    }

    public static byte[] ReadOpaque(byte[] image, int bankIndex, string name)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        UefiVarStoreVariableLocation location = FindVariable(
            parsed.Banks[bankIndex], name, UefiVarStoreFormat.OpenAblGuid);
        byte[] opaque = new byte[8];
        Buffer.BlockCopy(image, location.RecordOffset + 4, opaque, 0, opaque.Length);
        return opaque;
    }

    public static void AssertTargetAndTailPaddingZero(byte[] image)
    {
        string[] targetNames =
        {
            "SettingsSchema", "DeviceModel", "DeviceModelRotation",
            "DeviceModelRotationFor", "MenuLanguage", "BootMode", "BootSource",
        };
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        foreach (UefiVarStoreBank bank in parsed.Banks)
        {
            foreach (string name in targetNames)
            {
                UefiVarStoreVariableLocation location = FindVariable(
                    bank, name, UefiVarStoreFormat.OpenAblGuid);
                int recordSize = checked((int)ReadU32(image, location.RecordOffset));
                int dataSize = checked((int)ReadU32(image, location.RecordOffset + 12));
                int nameSize = ReadU16(image, location.RecordOffset + 16);
                int dataOffset = checked((int)UefiVarStoreFormat.Align4(18L + nameSize));
                for (int offset = 18 + nameSize; offset < dataOffset; offset++)
                {
                    Assert.Equal(0, image[location.RecordOffset + offset]);
                }

                for (int offset = dataOffset + dataSize; offset < recordSize; offset++)
                {
                    Assert.Equal(0, image[location.RecordOffset + offset]);
                }
            }

            int usedSize = checked((int)ReadU32(image, bank.VariableOffset + 8));
            for (int offset = usedSize; offset < bank.Capacity; offset++)
            {
                Assert.Equal(0, image[bank.VariableOffset + offset]);
            }
        }
    }

    public static List<UefiVarStoreVariableSnapshot> NonTargetVariables(byte[] image, int bankIndex)
    {
        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        var result = new List<UefiVarStoreVariableSnapshot>();
        foreach (UefiVarStoreGroup group in parsed.Banks[bankIndex].Groups)
        {
            foreach (UefiVarStoreVariable variable in group.Variables)
            {
                if (group.VendorGuid == UefiVarStoreFormat.OpenAblGuid && IsTarget(variable.Name))
                {
                    continue;
                }

                result.Add(new UefiVarStoreVariableSnapshot(
                    group.VendorGuid, variable.Name, (byte[])variable.Raw.Clone()));
            }
        }

        return result;
    }

    public static void AssertNonTargetVariablesPreserved(byte[] before, byte[] after)
    {
        for (int bankIndex = 0; bankIndex < 2; bankIndex++)
        {
            List<UefiVarStoreVariableSnapshot> expected = NonTargetVariables(before, bankIndex);
            List<UefiVarStoreVariableSnapshot> actual = NonTargetVariables(after, bankIndex);
            Assert.Equal(expected.Count, actual.Count);
            for (int index = 0; index < expected.Count; index++)
            {
                Assert.Equal(expected[index].VendorGuid, actual[index].VendorGuid);
                Assert.Equal(expected[index].Name, actual[index].Name);
                Assert.Equal(expected[index].Raw, actual[index].Raw);
            }
        }
    }

    public static void AssertDescriptorMetadataPreserved(byte[] before, byte[] after)
    {
        UefiVarStoreImage oldParsed = UefiVarStoreFormat.Parse(before);
        UefiVarStoreImage newParsed = UefiVarStoreFormat.Parse(after);
        for (int bankIndex = 0; bankIndex < 2; bankIndex++)
        {
            UefiVarStoreBank oldBank = oldParsed.Banks[bankIndex];
            UefiVarStoreBank newBank = newParsed.Banks[bankIndex];
            Assert.Equal(oldBank.FirstDescriptorOffset, newBank.FirstDescriptorOffset);
            Assert.Equal(oldBank.LastDescriptorOffset, newBank.LastDescriptorOffset);
            foreach (int descriptorOffset in new[] { oldBank.FirstDescriptorOffset, oldBank.LastDescriptorOffset })
            {
                for (int offset = 0; offset < UefiVarStoreFormat.PageSize; offset++)
                {
                    bool crc =
                        (offset >= UefiVarStoreFormat.DescriptorVarCrcOffset &&
                         offset < UefiVarStoreFormat.DescriptorVarCrcOffset + 4) ||
                        (offset >= UefiVarStoreFormat.DescriptorCrcOffset &&
                         offset < UefiVarStoreFormat.DescriptorCrcOffset + 4);
                    if (!crc)
                    {
                        Assert.Equal(before[descriptorOffset + offset], after[descriptorOffset + offset]);
                    }
                }
            }
        }
    }

    public static byte[] RelocateType4ToAppendedPages(byte[] image)
    {
        int entryOffset = -1;
        for (int index = 0; index < 4; index++)
        {
            int candidate = 0x10 + index * 16;
            if (ReadU32(image, candidate) == 4)
            {
                entryOffset = candidate;
                break;
            }
        }

        Assert.True(entryOffset >= 0);
        int oldStartPage = ReadU16(image, entryOffset + 4);
        int pageCount = ReadU16(image, entryOffset + 6);
        int newStartPage = image.Length / UefiVarStoreFormat.PageSize;
        Assert.True(newStartPage <= ushort.MaxValue);
        var relocated = new byte[image.Length + pageCount * UefiVarStoreFormat.PageSize];
        Buffer.BlockCopy(image, 0, relocated, 0, image.Length);
        Buffer.BlockCopy(
            image,
            oldStartPage * UefiVarStoreFormat.PageSize,
            relocated,
            newStartPage * UefiVarStoreFormat.PageSize,
            pageCount * UefiVarStoreFormat.PageSize);
        Array.Clear(
            relocated, oldStartPage * UefiVarStoreFormat.PageSize, pageCount * UefiVarStoreFormat.PageSize);
        WriteU16(relocated, entryOffset + 4, (ushort)newStartPage);
        return relocated;
    }

    public static void Reseal(byte[] image, UefiVarStoreBank bank)
    {
        int usedSize = checked((int)ReadU32(image, bank.VariableOffset + 8));
        uint variableCrc = Crc32IEEE.Compute(image.AsSpan(bank.VariableOffset, usedSize));
        foreach (int descriptorOffset in new[] { bank.FirstDescriptorOffset, bank.LastDescriptorOffset })
        {
            WriteU32(image, descriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset, variableCrc);
            uint descriptorCrc = Crc32IEEE.Compute(
                image.AsSpan(descriptorOffset, UefiVarStoreFormat.DescriptorCrcInputSize));
            WriteU32(image, descriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset, descriptorCrc);
        }
    }

    public static void ResealDescriptorOnly(byte[] image, int descriptorOffset)
    {
        uint descriptorCrc = Crc32IEEE.Compute(
            image.AsSpan(descriptorOffset, UefiVarStoreFormat.DescriptorCrcInputSize));
        WriteU32(image, descriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset, descriptorCrc);
    }

    public static ushort ReadU16(byte[] image, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(offset, 2));

    public static uint ReadU32(byte[] image, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(offset, 4));

    public static void WriteU16(byte[] image, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset, 2), value);

    public static void WriteU32(byte[] image, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset, 4), value);

    private static byte[] NewRecord(string name, byte[] data)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(name + "\0");
        int recordSize = checked((int)(20L + UefiVarStoreFormat.Align4(nameBytes.Length) +
            UefiVarStoreFormat.Align4(data.Length)));
        int dataOffset = checked((int)UefiVarStoreFormat.Align4(18L + nameBytes.Length));
        byte[] record = new byte[recordSize];
        WriteU32(record, 0, (uint)recordSize);
        WriteU32(record, 12, (uint)data.Length);
        WriteU16(record, 16, (ushort)nameBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, record, 18, nameBytes.Length);
        Buffer.BlockCopy(data, 0, record, dataOffset, data.Length);
        return record;
    }

    private static bool IsTarget(string name)
    {
        return name is "SettingsSchema" or "DeviceModel" or "DeviceModelRotation" or
            "DeviceModelRotationFor" or "MenuLanguage" or "BootMode" or "BootSource";
    }
}
