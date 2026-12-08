using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.OpenAbl;

internal sealed record DtbInspection(string Model, ushort Rotation);

/// <summary>
/// Strict FDT v17 reader with the model/panel-rotation semantics of OpenABL's Core/DeviceTree.c
/// DtInspect. Unlike DtInspect, all reads are also constrained by the declared structure and
/// strings blocks, and every decoded string must be well-formed UTF-8.
/// </summary>
internal static class DtbInspector
{
    internal const ushort NoPanelRotation = 0xFFFF;

    private const int HeaderBytes = 40;
    private const uint FdtMagic = 0xD00DFEED;
    private const uint FdtBeginNode = 0x00000001;
    private const uint FdtEndNode = 0x00000002;
    private const uint FdtProp = 0x00000003;
    private const uint FdtNop = 0x00000004;
    private const uint FdtEnd = 0x00000009;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    internal static DtbInspection Inspect(ReadOnlySpan<byte> blob, string expectedModel)
    {
        ArgumentNullException.ThrowIfNull(expectedModel);
        FdtLayout layout = ReadLayout(blob);
        ValidateReserveMap(blob, layout);

        var panelStack = new List<bool>();
        string? model = null;
        bool hasModel = false;
        bool hasRotation = false;
        ulong rotation = 0;
        bool rootSeen = false;
        bool rootEnded = false;
        int at = layout.StructOffset;

        while (true)
        {
            uint token = ReadToken(blob, at, layout.StructEnd);
            at += 4;

            switch (token)
            {
                case FdtBeginNode:
                {
                    if (rootEnded)
                    {
                        throw Bad("a node begins after the root node has ended");
                    }

                    string name = ReadUtf8CString(
                        blob, at, layout.StructEnd, "node name", out int nameBytes);
                    at = Align4(at + nameBytes + 1, layout.StructEnd, "node name");

                    if (panelStack.Count == 0)
                    {
                        if (rootSeen || name.Length != 0)
                        {
                            throw Bad("the first and only outermost node must be the unnamed root");
                        }

                        rootSeen = true;
                    }
                    else if (name.Length == 0)
                    {
                        throw Bad("a non-root node has an empty name");
                    }

                    panelStack.Add(name.StartsWith("panel", StringComparison.Ordinal));
                    break;
                }

                case FdtEndNode:
                    if (panelStack.Count == 0)
                    {
                        throw Bad("FDT_END_NODE has no matching FDT_BEGIN_NODE");
                    }

                    panelStack.RemoveAt(panelStack.Count - 1);
                    if (panelStack.Count == 0)
                    {
                        rootEnded = true;
                    }

                    break;

                case FdtProp:
                {
                    if (panelStack.Count == 0 || layout.StructEnd - at < 8)
                    {
                        throw Bad("FDT_PROP is outside a node or has a truncated header");
                    }

                    uint length = ReadBe32(blob, at);
                    uint nameOffset = ReadBe32(blob, at + 4);
                    int valueOffset = at + 8;
                    int valueEnd = CheckedEnd(
                        valueOffset, length, layout.StructEnd, "property value");

                    if (nameOffset >= (uint)layout.StringsSize)
                    {
                        throw Bad($"property name offset {nameOffset} is outside the strings block");
                    }

                    string name = ReadUtf8CString(
                        blob,
                        layout.StringsOffset + (int)nameOffset,
                        layout.StringsEnd,
                        "property name",
                        out _);
                    if (name.Length == 0)
                    {
                        throw Bad("a property has an empty name");
                    }

                    ReadOnlySpan<byte> value = blob.Slice(valueOffset, (int)length);
                    if (panelStack.Count == 1 && name == "model" && !hasModel)
                    {
                        // A DT model is exactly one NUL-terminated UTF-8 string. In particular,
                        // an expected prefix followed by another string is not a model match.
                        model = DecodeModel(value);
                        hasModel = true;
                    }
                    else if (!hasRotation && name == "rotation" &&
                             panelStack.Count > 0 && panelStack[^1])
                    {
                        // DtInspect ignores unsupported widths without claiming the rotation.
                        // A supported-width value claims it even when its angle is later rejected.
                        if (length == 4)
                        {
                            rotation = BinaryPrimitives.ReadUInt32BigEndian(value);
                            hasRotation = true;
                        }
                        else if (length == 8)
                        {
                            rotation = BinaryPrimitives.ReadUInt64BigEndian(value);
                            hasRotation = true;
                        }
                    }

                    at = Align4(valueEnd, layout.StructEnd, "property value");
                    break;
                }

                case FdtNop:
                    break;

                case FdtEnd:
                    if (!rootSeen || !rootEnded || panelStack.Count != 0)
                    {
                        throw Bad("FDT_END occurs before the single root node has ended");
                    }

                    if (at != layout.StructEnd)
                    {
                        throw Bad("bytes follow FDT_END inside the declared structure block");
                    }

                    if (!hasModel)
                    {
                        throw Bad("the root node has no model property");
                    }

                    if (!string.Equals(model, expectedModel, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"DTB root model '{model}' does not exactly match '{expectedModel}'.");
                    }

                    ushort normalizedRotation = NoPanelRotation;
                    if (hasRotation && rotation % 90 == 0)
                    {
                        normalizedRotation = (ushort)(rotation % 360);
                    }

                    return new DtbInspection(model!, normalizedRotation);

                default:
                    throw Bad($"unknown FDT token 0x{token:X8} at structure offset {at - 4}");
            }
        }
    }

    private static FdtLayout ReadLayout(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < HeaderBytes)
        {
            throw Bad($"the header is truncated ({blob.Length} bytes)");
        }

        if (ReadBe32(blob, 0) != FdtMagic)
        {
            throw Bad("bad FDT magic");
        }

        uint totalSizeWord = ReadBe32(blob, 4);
        if (totalSizeWord < HeaderBytes || totalSizeWord > (uint)blob.Length)
        {
            throw Bad($"totalsize {totalSizeWord} is outside the {blob.Length}-byte input");
        }

        int totalSize = (int)totalSizeWord;
        uint version = ReadBe32(blob, 20);
        uint lastCompatibleVersion = ReadBe32(blob, 24);
        if (version != 17 || lastCompatibleVersion != 16)
        {
            throw Bad(
                $"only canonical FDT v17 is accepted (version={version}, " +
                $"last_comp_version={lastCompatibleVersion})");
        }

        int structOffset = CheckedOffset(ReadBe32(blob, 8), totalSize, "off_dt_struct");
        int stringsOffset = CheckedOffset(ReadBe32(blob, 12), totalSize, "off_dt_strings");
        int reserveOffset = CheckedOffset(ReadBe32(blob, 16), totalSize, "off_mem_rsvmap");
        int structEnd = CheckedEnd(
            structOffset, ReadBe32(blob, 36), totalSize, "structure block");
        int stringsEnd = CheckedEnd(
            stringsOffset, ReadBe32(blob, 32), totalSize, "strings block");

        if (reserveOffset < HeaderBytes || structOffset < HeaderBytes || stringsOffset < HeaderBytes)
        {
            throw Bad("a declared block overlaps the FDT header");
        }

        if ((reserveOffset & 7) != 0 || (structOffset & 3) != 0)
        {
            throw Bad("off_mem_rsvmap/off_dt_struct do not satisfy their 8/4-byte alignment");
        }

        if (reserveOffset > structOffset || structEnd > stringsOffset)
        {
            throw Bad("the reserve map, structure block and strings block are not in FDT order");
        }

        return new FdtLayout(
            totalSize,
            structOffset,
            structEnd - structOffset,
            stringsOffset,
            stringsEnd - stringsOffset,
            reserveOffset);
    }

    private static void ValidateReserveMap(ReadOnlySpan<byte> blob, FdtLayout layout)
    {
        int at = layout.ReserveOffset;
        while (true)
        {
            if (layout.StructOffset - at < 16)
            {
                throw Bad("the memory reserve map has no complete zero terminator");
            }

            ulong address = BinaryPrimitives.ReadUInt64BigEndian(blob.Slice(at, 8));
            ulong size = BinaryPrimitives.ReadUInt64BigEndian(blob.Slice(at + 8, 8));
            at += 16;
            if (address == 0 && size == 0)
            {
                return;
            }
        }
    }

    private static string DecodeModel(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty || value[^1] != 0 || value.IndexOf((byte)0) != value.Length - 1)
        {
            throw Bad("root model is not exactly one NUL-terminated string");
        }

        return DecodeUtf8(value[..^1], "root model");
    }

    private static string ReadUtf8CString(
        ReadOnlySpan<byte> blob,
        int start,
        int limit,
        string description,
        out int byteLength)
    {
        if (start < 0 || start > limit || limit > blob.Length)
        {
            throw Bad($"{description} starts outside its declared block");
        }

        ReadOnlySpan<byte> remaining = blob.Slice(start, limit - start);
        int terminator = remaining.IndexOf((byte)0);
        if (terminator < 0)
        {
            throw Bad($"{description} has no NUL terminator in its declared block");
        }

        byteLength = terminator;
        return DecodeUtf8(remaining[..terminator], description);
    }

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes, string description)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"DTB {description} is not valid UTF-8.", exception);
        }
    }

    private static uint ReadToken(ReadOnlySpan<byte> blob, int offset, int structEnd)
    {
        if (offset < 0 || offset > structEnd || structEnd - offset < 4)
        {
            throw Bad("the structure block ends before a complete FDT token");
        }

        return ReadBe32(blob, offset);
    }

    private static uint ReadBe32(ReadOnlySpan<byte> blob, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(blob.Slice(offset, 4));

    private static int CheckedOffset(uint offset, int limit, string description)
    {
        if (offset > (uint)limit)
        {
            throw Bad($"{description}={offset} exceeds totalsize {limit}");
        }

        return (int)offset;
    }

    private static int CheckedEnd(int offset, uint length, int limit, string description)
    {
        if (offset < 0 || offset > limit || length > (uint)(limit - offset))
        {
            throw Bad($"{description} exceeds its declared boundary");
        }

        return offset + (int)length;
    }

    private static int Align4(int end, int limit, string description)
    {
        long aligned = ((long)end + 3) & ~3L;
        if (aligned > limit)
        {
            throw Bad($"{description} alignment padding exceeds its declared boundary");
        }

        return (int)aligned;
    }

    private static InvalidDataException Bad(string detail) =>
        new($"Invalid DTB: {detail}.");

    private readonly record struct FdtLayout(
        int TotalSize,
        int StructOffset,
        int StructSize,
        int StringsOffset,
        int StringsSize,
        int ReserveOffset)
    {
        internal int StructEnd => StructOffset + StructSize;
        internal int StringsEnd => StringsOffset + StringsSize;
    }
}
