using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.Gpt;

/// <summary>One entry of a GPT being synthesized.</summary>
public sealed record GptPartitionSpec(
    int Number,
    string Name,
    string TypeGuid,
    Guid PartUuid,
    long StartSector,
    long SectorCount,
    ulong Attributes = 0);

/// <summary>
/// Synthesizes primary and backup GPT fragments for a whole-table rewrite.
/// <para>
/// The layout mirrors what the upstream Armada installer writes through sfdisk: the disk GUID, the
/// usable range and the entry count of the existing table are preserved, kept partitions are
/// re-emitted verbatim, and new partitions are appended with caller-chosen UUIDs and zero
/// attributes. The fragments are anchored like the rescue captures: the primary fragment starts at
/// LBA 0 (protective MBR, header, entry array) and the backup fragment ends at the last LBA, so
/// <see cref="OriginalGptImporter.Parse"/> accepts them unchanged.
/// </para>
/// </summary>
public static class GptBuilder
{
    private const int EntrySize = 128;
    private const uint SupportedRevision = 0x0001_0000u;
    private const long MaximumEntryCount = 1024;

    /// <summary>
    /// Builds both fragments. Throws <see cref="ArgumentException"/> for unusable geometry and
    /// <see cref="InvalidDataException"/> for an inconsistent partition list (duplicate numbers,
    /// overlap, partitions outside the usable range, entry arrays that do not fit the reserved area).
    /// </summary>
    public static (byte[] PrimaryFragment, byte[] BackupFragment) Build(
        int sectorSize,
        long totalSectors,
        Guid diskGuid,
        long firstUsableSector,
        long lastUsableSector,
        int entryCount,
        IReadOnlyList<GptPartitionSpec> partitions)
    {
        if (sectorSize != 512 && sectorSize != 4096)
        {
            throw new ArgumentException("The GPT sector size must be 512 or 4096 bytes.", nameof(sectorSize));
        }

        if (totalSectors < 4)
        {
            throw new ArgumentException("The LUN is too small for a GPT.", nameof(totalSectors));
        }

        if (entryCount < 1 || entryCount > MaximumEntryCount)
        {
            throw new ArgumentException($"The GPT entry count {entryCount} is out of range.", nameof(entryCount));
        }

        if (firstUsableSector < 2 || lastUsableSector > totalSectors - 2 || firstUsableSector > lastUsableSector)
        {
            throw new ArgumentException(
                $"The usable range {firstUsableSector}..{lastUsableSector} is inconsistent with a " +
                $"{totalSectors}-sector LUN.", nameof(firstUsableSector));
        }

        int entryArraySectors = checked((int)((entryCount * EntrySize + sectorSize - 1) / sectorSize));
        long lastLba = totalSectors - 1;

        // The primary entry array spans LBA 2..(1+arraySectors); it must end before the usable range.
        if (firstUsableSector < 2 + entryArraySectors)
        {
            throw new ArgumentException(
                $"The usable range starts at LBA {firstUsableSector}, but the {entryArraySectors}-sector " +
                "primary entry array needs LBA 2.." + (1 + entryArraySectors) + ".",
                nameof(firstUsableSector));
        }

        // The backup entry array spans (lastLba-arraySectors)..(lastLba-1) and must sit after the
        // usable range, exactly like the tables the rescue captures produced.
        if (lastLba - entryArraySectors <= lastUsableSector)
        {
            throw new ArgumentException(
                $"The {entryArraySectors}-sector backup entry array does not fit between the usable " +
                $"range end (LBA {lastUsableSector}) and the backup header (LBA {lastLba}).",
                nameof(lastUsableSector));
        }

        ValidatePartitions(partitions, entryCount, firstUsableSector, lastUsableSector);

        // Primary fragment: LBA0 (protective MBR) + LBA1 (header) + entry array, starting at LBA 0.
        int primaryLength = checked((2 + entryArraySectors) * sectorSize);
        byte[] primary = new byte[primaryLength];
        WriteProtectiveMbr(primary, totalSectors);

        int primaryArrayOffset = 2 * sectorSize;
        WriteArray(primary, primaryArrayOffset, entryCount, partitions);
        WriteHeader(
            primary,
            headerOffset: sectorSize,
            entryArrayLba: 2,
            entryArrayRelativeOffset: primaryArrayOffset,
            sectorSize,
            diskGuid,
            firstUsableSector,
            lastUsableSector,
            entryCount,
            currentLba: 1,
            alternateLba: lastLba);

        // Backup fragment: entry array + backup header, ending exactly at the last LBA.
        int backupLength = checked((entryArraySectors + 1) * sectorSize);
        long backupOriginLba = totalSectors - backupLength / sectorSize;
        byte[] backup = new byte[backupLength];

        int backupArrayOffset = checked((int)((lastLba - entryArraySectors - backupOriginLba) * sectorSize));
        int backupHeaderOffset = checked((int)((lastLba - backupOriginLba) * sectorSize));
        WriteArray(backup, backupArrayOffset, entryCount, partitions);
        WriteHeader(
            backup,
            backupHeaderOffset,
            entryArrayLba: lastLba - entryArraySectors,
            entryArrayRelativeOffset: backupArrayOffset,
            sectorSize,
            diskGuid,
            firstUsableSector,
            lastUsableSector,
            entryCount,
            currentLba: lastLba,
            alternateLba: 1);

        return (primary, backup);
    }

    private static void ValidatePartitions(
        IReadOnlyList<GptPartitionSpec> partitions,
        int entryCount,
        long firstUsableSector,
        long lastUsableSector)
    {
        var seen = new Dictionary<int, GptPartitionSpec>();
        foreach (GptPartitionSpec partition in partitions)
        {
            if (partition.Number < 1 || partition.Number > entryCount)
            {
                throw new InvalidDataException(
                    $"Partition number {partition.Number} is outside 1..{entryCount}.");
            }

            if (seen.ContainsKey(partition.Number))
            {
                throw new InvalidDataException($"Duplicate partition number {partition.Number}.");
            }

            if (partition.SectorCount <= 0 ||
                partition.StartSector < firstUsableSector ||
                partition.StartSector + partition.SectorCount - 1 > lastUsableSector)
            {
                throw new InvalidDataException(
                    $"Partition {partition.Number} ({partition.Name}) spans {partition.StartSector}.." +
                    $"{partition.StartSector + Math.Max(partition.SectorCount, 0) - 1}, outside the usable range.");
            }

            seen[partition.Number] = partition;
        }

        foreach (GptPartitionSpec partition in partitions)
        {
            foreach (GptPartitionSpec other in partitions)
            {
                if (other.Number <= partition.Number)
                {
                    continue;
                }

                bool overlaps = partition.StartSector <= other.StartSector + other.SectorCount - 1 &&
                    other.StartSector <= partition.StartSector + partition.SectorCount - 1;
                if (overlaps)
                {
                    throw new InvalidDataException(
                        $"Partitions {partition.Number} ({partition.Name}) and {other.Number} " +
                        $"({other.Name}) overlap.");
                }
            }
        }
    }

    private static void WriteProtectiveMbr(byte[] primary, long totalSectors)
    {
        // Partition 1: type 0xEE (GPT protective), starting at LBA 1, covering as much as a 32-bit
        // MBR entry can describe. Everything else stays zero; the boot signature closes the sector.
        primary[446 + 4] = 0xEE;
        BinaryPrimitives.WriteUInt32LittleEndian(primary.AsSpan(446 + 8), 1);
        uint mbrSize = totalSectors - 1 > uint.MaxValue ? uint.MaxValue : (uint)(totalSectors - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(primary.AsSpan(446 + 12), mbrSize);
        primary[510] = 0x55;
        primary[511] = 0xAA;
    }

    private static void WriteArray(
        byte[] fragment,
        int arrayOffset,
        int entryCount,
        IReadOnlyList<GptPartitionSpec> partitions)
    {
        Span<byte> array = fragment.AsSpan(arrayOffset, entryCount * EntrySize);
        array.Clear();

        foreach (GptPartitionSpec partition in partitions)
        {
            WriteEntry(array.Slice((partition.Number - 1) * EntrySize, EntrySize), partition);
        }
    }

    private static void WriteHeader(
        byte[] fragment,
        int headerOffset,
        long entryArrayLba,
        int entryArrayRelativeOffset,
        int sectorSize,
        Guid diskGuid,
        long firstUsableSector,
        long lastUsableSector,
        int entryCount,
        long currentLba,
        long alternateLba)
    {
        Span<byte> header = fragment.AsSpan(headerOffset, 92);
        header.Clear();

        Encoding.ASCII.GetBytes("EFI PART").CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), SupportedRevision);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12), 92); // header size
        // CRC field (offset 16) is written after the array CRC below.
        // Reserved (offset 20) stays zero.
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(24), currentLba);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(32), alternateLba);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(40), firstUsableSector);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(48), lastUsableSector);
        diskGuid.ToByteArray().CopyTo(header.Slice(56));
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(72), entryArrayLba);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80), (uint)entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(84), EntrySize);

        uint arrayCrc = Crc32(fragment.AsSpan(entryArrayRelativeOffset, entryCount * EntrySize));
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(88), arrayCrc);

        // Header CRC covers the first 92 bytes with the CRC field itself zeroed.
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16), 0);
        uint headerCrc = Crc32(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16), headerCrc);
    }

    private static void WriteEntry(Span<byte> entry, GptPartitionSpec partition)
    {
        ParseGuidExact(partition.TypeGuid).ToByteArray().CopyTo(entry);
        partition.PartUuid.ToByteArray().CopyTo(entry.Slice(16));
        BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(32), partition.StartSector);
        BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(40), partition.StartSector + partition.SectorCount - 1);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48), partition.Attributes);

        // UTF-16LE name field, 36 UTF-16 code units (72 bytes), truncated on overflow.
        byte[] nameBytes = Encoding.Unicode.GetBytes(partition.Name);
        int copy = Math.Min(nameBytes.Length, 72);
        if (copy < nameBytes.Length)
        {
            // Truncate on a char boundary: drop any trailing partial surrogate pair.
            copy &= ~1;
        }

        nameBytes.AsSpan(0, copy).CopyTo(entry.Slice(56));
    }

    private static Guid ParseGuidExact(string text)
    {
        if (!Guid.TryParseExact(text, "D", out Guid guid))
        {
            throw new InvalidDataException($"'{text}' is not a canonical GUID.");
        }

        return guid;
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        // IEEE CRC-32 (reflected, poly 0xEDB88320), the GPT checksum algorithm.
        uint[] table = Crc32Table();
        uint crc = 0xFFFF_FFFF;
        foreach (byte value in data)
        {
            crc = table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFF_FFFF;
    }

    private static uint[]? _crc32Table;

    private static uint[] Crc32Table()
    {
        if (_crc32Table is not null)
        {
            return _crc32Table;
        }

        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[index] = value;
        }

        return _crc32Table = table;
    }
}
