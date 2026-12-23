using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.OpenAbl;

internal sealed class UefiVarStoreImage
{
    public List<UefiVarStoreBank> Banks { get; } = new();
}

internal sealed class UefiVarStoreBank
{
    public UefiVarStoreBank(
        int index,
        int firstDescriptorOffset,
        int variableOffset,
        int lastDescriptorOffset,
        int usedSize,
        byte[] originalVariableStorage)
    {
        Index = index;
        FirstDescriptorOffset = firstDescriptorOffset;
        VariableOffset = variableOffset;
        LastDescriptorOffset = lastDescriptorOffset;
        UsedSize = usedSize;
        OriginalVariableStorage = originalVariableStorage;
    }

    public int Index { get; }

    public int FirstDescriptorOffset { get; }

    public int VariableOffset { get; }

    public int LastDescriptorOffset { get; }

    public int UsedSize { get; }

    public int Capacity => OriginalVariableStorage.Length;

    public byte[] OriginalVariableStorage { get; }

    public List<UefiVarStoreGroup> Groups { get; } = new();

    public UefiVarStoreGroup? FindGroup(Guid vendorGuid)
    {
        foreach (UefiVarStoreGroup group in Groups)
        {
            if (group.VendorGuid == vendorGuid)
            {
                return group;
            }
        }

        return null;
    }
}

internal sealed class UefiVarStoreGroup
{
    public UefiVarStoreGroup(Guid vendorGuid, byte[] raw)
    {
        VendorGuid = vendorGuid;
        Raw = raw;
    }

    public Guid VendorGuid { get; }

    public byte[] Raw { get; }

    public List<UefiVarStoreVariable> Variables { get; } = new();

    public UefiVarStoreVariable? FindVariable(string name)
    {
        foreach (UefiVarStoreVariable variable in Variables)
        {
            if (string.Equals(variable.Name, name, StringComparison.Ordinal))
            {
                return variable;
            }
        }

        return null;
    }
}

internal sealed class UefiVarStoreVariable
{
    public UefiVarStoreVariable(
        Guid vendorGuid,
        string name,
        byte[] nameBytes,
        byte[] opaque,
        byte[] data,
        byte[] raw)
    {
        VendorGuid = vendorGuid;
        Name = name;
        NameBytes = nameBytes;
        Opaque = opaque;
        Data = data;
        Raw = raw;
    }

    public Guid VendorGuid { get; }

    public string Name { get; }

    // NameBytes includes the terminating UTF-16LE NUL. Opaque is the eight bytes at record +4.
    public byte[] NameBytes { get; }

    public byte[] Opaque { get; }

    public byte[] Data { get; }

    public byte[] Raw { get; }
}

/// <summary>
/// Qualcomm PTBL/VAR2/DStr decoder for the 4 KiB-page, two-bank type-4 profile.
/// VAR2 and DStr offsets are not fixed.
/// </summary>
internal static class UefiVarStoreFormat
{
    internal const int PageSize = 4096;
    internal const int VariableHeaderSize = 20;
    internal const int GroupHeaderSize = 20;
    internal const int DescriptorVarCrcOffset = 0x14;
    internal const int DescriptorCrcOffset = 0x28;
    internal const int DescriptorCrcInputSize = 0x28;

    private const int PartitionHeaderSize = 0x7C;
    private const int PartitionEntryCount = 4;
    private const int PartitionEntrySize = 16;
    private const int VariableStoreType = 4;

    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);

    internal static readonly Guid OpenAblGuid = new("8c5f2b7e-3a41-4d6c-9e2f-5b7a1c0d4e93");

    public static UefiVarStoreImage Parse(byte[] image)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        (int storeStartPage, int storePageCount) = ParsePartitionTable(image);
        int storeEndPage = storeStartPage + storePageCount;
        var parsed = new UefiVarStoreImage();
        int page = storeStartPage;
        ushort? descriptorVersion = null;

        while (page < storeEndPage)
        {
            int pageOffset = checked(page * PageSize);
            if (IsZero(image.AsSpan(pageOffset, PageSize)))
            {
                page++;
                continue;
            }

            Require(
                HasMagic(image, pageOffset, "DStr"),
                CoreLocalization.T("OpenAbl.VarStoreType4PageNotBankStart", page));

            Require(
                page + 1 < storeEndPage && HasMagic(image, pageOffset + PageSize, "VAR2"),
                CoreLocalization.T("OpenAbl.VarStoreDescriptorNotFollowedByVar2", page));

            if (descriptorVersion is null)
            {
                ushort version = ReadU16(image, pageOffset + 4);
                // Both revisions use the same VAR2 records and DStr CRC fields.
                Require(version is 0x0104 or 0x0105,
                    CoreLocalization.T("OpenAbl.VarStoreDescriptorVersionInvalid", version));
                descriptorVersion = version;
            }

            UefiVarStoreBank bank = ParseBank(image, parsed.Banks.Count, page, storeEndPage, descriptorVersion.Value);
            parsed.Banks.Add(bank);
            page = bank.LastDescriptorOffset / PageSize + 1;
        }

        Require(
            parsed.Banks.Count == 2,
            CoreLocalization.T("OpenAbl.VarStoreBankCountInvalid", parsed.Banks.Count));
        return parsed;
    }

    private static (int StartPage, int PageCount) ParsePartitionTable(byte[] image)
    {
        Require(image.Length >= PartitionHeaderSize,
            CoreLocalization.T("OpenAbl.VarStorePtblHeaderTruncated"));
        Require(image.Length % PageSize == 0,
            CoreLocalization.T("OpenAbl.VarStoreImagePageAlignmentInvalid", image.Length));
        Require(HasMagic(image, 0, "PTBL"),
            CoreLocalization.T("OpenAbl.VarStorePtblMagicMissing"));
        Require(ReadU32(image, 4) == 0x0000_0100u,
            CoreLocalization.T("OpenAbl.VarStorePtblVersionUnsupported"));

        uint headerLength = ReadU32(image, 8);
        uint entryCount = ReadU32(image, 12);
        Require(headerLength == PartitionHeaderSize,
            CoreLocalization.T("OpenAbl.VarStorePtblHeaderLengthInvalid", headerLength));
        Require(entryCount == PartitionEntryCount,
            CoreLocalization.T("OpenAbl.VarStorePtblEntryCountInvalid", entryCount));
        Require(IsZero(image.AsSpan(0x50, PartitionHeaderSize - 0x50)),
            CoreLocalization.T("OpenAbl.VarStorePtblReservedHeaderNotZero"));

        int totalPages = image.Length / PageSize;
        var ranges = new List<(int Start, int End)>();
        int variableStoreStart = -1;
        int variableStorePages = -1;

        for (int index = 0; index < PartitionEntryCount; index++)
        {
            int offset = 0x10 + index * PartitionEntrySize;
            uint type = ReadU32(image, offset);
            int start = ReadU16(image, offset + 4);
            int count = ReadU16(image, offset + 6);
            Require(IsZero(image.AsSpan(offset + 8, 8)),
                CoreLocalization.T("OpenAbl.VarStorePtblEntryReservedNotZero", index));
            Require(count > 0,
                CoreLocalization.T("OpenAbl.VarStorePtblEntryPageCountZero", index));
            Require(start < totalPages && count <= totalPages - start, CoreLocalization.T(
                "OpenAbl.VarStorePtblEntryRangeOutsideImage", index, start, start + count - 1));

            int end = start + count;
            foreach ((int otherStart, int otherEnd) in ranges)
            {
                Require(start >= otherEnd || otherStart >= end,
                    CoreLocalization.T("OpenAbl.VarStorePtblEntryOverlap", index));
            }

            ranges.Add((start, end));
            if (type == VariableStoreType)
            {
                Require(variableStoreStart < 0,
                    CoreLocalization.T("OpenAbl.VarStoreDuplicateType4Entry"));
                variableStoreStart = start;
                variableStorePages = count;
            }
        }

        Require(variableStoreStart >= 0,
            CoreLocalization.T("OpenAbl.VarStoreType4EntryMissing"));
        return (variableStoreStart, variableStorePages);
    }

    private static UefiVarStoreBank ParseBank(byte[] image, int index, int firstDescriptorPage, int storeEndPage, ushort descriptorVersion)
    {
        Require(index < 2, CoreLocalization.T("OpenAbl.VarStoreTooManyBanks"));
        int variablePage = firstDescriptorPage + 1;
        int variableOffset = checked(variablePage * PageSize);
        int firstDescriptorOffset = checked(firstDescriptorPage * PageSize);

        Require(ReadU16(image, variableOffset + 4) == 2,
            CoreLocalization.T("OpenAbl.VarStoreVar2VersionInvalid", index));
        // OpenABL uses non-volatile variables with both boot-service and runtime access (7).
        Require(ReadU16(image, variableOffset + 6) == 1 && ReadU32(image, variableOffset + 16) == 7,
            CoreLocalization.T("OpenAbl.VarStoreVar2FlagsInvalid", index));

        uint usedValue = ReadU32(image, variableOffset + 8);
        uint capacityValue = ReadU32(image, variableOffset + 12);
        Require(capacityValue >= PageSize && capacityValue % PageSize == 0,
            CoreLocalization.T("OpenAbl.VarStoreCapacityInvalid", index, capacityValue));
        Require(capacityValue <= int.MaxValue,
            CoreLocalization.T("OpenAbl.VarStoreCapacityTooLarge", index));
        int capacity = (int)capacityValue;
        int capacityPages = capacity / PageSize;
        Require(capacityPages <= ushort.MaxValue,
            CoreLocalization.T("OpenAbl.VarStoreCapacityPagesTooLarge", index));

        long lastDescriptorPageLong = (long)variablePage + capacityPages;
        Require(lastDescriptorPageLong < storeEndPage,
            CoreLocalization.T("OpenAbl.VarStoreLastDescriptorOutsideType4", index));
        int lastDescriptorPage = (int)lastDescriptorPageLong;
        int lastDescriptorOffset = checked(lastDescriptorPage * PageSize);
        Require(variableOffset <= image.Length - capacity,
            CoreLocalization.T("OpenAbl.VarStoreCapacityOutsideImage", index));
        Require(HasMagic(image, lastDescriptorOffset, "DStr"),
            CoreLocalization.T("OpenAbl.VarStoreLastDescriptorMissing", index, lastDescriptorPage));

        Require(usedValue >= VariableHeaderSize && usedValue <= capacityValue,
            CoreLocalization.T("OpenAbl.VarStoreUsedSizeInvalid", index, usedValue));
        Require(usedValue % 4 == 0,
            CoreLocalization.T("OpenAbl.VarStoreUsedSizeAlignmentInvalid", index));
        int usedSize = (int)usedValue;

        ValidateDescriptor(image, firstDescriptorOffset, descriptorVersion, index, capacityPages, variableOffset, usedSize,
            CoreLocalization.T("OpenAbl.VarStoreFirstDescriptor"));
        ValidateDescriptor(image, lastDescriptorOffset, descriptorVersion, index, capacityPages, variableOffset, usedSize,
            CoreLocalization.T("OpenAbl.VarStoreLastDescriptor"));

        Require(ReadU32(image, firstDescriptorOffset + 16) == ReadU32(image, lastDescriptorOffset + 16),
            CoreLocalization.T("OpenAbl.VarStoreDescriptorGenerationMismatch", index));

        byte[] variableStorage = new byte[capacity];
        Buffer.BlockCopy(image, variableOffset, variableStorage, 0, capacity);
        var bank = new UefiVarStoreBank(
            index,
            firstDescriptorOffset,
            variableOffset,
            lastDescriptorOffset,
            usedSize,
            variableStorage);
        ParseGroups(variableStorage, bank);
        return bank;
    }

    private static void ValidateDescriptor(
        byte[] image,
        int descriptorOffset,
        ushort expectedVersion,
        int bankIndex,
        int capacityPages,
        int variableOffset,
        int usedSize,
        string position)
    {
        Require(HasMagic(image, descriptorOffset, "DStr"),
            CoreLocalization.T("OpenAbl.VarStoreDescriptorMagicMissing", bankIndex, position));
        ushort version = ReadU16(image, descriptorOffset + 4);
        Require(version == expectedVersion, CoreLocalization.T(
            "OpenAbl.VarStoreDescriptorVersionMismatch", bankIndex, position, version, expectedVersion));
        // On SM8750 the DStr tag rotates with the generation, not just the physical bank:
        // e.g. generations 38/39 use tags 2/3, while 44/45 use 0/1 at the same offsets.
        uint generation = ReadU32(image, descriptorOffset + 16);
        Require(ReadU16(image, descriptorOffset + 6) == (generation & 3) && (generation & 1) == bankIndex,
            CoreLocalization.T("OpenAbl.VarStoreDescriptorBankMismatch", bankIndex, position));
        Require(ReadU32(image, descriptorOffset + 8) == 1,
            CoreLocalization.T("OpenAbl.VarStoreDescriptorFlags8Invalid", bankIndex, position));
        Require(ReadU16(image, descriptorOffset + 12) == capacityPages,
            CoreLocalization.T("OpenAbl.VarStoreDescriptorCapacityMismatch", bankIndex, position));
        Require(ReadU16(image, descriptorOffset + 14) == 1,
            CoreLocalization.T("OpenAbl.VarStoreDescriptorFlags14Invalid", bankIndex, position));

        uint storedDescriptorCrc = ReadU32(image, descriptorOffset + DescriptorCrcOffset);
        uint actualDescriptorCrc = Crc32IEEE.Compute(
            image.AsSpan(descriptorOffset, DescriptorCrcInputSize));
        Require(storedDescriptorCrc == actualDescriptorCrc, CoreLocalization.T(
            "OpenAbl.VarStoreDescriptorCrcMismatch",
            bankIndex, position, storedDescriptorCrc, actualDescriptorCrc));

        uint storedVariableCrc = ReadU32(image, descriptorOffset + DescriptorVarCrcOffset);
        uint actualVariableCrc = Crc32IEEE.Compute(image.AsSpan(variableOffset, usedSize));
        Require(storedVariableCrc == actualVariableCrc, CoreLocalization.T(
            "OpenAbl.VarStoreVariableCrcMismatch",
            bankIndex, position, storedVariableCrc, actualVariableCrc));
    }

    private static void ParseGroups(byte[] storage, UefiVarStoreBank bank)
    {
        var groupGuids = new HashSet<Guid>();
        var variableIdentities = new HashSet<(Guid VendorGuid, string Name)>();
        int groupOffset = VariableHeaderSize;

        while (groupOffset < bank.UsedSize)
        {
            int groupRemaining = bank.UsedSize - groupOffset;
            Require(groupRemaining >= GroupHeaderSize, CoreLocalization.T(
                "OpenAbl.VarStoreGroupHeaderTruncated", bank.Index, groupOffset));

            uint groupSizeValue = ReadU32(storage, groupOffset);
            Require(groupSizeValue >= GroupHeaderSize && groupSizeValue <= int.MaxValue,
                CoreLocalization.T("OpenAbl.VarStoreGroupSizeInvalid",
                    bank.Index, groupOffset, groupSizeValue));
            int groupSize = (int)groupSizeValue;
            Require(groupSize % 4 == 0, CoreLocalization.T(
                "OpenAbl.VarStoreGroupSizeAlignmentInvalid", bank.Index, groupOffset));
            Require(groupSize <= groupRemaining, CoreLocalization.T(
                "OpenAbl.VarStoreGroupSizeExceedsUsedSize", bank.Index, groupOffset, groupSize));
            int groupEnd = groupOffset + groupSize;

            Guid vendorGuid = new(storage.AsSpan(groupOffset + 4, 16));
            Require(groupGuids.Add(vendorGuid),
                CoreLocalization.T("OpenAbl.VarStoreDuplicateGroupGuid", bank.Index, vendorGuid));

            byte[] rawGroup = new byte[groupSize];
            Buffer.BlockCopy(storage, groupOffset, rawGroup, 0, groupSize);
            var group = new UefiVarStoreGroup(vendorGuid, rawGroup);
            int recordOffset = groupOffset + GroupHeaderSize;

            while (recordOffset < groupEnd)
            {
                int recordRemaining = groupEnd - recordOffset;
                Require(recordRemaining >= 20, CoreLocalization.T(
                    "OpenAbl.VarStoreRecordHeaderTruncated", bank.Index, recordOffset));

                uint recordSizeValue = ReadU32(storage, recordOffset);
                uint dataSizeValue = ReadU32(storage, recordOffset + 12);
                ushort nameSize = ReadU16(storage, recordOffset + 16);
                Require(recordSizeValue >= 20 && recordSizeValue <= int.MaxValue,
                    CoreLocalization.T("OpenAbl.VarStoreRecordSizeInvalid",
                        bank.Index, recordOffset, recordSizeValue));
                int recordSize = (int)recordSizeValue;
                Require(recordSize <= recordRemaining, CoreLocalization.T(
                    "OpenAbl.VarStoreRecordSizeExceedsGroup", bank.Index, recordOffset, recordSize));
                Require(nameSize >= 2 && nameSize % 2 == 0, CoreLocalization.T(
                    "OpenAbl.VarStoreNameSizeInvalid", bank.Index, recordOffset, nameSize));
                Require(18L + nameSize <= recordSize, CoreLocalization.T(
                    "OpenAbl.VarStoreNameExceedsRecord", bank.Index, recordOffset));

                long expectedSize = 20L + Align4(nameSize) + Align4(dataSizeValue);
                Require(expectedSize == recordSize, CoreLocalization.T(
                    "OpenAbl.VarStoreRecordSizeFormulaMismatch",
                    bank.Index, recordOffset, recordSize, expectedSize));

                int dataOffset = checked((int)Align4(18L + nameSize));
                Require(dataOffset <= recordSize && dataSizeValue <= (uint)(recordSize - dataOffset),
                    CoreLocalization.T("OpenAbl.VarStoreDataExceedsRecord", bank.Index, recordOffset));
                int nameOffset = recordOffset + 18;
                Require(storage[nameOffset + nameSize - 2] == 0 && storage[nameOffset + nameSize - 1] == 0,
                    CoreLocalization.T("OpenAbl.VarStoreNameTerminatorMissing", bank.Index, recordOffset));

                string name = DecodeName(storage, recordOffset, nameOffset, nameSize, bank.Index);
                Require(name.Length > 0,
                    CoreLocalization.T("OpenAbl.VarStoreNameEmpty", bank.Index, recordOffset));
                Require(variableIdentities.Add((vendorGuid, name)), CoreLocalization.T(
                    "OpenAbl.VarStoreDuplicateVariable", bank.Index, vendorGuid, name));

                byte[] nameBytes = new byte[nameSize];
                byte[] opaque = new byte[8];
                byte[] data = new byte[(int)dataSizeValue];
                byte[] rawRecord = new byte[recordSize];
                Buffer.BlockCopy(storage, nameOffset, nameBytes, 0, nameSize);
                Buffer.BlockCopy(storage, recordOffset + 4, opaque, 0, opaque.Length);
                Buffer.BlockCopy(storage, recordOffset + dataOffset, data, 0, data.Length);
                Buffer.BlockCopy(storage, recordOffset, rawRecord, 0, recordSize);
                group.Variables.Add(new UefiVarStoreVariable(
                    vendorGuid, name, nameBytes, opaque, data, rawRecord));
                recordOffset += recordSize;
            }

            Require(recordOffset == groupEnd, CoreLocalization.T(
                "OpenAbl.VarStoreGroupRecordsDoNotFillGroup", bank.Index, groupOffset));
            bank.Groups.Add(group);
            groupOffset = groupEnd;
        }

        Require(groupOffset == bank.UsedSize,
            CoreLocalization.T("OpenAbl.VarStoreGroupsDoNotFillUsedSize", bank.Index));
    }

    private static string DecodeName(byte[] storage, int recordOffset, int nameOffset, ushort nameSize, int bankIndex)
    {
        for (int index = 0; index < nameSize - 2; index += 2)
        {
            Require(storage[nameOffset + index] != 0 || storage[nameOffset + index + 1] != 0,
                CoreLocalization.T("OpenAbl.VarStoreNameContainsNul", bankIndex, recordOffset));
        }

        try
        {
            return StrictUnicode.GetString(storage, nameOffset, nameSize - 2);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "OpenAbl.VarStoreNameInvalidUtf16", bankIndex, recordOffset), exception);
        }
    }

    private static bool HasMagic(byte[] image, int offset, string magic)
    {
        for (int index = 0; index < magic.Length; index++)
        {
            if (image[offset + index] != (byte)magic[index])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsZero(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static long Align4(long value) => checked((value + 3) & ~3L);

    internal static ushort ReadU16(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));

    internal static uint ReadU32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.VarStoreInvalidFormat", message));
        }
    }
}

internal static class Crc32IEEE
{
    public static uint Compute(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xEDB8_8320u);
            }
        }

        return ~crc;
    }
}
