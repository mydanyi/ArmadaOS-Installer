using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>OpenABL v1.2 settings for an internal installation (Core/Settings.h and Menu/Menu.c).</summary>
public sealed record OpenAblTargetSettings(
    byte SettingsSchema,
    string DeviceModel,
    ushort DeviceModelRotation,
    string DeviceModelRotationFor,
    byte MenuLanguage,
    byte BootMode,
    byte BootSource)
{
    internal static OpenAblTargetSettings ForInstall(string model, byte language, ushort rotation) =>
        new(1, model, rotation, model, language, UefiVarStore.LinuxBootMode, UefiVarStore.InternalBootSource);
}

/// <summary>
/// Rewrites both type-4 banks of a complete Qualcomm PTBL image independently. The caller's array is never
/// modified, and a semantic no-op returns a byte-for-byte identical clone.
/// </summary>
public static class UefiVarStore
{
    public const byte EnglishLanguage = 0;
    public const byte ChineseLanguage = 1;
    public const byte LinuxBootMode = 0;
    public const byte InternalBootSource = 1;
    public const ushort NoModelRotation = 0xFFFF;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static Guid OpenAblVendorGuid => UefiVarStoreFormat.OpenAblGuid;

    /// <summary>
    /// Validates PTBL, both VAR2 banks, all groups/records, variable uniqueness and all four DStr
    /// checksums. An absent OpenABL group is structurally valid so that <see cref="Rewrite"/> can add it.
    /// </summary>
    public static void Validate(byte[] image)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        _ = UefiVarStoreFormat.Parse(image);
    }

    /// <summary>
    /// Reads and type-checks the target settings independently in each bank, in PTBL order.
    /// Unlike <see cref="ReadTarget"/>, this method can expose a between-generation bank mismatch.
    /// </summary>
    public static IReadOnlyList<OpenAblTargetSettings> ReadTargets(byte[] image)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        UefiVarStoreImage parsed = UefiVarStoreFormat.Parse(image);
        var targets = new OpenAblTargetSettings[parsed.Banks.Count];
        for (int index = 0; index < parsed.Banks.Count; index++)
        {
            targets[index] = DecodeTarget(parsed.Banks[index]);
        }

        return Array.AsReadOnly(targets);
    }

    /// <summary>
    /// Reads the logical target settings. Both banks must contain the same valid values; use
    /// <see cref="ReadTargets"/> when deliberately inspecting divergent generations.
    /// </summary>
    public static OpenAblTargetSettings ReadTarget(byte[] image)
    {
        IReadOnlyList<OpenAblTargetSettings> targets = ReadTargets(image);
        if (targets[0] != targets[1])
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.VarStoreTargetBanksDiffer"));
        }

        return targets[0];
    }

    /// <summary>
    /// Upserts SettingsSchema=1, DeviceModel/DeviceModelRotationFor as UTF-8, DeviceModelRotation
    /// as LE16, MenuLanguage as 0/1, BootMode=0 (Linux) and BootSource=1 (Internal) in both banks.
    /// Existing non-target records and existing target records' opaque bytes are preserved. New
    /// records use zero opaque bytes. Every emitted target/free-space padding byte is zero.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The model is empty, longer than 96 UTF-8 bytes, not encodable as strict UTF-8, or contains NUL.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The language is neither 0 nor 1.</exception>
    /// <exception cref="InvalidDataException">The source or rewritten image fails strict validation.</exception>
    /// <exception cref="IOException">Either bank lacks capacity; no image is returned in that case.</exception>
    public static byte[] Rewrite(byte[] original, string model, byte language, ushort modelRotation)
    {
        if (original is null)
        {
            throw new ArgumentNullException(nameof(original));
        }

        byte[] modelBytes = EncodeModel(model);
        if (language > ChineseLanguage)
        {
            throw new ArgumentOutOfRangeException(
                nameof(language), language, CoreLocalization.T("OpenAbl.VarStoreLanguageInvalid"));
        }

        if (modelRotation is not (0 or 90 or 180 or 270 or NoModelRotation))
        {
            throw new ArgumentOutOfRangeException(nameof(modelRotation), modelRotation,
                CoreLocalization.T("OpenAbl.SettingsRotationInvalid"));
        }

        var expected = OpenAblTargetSettings.ForInstall(model, language, modelRotation);
        TargetValue[] targets = CreateTargets(modelBytes, expected);
        UefiVarStoreImage before = UefiVarStoreFormat.Parse(original);

        // Build every changed bank before cloning/sealing the result. In particular, a capacity
        // failure in bank 1 cannot leave a partially rewritten bank 0 visible to the caller.
        var rebuiltStorage = new byte[]?[before.Banks.Count];
        var changed = new bool[before.Banks.Count];
        for (int index = 0; index < before.Banks.Count; index++)
        {
            UefiVarStoreBank bank = before.Banks[index];
            var schema = bank.FindGroup(OpenAblVendorGuid)?.FindVariable("SettingsSchema");
            if (schema is not null)
            {
                byte version = ReadByte(schema, bank.Index);
                UefiVarStoreFormat.Require(version == expected.SettingsSchema,
                    CoreLocalization.T("OpenAbl.VarStoreSchemaUnsupported", bank.Index, version));
            }
            if (TargetRecordsMatch(bank, targets))
            {
                continue;
            }

            byte[] storage = BuildBank(bank, targets);
            rebuiltStorage[index] = storage;
            changed[index] = !storage.AsSpan().SequenceEqual(bank.OriginalVariableStorage);
        }

        byte[] output = (byte[])original.Clone();
        for (int index = 0; index < before.Banks.Count; index++)
        {
            if (!changed[index])
            {
                continue;
            }

            UefiVarStoreBank bank = before.Banks[index];
            byte[] storage = rebuiltStorage[index]!;
            Buffer.BlockCopy(storage, 0, output, bank.VariableOffset, storage.Length);
            SealBank(output, bank);
        }

        UefiVarStoreImage after = UefiVarStoreFormat.Parse(output);
        VerifyRewrite(original, output, before, after, changed, targets, expected);
        return output;
    }

    private static OpenAblTargetSettings DecodeTarget(UefiVarStoreBank bank)
    {
        UefiVarStoreGroup? group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid);
        UefiVarStoreFormat.Require(group is not null, CoreLocalization.T(
            "OpenAbl.VarStoreMissingGroup", bank.Index, UefiVarStoreFormat.OpenAblGuid));

        UefiVarStoreVariable schema = RequiredVariable(group!, bank.Index, "SettingsSchema");
        UefiVarStoreVariable model = RequiredVariable(group!, bank.Index, "DeviceModel");
        UefiVarStoreVariable rotation = RequiredVariable(group!, bank.Index, "DeviceModelRotation");
        UefiVarStoreVariable rotationFor = RequiredVariable(group!, bank.Index, "DeviceModelRotationFor");
        UefiVarStoreVariable language = RequiredVariable(group!, bank.Index, "MenuLanguage");
        UefiVarStoreVariable bootMode = RequiredVariable(group!, bank.Index, "BootMode");
        UefiVarStoreVariable bootSource = RequiredVariable(group!, bank.Index, "BootSource");

        byte schemaValue = ReadByte(schema, bank.Index);
        UefiVarStoreFormat.Require(schemaValue == 1, CoreLocalization.T(
            "OpenAbl.VarStoreSchemaUnsupported", bank.Index, schemaValue));
        string modelValue = DecodeModel(model.Data, bank.Index, "DeviceModel");
        string rotationForValue = DecodeModel(rotationFor.Data, bank.Index, "DeviceModelRotationFor");
        UefiVarStoreFormat.Require(
            string.Equals(modelValue, rotationForValue, StringComparison.Ordinal),
            CoreLocalization.T("OpenAbl.VarStoreRotationModelMismatch", bank.Index));

        RequireDataSize(rotation, 2, bank.Index);
        ushort rotationValue = BinaryPrimitives.ReadUInt16LittleEndian(rotation.Data);
        byte languageValue = ReadByte(language, bank.Index);
        UefiVarStoreFormat.Require(languageValue <= 1, CoreLocalization.T(
            "OpenAbl.VarStoreLanguageValueInvalid", bank.Index, languageValue));
        byte bootModeValue = ReadByte(bootMode, bank.Index);
        UefiVarStoreFormat.Require(bootModeValue <= 1, CoreLocalization.T(
            "OpenAbl.VarStoreBootModeInvalid", bank.Index, bootModeValue));

        byte bootSourceValue = ReadByte(bootSource, bank.Index);
        UefiVarStoreFormat.Require(bootSourceValue <= 3, CoreLocalization.T(
            "OpenAbl.VarStoreBootSourceInvalid", bank.Index, bootSourceValue));

        return new OpenAblTargetSettings(
            schemaValue, modelValue, rotationValue, rotationForValue, languageValue, bootModeValue, bootSourceValue);
    }

    private static UefiVarStoreVariable RequiredVariable(
        UefiVarStoreGroup group, int bankIndex, string name)
    {
        UefiVarStoreVariable? variable = group.FindVariable(name);
        UefiVarStoreFormat.Require(variable is not null, CoreLocalization.T(
            "OpenAbl.VarStoreRequiredVariableMissing", bankIndex, name));
        return variable!;
    }

    private static byte ReadByte(UefiVarStoreVariable variable, int bankIndex)
    {
        RequireDataSize(variable, 1, bankIndex);
        return variable.Data[0];
    }

    private static void RequireDataSize(UefiVarStoreVariable variable, int expected, int bankIndex)
    {
        UefiVarStoreFormat.Require(variable.Data.Length == expected, CoreLocalization.T(
            "OpenAbl.VarStoreDataSizeMismatch", bankIndex, variable.Name, variable.Data.Length, expected));
    }

    private static string DecodeModel(byte[] bytes, int bankIndex, string name)
    {
        UefiVarStoreFormat.Require(bytes.Length >= 1 && bytes.Length <= 96, CoreLocalization.T(
            "OpenAbl.VarStoreModelLengthInvalid", bankIndex, name, bytes.Length));
        UefiVarStoreFormat.Require(Array.IndexOf(bytes, (byte)0) < 0, CoreLocalization.T(
            "OpenAbl.VarStoreModelContainsNul", bankIndex, name));
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "OpenAbl.VarStoreModelInvalidUtf8", bankIndex, name), exception);
        }
    }

    private static byte[] EncodeModel(string model)
    {
        if (model is null)
        {
            throw new ArgumentNullException(nameof(model));
        }

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(model);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException(CoreLocalization.T(
                "OpenAbl.VarStoreModelNotUtf8Encodable"), nameof(model), exception);
        }

        if (bytes.Length < 1 || bytes.Length > 96)
        {
            throw new ArgumentException(CoreLocalization.T(
                "OpenAbl.VarStoreModelByteLengthInvalid", bytes.Length), nameof(model));
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            throw new ArgumentException(CoreLocalization.T(
                "OpenAbl.VarStoreModelMustNotContainNul"), nameof(model));
        }

        return bytes;
    }

    private static TargetValue[] CreateTargets(byte[] model, OpenAblTargetSettings settings)
    {
        var rotationBytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(rotationBytes, settings.DeviceModelRotation);
        return new[]
        {
            new TargetValue("SettingsSchema", new byte[] { settings.SettingsSchema }),
            new TargetValue("DeviceModel", (byte[])model.Clone()),
            new TargetValue("DeviceModelRotation", rotationBytes),
            new TargetValue("DeviceModelRotationFor", (byte[])model.Clone()),
            new TargetValue("MenuLanguage", new byte[] { settings.MenuLanguage }),
            new TargetValue("BootMode", new byte[] { settings.BootMode }),
            new TargetValue("BootSource", new byte[] { settings.BootSource }),
        };
    }

    private static bool TargetRecordsMatch(UefiVarStoreBank bank, TargetValue[] targets)
    {
        UefiVarStoreGroup? group = bank.FindGroup(UefiVarStoreFormat.OpenAblGuid);
        if (group is null)
        {
            return false;
        }

        foreach (TargetValue target in targets)
        {
            UefiVarStoreVariable? variable = group.FindVariable(target.Name);
            if (variable is null || !variable.Data.AsSpan().SequenceEqual(target.Data))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] BuildBank(UefiVarStoreBank bank, TargetValue[] targets)
    {
        var groups = new List<byte[]>();
        bool foundOpenAbl = false;
        foreach (UefiVarStoreGroup group in bank.Groups)
        {
            if (group.VendorGuid == UefiVarStoreFormat.OpenAblGuid)
            {
                groups.Add(BuildOpenAblGroup(group, targets));
                foundOpenAbl = true;
            }
            else
            {
                groups.Add(group.Raw);
            }
        }

        if (!foundOpenAbl)
        {
            groups.Add(BuildOpenAblGroup(null, targets));
        }

        long usedSize = UefiVarStoreFormat.VariableHeaderSize;
        foreach (byte[] group in groups)
        {
            usedSize = checked(usedSize + group.Length);
        }

        if (usedSize > bank.Capacity)
        {
            throw new IOException(CoreLocalization.T(
                "OpenAbl.VarStoreBankCapacityInsufficient", bank.Index, usedSize, bank.Capacity));
        }

        byte[] storage = new byte[bank.Capacity];
        Buffer.BlockCopy(bank.OriginalVariableStorage, 0, storage, 0, UefiVarStoreFormat.VariableHeaderSize);
        WriteU32(storage, 8, (uint)usedSize);
        int offset = UefiVarStoreFormat.VariableHeaderSize;
        foreach (byte[] group in groups)
        {
            Buffer.BlockCopy(group, 0, storage, offset, group.Length);
            offset += group.Length;
        }

        return storage;
    }

    private static byte[] BuildOpenAblGroup(UefiVarStoreGroup? existing, TargetValue[] targets)
    {
        var records = new List<byte[]>();
        var written = new HashSet<string>(StringComparer.Ordinal);
        if (existing is not null)
        {
            foreach (UefiVarStoreVariable variable in existing.Variables)
            {
                TargetValue? target = FindTarget(targets, variable.Name);
                if (target is null)
                {
                    records.Add(variable.Raw);
                }
                else
                {
                    records.Add(SerializeVariable(variable, target));
                    written.Add(target.Name);
                }
            }
        }

        foreach (TargetValue target in targets)
        {
            if (written.Add(target.Name))
            {
                records.Add(SerializeVariable(null, target));
            }
        }

        long groupSize = UefiVarStoreFormat.GroupHeaderSize;
        foreach (byte[] record in records)
        {
            groupSize = checked(groupSize + record.Length);
        }

        UefiVarStoreFormat.Require(groupSize <= int.MaxValue,
            CoreLocalization.T("OpenAbl.VarStoreNewGroupTooLarge"));
        byte[] group = new byte[(int)groupSize];
        WriteU32(group, 0, (uint)groupSize);
        byte[] guidBytes = UefiVarStoreFormat.OpenAblGuid.ToByteArray();
        Buffer.BlockCopy(guidBytes, 0, group, 4, guidBytes.Length);
        int offset = UefiVarStoreFormat.GroupHeaderSize;
        foreach (byte[] record in records)
        {
            Buffer.BlockCopy(record, 0, group, offset, record.Length);
            offset += record.Length;
        }

        return group;
    }

    private static TargetValue? FindTarget(TargetValue[] targets, string name)
    {
        foreach (TargetValue target in targets)
        {
            if (string.Equals(target.Name, name, StringComparison.Ordinal))
            {
                return target;
            }
        }

        return null;
    }

    private static byte[] SerializeVariable(UefiVarStoreVariable? existing, TargetValue target)
    {
        byte[] nameBytes = existing?.NameBytes ?? Encoding.Unicode.GetBytes(target.Name + "\0");
        byte[] data = target.Data;
        int recordSize = checked((int)(20L + UefiVarStoreFormat.Align4(nameBytes.Length) +
            UefiVarStoreFormat.Align4(data.Length)));
        int dataOffset = checked((int)UefiVarStoreFormat.Align4(18L + nameBytes.Length));
        UefiVarStoreFormat.Require(nameBytes.Length <= ushort.MaxValue && dataOffset + data.Length <= recordSize,
            CoreLocalization.T("OpenAbl.VarStoreVariableEncodingInvalid", target.Name));

        byte[] record = new byte[recordSize];
        WriteU32(record, 0, (uint)recordSize);
        if (existing is not null)
        {
            Buffer.BlockCopy(existing.Opaque, 0, record, 4, existing.Opaque.Length);
        }

        WriteU32(record, 12, (uint)data.Length);
        WriteU16(record, 16, (ushort)nameBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, record, 18, nameBytes.Length);
        Buffer.BlockCopy(data, 0, record, dataOffset, data.Length);
        return record;
    }

    private static void SealBank(byte[] output, UefiVarStoreBank bank)
    {
        int usedSize = checked((int)UefiVarStoreFormat.ReadU32(output, bank.VariableOffset + 8));
        uint variableCrc = Crc32IEEE.Compute(output.AsSpan(bank.VariableOffset, usedSize));
        SealDescriptor(output, bank.FirstDescriptorOffset, variableCrc);
        SealDescriptor(output, bank.LastDescriptorOffset, variableCrc);
    }

    private static void SealDescriptor(byte[] output, int descriptorOffset, uint variableCrc)
    {
        WriteU32(output, descriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset, variableCrc);
        uint descriptorCrc = Crc32IEEE.Compute(
            output.AsSpan(descriptorOffset, UefiVarStoreFormat.DescriptorCrcInputSize));
        WriteU32(output, descriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset, descriptorCrc);
    }

    private static void VerifyRewrite(
        byte[] original,
        byte[] output,
        UefiVarStoreImage before,
        UefiVarStoreImage after,
        bool[] changed,
        TargetValue[] targets,
        OpenAblTargetSettings expected)
    {
        UefiVarStoreFormat.Require(after.Banks.Count == before.Banks.Count,
            CoreLocalization.T("OpenAbl.VarStoreBankCountChanged"));
        VerifyContainerBytes(original, output, before, changed);

        for (int index = 0; index < before.Banks.Count; index++)
        {
            UefiVarStoreBank oldBank = before.Banks[index];
            UefiVarStoreBank newBank = after.Banks[index];
            UefiVarStoreFormat.Require(
                oldBank.FirstDescriptorOffset == newBank.FirstDescriptorOffset &&
                oldBank.VariableOffset == newBank.VariableOffset &&
                oldBank.LastDescriptorOffset == newBank.LastDescriptorOffset &&
                oldBank.Capacity == newBank.Capacity,
                CoreLocalization.T("OpenAbl.VarStoreBankLayoutChanged", index));

            OpenAblTargetSettings actual = DecodeTarget(newBank);
            UefiVarStoreFormat.Require(actual == expected,
                CoreLocalization.T("OpenAbl.VarStoreTargetReadbackMismatch", index));

            List<UefiVarStoreVariable> oldVariables = NonTargetVariables(oldBank, targets);
            List<UefiVarStoreVariable> newVariables = NonTargetVariables(newBank, targets);
            UefiVarStoreFormat.Require(oldVariables.Count == newVariables.Count,
                CoreLocalization.T("OpenAbl.VarStoreNonTargetCountChanged", index));
            for (int variableIndex = 0; variableIndex < oldVariables.Count; variableIndex++)
            {
                UefiVarStoreVariable oldVariable = oldVariables[variableIndex];
                UefiVarStoreVariable newVariable = newVariables[variableIndex];
                UefiVarStoreFormat.Require(
                    oldVariable.VendorGuid == newVariable.VendorGuid &&
                    string.Equals(oldVariable.Name, newVariable.Name, StringComparison.Ordinal) &&
                    oldVariable.Raw.AsSpan().SequenceEqual(newVariable.Raw),
                    CoreLocalization.T("OpenAbl.VarStoreNonTargetChanged",
                        index, oldVariable.VendorGuid, oldVariable.Name));
            }

            UefiVarStoreGroup? oldGroup = oldBank.FindGroup(UefiVarStoreFormat.OpenAblGuid);
            UefiVarStoreGroup? newGroup = newBank.FindGroup(UefiVarStoreFormat.OpenAblGuid);
            UefiVarStoreFormat.Require(newGroup is not null,
                CoreLocalization.T("OpenAbl.VarStoreGroupMissingAfterRewrite", index));
            foreach (TargetValue target in targets)
            {
                UefiVarStoreVariable? oldVariable = oldGroup?.FindVariable(target.Name);
                UefiVarStoreVariable? newVariable = newGroup!.FindVariable(target.Name);
                UefiVarStoreFormat.Require(newVariable is not null, CoreLocalization.T(
                    "OpenAbl.VarStoreTargetVariableMissingAfterRewrite", index, target.Name));
                if (oldVariable is null)
                {
                    bool opaqueIsZero = true;
                    foreach (byte value in newVariable!.Opaque)
                    {
                        opaqueIsZero &= value == 0;
                    }

                    UefiVarStoreFormat.Require(opaqueIsZero, CoreLocalization.T(
                        "OpenAbl.VarStoreNewTargetOpaqueNotZero", index, target.Name));
                    continue;
                }

                UefiVarStoreFormat.Require(
                    oldVariable.Opaque.AsSpan().SequenceEqual(newVariable!.Opaque) &&
                    oldVariable.NameBytes.AsSpan().SequenceEqual(newVariable.NameBytes),
                    CoreLocalization.T("OpenAbl.VarStoreExistingTargetMetadataChanged", index, target.Name));
            }
        }
    }

    private static List<UefiVarStoreVariable> NonTargetVariables(UefiVarStoreBank bank, TargetValue[] targets)
    {
        var result = new List<UefiVarStoreVariable>();
        foreach (UefiVarStoreGroup group in bank.Groups)
        {
            foreach (UefiVarStoreVariable variable in group.Variables)
            {
                if (group.VendorGuid != UefiVarStoreFormat.OpenAblGuid || FindTarget(targets, variable.Name) is null)
                {
                    result.Add(variable);
                }
            }
        }

        return result;
    }

    private static void VerifyContainerBytes(
        byte[] original, byte[] output, UefiVarStoreImage before, bool[] changed)
    {
        UefiVarStoreFormat.Require(original.Length == output.Length,
            CoreLocalization.T("OpenAbl.VarStoreImageLengthChanged"));
        var writable = new bool[original.Length];
        for (int index = 0; index < before.Banks.Count; index++)
        {
            if (!changed[index])
            {
                continue;
            }

            UefiVarStoreBank bank = before.Banks[index];
            MarkWritable(writable, bank.VariableOffset, bank.Capacity);
            MarkWritable(writable,
                bank.FirstDescriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset, 4);
            MarkWritable(writable,
                bank.FirstDescriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset, 4);
            MarkWritable(writable,
                bank.LastDescriptorOffset + UefiVarStoreFormat.DescriptorVarCrcOffset, 4);
            MarkWritable(writable,
                bank.LastDescriptorOffset + UefiVarStoreFormat.DescriptorCrcOffset, 4);
        }

        for (int index = 0; index < original.Length; index++)
        {
            if (!writable[index] && original[index] != output[index])
            {
                throw new InvalidDataException(CoreLocalization.T("OpenAbl.VarStoreUnauthorizedOffsetChanged", index));
            }
        }
    }

    private static void MarkWritable(bool[] writable, int offset, int count)
    {
        for (int index = offset; index < offset + count; index++)
        {
            writable[index] = true;
        }
    }

    private static void WriteU16(byte[] bytes, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), value);

    private static void WriteU32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

    private sealed record TargetValue(string Name, byte[] Data);
}
