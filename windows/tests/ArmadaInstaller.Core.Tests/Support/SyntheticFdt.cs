using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace ArmadaInstaller.Core.Tests.Support;

/// <summary>Token-level FDT v17 writer used only to create synthetic OpenABL test inputs.</summary>
internal sealed class SyntheticFdt
{
    private const uint BeginNodeToken = 1;
    private const uint EndNodeToken = 2;
    private const uint PropertyToken = 3;
    private const uint EndToken = 9;

    private readonly List<byte> _structure = new();
    private readonly List<byte> _strings = new();
    private readonly Dictionary<string, uint> _stringOffsets = new(StringComparer.Ordinal);
    private int _depth;

    internal static SyntheticFdt Root(string model) =>
        RootWithoutModel().StringProperty("model", model);

    internal static SyntheticFdt RootWithoutModel() => new SyntheticFdt().BeginNode(string.Empty);

    internal SyntheticFdt BeginNode(string name)
    {
        WriteToken(BeginNodeToken);
        byte[] bytes = CString(name);
        _structure.AddRange(bytes);
        PadStructure();
        _depth++;
        return this;
    }

    internal SyntheticFdt EndNode()
    {
        if (_depth == 0)
        {
            throw new InvalidOperationException("No synthetic node is open.");
        }

        WriteToken(EndNodeToken);
        _depth--;
        return this;
    }

    internal SyntheticFdt StringProperty(string name, string value) =>
        Property(name, CString(value));

    internal SyntheticFdt Property(string name, uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return Property(name, bytes);
    }

    internal SyntheticFdt Property(string name, ulong value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return Property(name, bytes);
    }

    internal SyntheticFdt Property(string name, byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_depth == 0)
        {
            throw new InvalidOperationException("A synthetic property must be inside a node.");
        }

        if (!_stringOffsets.TryGetValue(name, out uint nameOffset))
        {
            nameOffset = (uint)_strings.Count;
            _stringOffsets.Add(name, nameOffset);
            _strings.AddRange(CString(name));
        }

        WriteToken(PropertyToken);
        WriteUInt32((uint)value.Length);
        WriteUInt32(nameOffset);
        _structure.AddRange(value);
        PadStructure();
        return this;
    }

    internal SyntheticFdt RawToken(uint token)
    {
        WriteToken(token);
        return this;
    }

    internal byte[] Build()
    {
        if (_depth != 0)
        {
            throw new InvalidOperationException("All synthetic nodes must be closed.");
        }

        WriteToken(EndToken);

        const int reserveOffset = 40;
        const int structOffset = 56; // 40-byte header plus one zero reserve-map terminator.
        int stringsOffset = structOffset + _structure.Count;
        int totalSize = stringsOffset + _strings.Count;
        byte[] blob = new byte[totalSize];

        WriteBe32(blob, 0, 0xD00DFEED);
        WriteBe32(blob, 4, (uint)totalSize);
        WriteBe32(blob, 8, structOffset);
        WriteBe32(blob, 12, (uint)stringsOffset);
        WriteBe32(blob, 16, reserveOffset);
        WriteBe32(blob, 20, 17);
        WriteBe32(blob, 24, 16);
        WriteBe32(blob, 28, 0);
        WriteBe32(blob, 32, (uint)_strings.Count);
        WriteBe32(blob, 36, (uint)_structure.Count);

        _structure.ToArray().CopyTo(blob, structOffset);
        _strings.ToArray().CopyTo(blob, stringsOffset);
        return blob;
    }

    private void WriteToken(uint token) => WriteUInt32(token);

    private void WriteUInt32(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        _structure.AddRange(bytes);
    }

    private void PadStructure()
    {
        while ((_structure.Count & 3) != 0)
        {
            _structure.Add(0);
        }
    }

    private static byte[] CString(string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(value);
        byte[] terminated = new byte[text.Length + 1];
        text.CopyTo(terminated, 0);
        return terminated;
    }

    private static void WriteBe32(byte[] blob, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(offset, 4), value);
}
