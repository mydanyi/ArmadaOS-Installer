using System.Buffers.Binary;
using System.Text;

namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>The settings consumed by OpenABL v1.2 from the final 4 KiB of misc.</summary>
public sealed record OpenAblMiscTarget(
    string DeviceModel,
    ushort DeviceModelRotation,
    string DeviceModelRotationFor,
    string MenuLanguage,
    byte BootMode);

/// <summary>
/// Offline implementation of OpenABL v1.2 Core/SettingsStore. The store is exactly 4096 bytes:
/// an OABLVARS header, packed name/value records and an IEEE CRC-32 over bytes 16..4095. The input
/// array is never modified. Valid non-target entries are retained; blank, damaged or foreign stores
/// follow the upstream SettingsStoreOpen replacement rules before the requested settings are written.
/// </summary>
public static class OpenAblSettingsStore
{
    public const int StoreSize = 4096;
    public const byte EnglishLanguage = 0;
    public const byte ChineseLanguage = 1;
    public const byte AndroidBootMode = 1;
    public const ushort NoModelRotation = 0xFFFF;

    private const int HeaderSize = 16;
    private const int MaximumNameLength = 64;
    private const int MaximumModelBytes = 96;
    private static readonly byte[] Magic = "OABLVARS"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding Ascii = Encoding.ASCII;

    private static readonly string[] TargetNames =
    {
        "BootMode", "DeviceModel", "DeviceModelRotationFor", "DeviceModelRotation", "MenuLanguage",
    };

    public static string LanguageSymbol(byte language) => language switch
    {
        EnglishLanguage => "En",
        ChineseLanguage => "ZhHans",
        _ => throw new ArgumentOutOfRangeException(
            nameof(language), language, CoreLocalization.T("OpenAbl.SettingsLanguageInvalid")),
    };

    /// <summary>Builds the v1.2 misc-tail store for Android, an exact DTB model and installer language.</summary>
    public static byte[] Rewrite(byte[] original, string model, byte language, ushort modelRotation)
    {
        ArgumentNullException.ThrowIfNull(original);
        RequireLength(original);
        byte[] modelBytes = EncodeModel(model);
        string languageSymbol = LanguageSymbol(language);
        if (modelRotation != NoModelRotation &&
            (modelRotation >= 360 || modelRotation % 90 != 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(modelRotation), modelRotation,
                CoreLocalization.T("OpenAbl.SettingsRotationInvalid"));
        }

        byte[] output = Open(original);
        SetIfDifferent(output, "BootMode", new[] { AndroidBootMode });
        SetIfDifferent(output, "DeviceModel", modelBytes);
        SetIfDifferent(output, "DeviceModelRotationFor", modelBytes);
        byte[] rotation = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(rotation, modelRotation);
        SetIfDifferent(output, "DeviceModelRotation", rotation);
        SetIfDifferent(
            output,
            "MenuLanguage",
            language == EnglishLanguage ? Array.Empty<byte>() : Ascii.GetBytes(languageSymbol));
        Seal(output);

        Validate(output);
        VerifyNonTargetEntries(original, output);
        OpenAblMiscTarget actual = ReadTarget(output);
        var expected = new OpenAblMiscTarget(
            model, modelRotation, model, languageSymbol, AndroidBootMode);
        if (actual != expected)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.TargetVerificationFailed"));
        }

        return output;
    }

    /// <summary>Decodes a valid version-1 store using OpenABL's defaults and dependent rotation rules.</summary>
    public static OpenAblMiscTarget ReadTarget(byte[] store)
    {
        Validate(store);
        byte bootMode = 0;
        if (TryGet(store, "BootMode", out byte[]? boot) && boot.Length == 1 && boot[0] <= 1)
        {
            bootMode = boot[0];
        }

        string model = string.Empty;
        if (TryGet(store, "DeviceModel", out byte[]? modelBytes) &&
            modelBytes.Length <= MaximumModelBytes)
        {
            try
            {
                model = StrictUtf8.GetString(modelBytes);
            }
            catch (DecoderFallbackException)
            {
                // OpenABL's FORMAT_MODEL decoder clears an invalid UTF-8 model.
                model = string.Empty;
            }
        }

        bool rotationKnown = false;
        if (model.Length != 0 && TryGet(store, "DeviceModelRotationFor", out byte[]? rotationFor))
        {
            rotationKnown = rotationFor.AsSpan().SequenceEqual(StrictUtf8.GetBytes(model));
        }

        ushort rotation = NoModelRotation;
        if (rotationKnown && TryGet(store, "DeviceModelRotation", out byte[]? rotationBytes) &&
            rotationBytes.Length == 2)
        {
            ushort word = BinaryPrimitives.ReadUInt16LittleEndian(rotationBytes);
            rotation = word == NoModelRotation || word % 90 != 0
                ? NoModelRotation
                : (ushort)(word % 360);
        }

        string language = "En";
        if (TryGet(store, "MenuLanguage", out byte[]? languageBytes))
        {
            string symbol = Ascii.GetString(languageBytes);
            if (symbol is "En" or "Es" or "Fr" or "Ru" or "Uk" or "Ja" or "ZhHans" or "Ko")
            {
                language = symbol;
            }
        }

        return new OpenAblMiscTarget(
            model,
            rotation,
            rotationKnown ? model : string.Empty,
            language,
            bootMode);
    }

    public static void Validate(byte[] store)
    {
        ArgumentNullException.ThrowIfNull(store);
        RequireLength(store);
        if (!IsSealed(store) || !LayoutValid(store) || ReadUInt16(store, 8) != 1)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.SettingsStoreInvalid"));
        }
    }

    internal static byte[] FormatEmpty()
    {
        byte[] store = new byte[StoreSize];
        Format(store);
        Seal(store);
        return store;
    }

    internal static byte[] SetEntry(byte[] original, string name, byte[] value)
    {
        Validate(original);
        byte[] output = (byte[])original.Clone();
        Set(output, name, value);
        Seal(output);
        Validate(output);
        return output;
    }

    internal static byte[] ReadEntry(byte[] store, string name)
    {
        Validate(store);
        return TryGet(store, name, out byte[] value)
            ? value
            : throw new InvalidDataException(CoreLocalization.T("OpenAbl.SettingsStoreInvalid"));
    }

    private static byte[] Open(byte[] original)
    {
        if (IsSealed(original) && LayoutValid(original) && ReadUInt16(original, 8) == 1)
        {
            return (byte[])original.Clone();
        }

        byte[]? carriedModel = null;
        if (IsSealed(original) && ReadUInt16(original, 8) != 1 && LayoutValid(original) &&
            TryGet(original, "DeviceModel", out byte[]? model) && model.Length <= MaximumModelBytes)
        {
            carriedModel = model;
        }

        byte[] output = new byte[StoreSize];
        Format(output);
        if (carriedModel is not null)
        {
            Set(output, "DeviceModel", carriedModel);
        }

        return output;
    }

    private static void RequireLength(byte[] store)
    {
        if (store.Length != StoreSize)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "OpenAbl.SettingsStoreLengthInvalid", store.Length));
        }
    }

    private static void Format(byte[] store)
    {
        Array.Clear(store);
        Magic.CopyTo(store, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(10, 2), StoreSize);
    }

    private static bool IsSealed(byte[] store) =>
        store.AsSpan(0, Magic.Length).SequenceEqual(Magic) &&
        ReadUInt16(store, 10) == StoreSize &&
        ReadUInt32(store, 12) == Crc32IEEE.Compute(store.AsSpan(HeaderSize));

    private static void Seal(byte[] store) =>
        BinaryPrimitives.WriteUInt32LittleEndian(
            store.AsSpan(12, 4), Crc32IEEE.Compute(store.AsSpan(HeaderSize)));

    private static bool LayoutValid(byte[] store)
    {
        int at = HeaderSize;
        var names = new List<byte[]>();
        while (at < StoreSize && store[at] != 0)
        {
            int nameLength = store[at];
            if (nameLength > MaximumNameLength || at + 3 + nameLength > StoreSize)
            {
                return false;
            }

            int dataLength = ReadUInt16(store, at + 1 + nameLength);
            long next = (long)at + 3 + nameLength + dataLength;
            if (next > StoreSize)
            {
                return false;
            }

            byte[] name = store.AsSpan(at + 1, nameLength).ToArray();
            if (names.Any(existing => existing.AsSpan().SequenceEqual(name)))
            {
                return false;
            }

            names.Add(name);
            at = (int)next;
        }

        return true;
    }

    private static int End(byte[] store)
    {
        int at = HeaderSize;
        while (at < StoreSize && store[at] != 0)
        {
            at += RecordSize(store, at);
        }

        return at;
    }

    private static int RecordSize(byte[] store, int at)
    {
        int nameLength = store[at];
        int dataLength = ReadUInt16(store, at + 1 + nameLength);
        return 3 + nameLength + dataLength;
    }

    private static bool TryGet(byte[] store, string name, out byte[] value) =>
        TryGet(store, Ascii.GetBytes(name), out value);

    private static bool TryGet(byte[] store, byte[] name, out byte[] value)
    {
        int at = Find(store, name);
        if (at == 0)
        {
            value = Array.Empty<byte>();
            return false;
        }

        int nameLength = store[at];
        int dataLength = ReadUInt16(store, at + 1 + nameLength);
        value = store.AsSpan(at + 3 + nameLength, dataLength).ToArray();
        return true;
    }

    private static int Find(byte[] store, byte[] name)
    {
        for (int at = HeaderSize; at < StoreSize && store[at] != 0; at += RecordSize(store, at))
        {
            int nameLength = store[at];
            if (store.AsSpan(at + 1, nameLength).SequenceEqual(name))
            {
                return at;
            }
        }

        return 0;
    }

    private static void SetIfDifferent(byte[] store, string name, byte[] value)
    {
        bool found = TryGet(store, name, out byte[] old);
        if (found == (value.Length != 0) && (!found || old.AsSpan().SequenceEqual(value)))
        {
            return;
        }

        Set(store, name, value);
    }

    private static void Set(byte[] store, string name, byte[] value)
    {
        byte[] nameBytes = Ascii.GetBytes(name);
        if (nameBytes.Length == 0 || nameBytes.Length > MaximumNameLength ||
            nameBytes.Any(value => value < 0x21 || value > 0x7E))
        {
            throw new ArgumentException(CoreLocalization.T("OpenAbl.SettingsNameInvalid"), nameof(name));
        }

        int at = Find(store, nameBytes);
        int oldLast = End(store);
        int last = oldLast;
        if (at != 0)
        {
            int oldDataLength = ReadUInt16(store, at + 1 + store[at]);
            if (value.Length != 0 && oldDataLength == value.Length)
            {
                value.CopyTo(store, at + 3 + store[at]);
                return;
            }

            last -= RecordSize(store, at);
        }

        if (value.Length != 0 && last + 3 + nameBytes.Length + value.Length > StoreSize)
        {
            throw new IOException(CoreLocalization.T("OpenAbl.SettingsStoreFull", name));
        }

        if (at != 0)
        {
            int recordSize = RecordSize(store, at);
            Array.Copy(store, at + recordSize, store, at, oldLast - at - recordSize);
        }

        Array.Clear(store, last, StoreSize - last);
        if (value.Length != 0)
        {
            store[last] = (byte)nameBytes.Length;
            nameBytes.CopyTo(store, last + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(
                store.AsSpan(last + 1 + nameBytes.Length, 2), (ushort)value.Length);
            value.CopyTo(store, last + 3 + nameBytes.Length);
        }
    }

    private static void VerifyNonTargetEntries(byte[] original, byte[] output)
    {
        if (!IsSealed(original) || !LayoutValid(original) || ReadUInt16(original, 8) != 1)
        {
            return;
        }

        for (int at = HeaderSize; at < StoreSize && original[at] != 0; at += RecordSize(original, at))
        {
            int nameLength = original[at];
            byte[] name = original.AsSpan(at + 1, nameLength).ToArray();
            if (TargetNames.Any(target => name.AsSpan().SequenceEqual(Ascii.GetBytes(target))))
            {
                continue;
            }

            byte[] expected = original.AsSpan(
                at + 3 + nameLength, ReadUInt16(original, at + 1 + nameLength)).ToArray();
            if (!TryGet(output, name, out byte[]? actual) || !actual.AsSpan().SequenceEqual(expected))
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "OpenAbl.SettingsNonTargetChanged", Convert.ToHexString(name)));
            }
        }
    }

    private static byte[] EncodeModel(string model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            byte[] bytes = StrictUtf8.GetBytes(model);
            if (bytes.Length == 0 || bytes.Length > MaximumModelBytes || model.Contains('\0'))
            {
                throw new ArgumentException(CoreLocalization.T("OpenAbl.SettingsModelInvalid"), nameof(model));
            }

            return bytes;
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException(
                CoreLocalization.T("OpenAbl.SettingsModelInvalid"), nameof(model), exception);
        }
    }

    private static ushort ReadUInt16(byte[] store, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(store.AsSpan(offset, 2));

    private static uint ReadUInt32(byte[] store, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(store.AsSpan(offset, 4));
}
