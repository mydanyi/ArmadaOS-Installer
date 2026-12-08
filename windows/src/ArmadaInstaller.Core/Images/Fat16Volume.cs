// FAT16 volume reader/rebuilder for the Armada Windows installer.
//
// The installer snapshots the original 501 MiB FAT16 ESP and rebuilds it as a 512 MiB ESP on the
// target device. Sector size may be 512 or 4096 bytes, cluster size is fixed at 16 KiB and the
// volume label is ARMADA. Reading lives in Fat16Volume, formatting/writing in Fat16Format; both
// share the internal byte-level Fat16Image view defined at the bottom of this file.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.Images;

/// <summary>
/// One decoded FAT16 directory entry. <see cref="ShortName"/> is always the 8.3 name in display
/// form ("KERNEL.TXT"); <see cref="LongName"/> is the VFAT long name when the entry carries a
/// valid LFN sequence, otherwise the empty string. Directory entries carry their children already
/// expanded; file entries always carry an empty <see cref="Children"/> list. Volume-label entries
/// and the "."/".." markers are never reported.
/// </summary>
public sealed record Fat16Entry(
    string ShortName,
    string LongName,
    bool IsDirectory,
    long Size,
    uint FirstCluster,
    IReadOnlyList<Fat16Entry> Children);

/// <summary>
/// Read-only view over one whole FAT16 volume image (the raw bytes of one ESP partition).
/// <see cref="Parse"/> validates the BPB/EBPB strictly for the installer's ESP profile - 512 or
/// 4096 bytes per sector, 16384-byte clusters, a "FAT16" file system type, and a data area that
/// actually exists inside the image. Every violation surfaces as an
/// <see cref="InvalidDataException"/> with a readable Chinese message.
/// </summary>
public sealed class Fat16Volume
{
    private const int MaxDirectoryDepth = 64;

    private readonly Fat16Image _image;

    private Fat16Volume(Fat16Image image) => _image = image;

    /// <summary>Volume id from the EBPB (offset 39, 4 bytes little-endian).</summary>
    public uint VolumeId => _image.VolumeId;

    /// <summary>Volume label from the EBPB (offset 43, 11 bytes, trailing spaces trimmed).</summary>
    public string VolumeLabel => _image.VolumeLabel;

    /// <summary>Bytes per sector as declared by the BPB; only 512 and 4096 are accepted.</summary>
    public int BytesPerSector => _image.BytesPerSector;

    /// <summary>Cluster size in bytes (sectors per cluster × bytes per sector); fixed at 16384.</summary>
    public int ClusterBytes => _image.ClusterBytes;

    /// <summary>Declared volume size in bytes (total sectors × bytes per sector).</summary>
    public long TotalBytes => _image.TotalSectors * _image.BytesPerSector;

    /// <summary>
    /// Parses a whole-volume image into a read-only volume view. Ownership of
    /// <paramref name="image"/> stays with the caller; the parsed volume only reads from it.
    /// This overload enforces the installer's own ESP profile (16384-byte clusters and a
    /// "FAT16" file-system type string) and is meant for volumes this installer formatted.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
    /// <exception cref="InvalidDataException">
    /// The BPB is missing or self-inconsistent: a sector size other than 512/4096, a cluster size
    /// other than 16384 bytes, no reserved sectors, no FATs, no root entries, no FAT size, no
    /// total sector count, a file system type other than "FAT16", a FAT that cannot cover the
    /// declared data clusters, a volume without any data cluster, or an image shorter than the
    /// declared volume size.
    /// </exception>
    public static Fat16Volume Parse(byte[] image)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        return new Fat16Volume(Fat16Image.Parse(image, enforceEspProfile: true));
    }

    /// <summary>
    /// Parses a whole-volume image with a caller-chosen profile strictness. The official Armada
    /// image ESP is formatted with the mkfs.vfat default geometry for its 501 MiB size (8 KiB
    /// clusters at 512-byte sectors), not with this installer's 16384-byte ESP convention, so
    /// callers lifting a volume straight out of the official image must pass
    /// <paramref name="enforceEspProfile"/> = <c>false</c>; the generic FAT16 geometry, FAT
    /// coverage and root-directory validation still apply.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
    /// <exception cref="InvalidDataException">
    /// The BPB is missing or self-inconsistent (see the strict overload for the full list; the
    /// 16384-byte cluster and "FAT16" type-string rules apply only when
    /// <paramref name="enforceEspProfile"/> is <c>true</c>).
    /// </exception>
    public static Fat16Volume Parse(byte[] image, bool enforceEspProfile)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        return new Fat16Volume(Fat16Image.Parse(image, enforceEspProfile));
    }

    /// <summary>
    /// Lists the root directory with every subdirectory fully expanded. The volume-label entry is
    /// filtered out, so a freshly formatted volume yields an empty list.
    /// </summary>
    public IReadOnlyList<Fat16Entry> ListRoot() => ExpandDirectory(dirCluster: 0, depth: 0);

    /// <summary>
    /// Reads one file by path. Segments are separated by "/" or "\\", matched case-insensitively
    /// against both the VFAT long name and the 8.3 short name; the read follows the FAT16 cluster
    /// chain with loop and range validation.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException">The path is empty or malformed.</exception>
    /// <exception cref="FileNotFoundException">A path segment does not exist.</exception>
    /// <exception cref="IOException">A path segment refers to the wrong entry kind.</exception>
    /// <exception cref="InvalidDataException">The cluster chain is corrupt.</exception>
    public byte[] ReadFile(string path)
    {
        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        string[] segments = Fat16Image.SplitPath(path);

        uint dirCluster = 0;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            Fat16Image.NamedDirEntry? entry = FindInDir(dirCluster, segments[i]);
            if (entry is null)
            {
                throw new FileNotFoundException(CoreLocalization.T(
                    "Fat16.DirectoryNotFound", segments[i], path));
            }

            if (!entry.IsDirectory)
            {
                throw new IOException(CoreLocalization.T("Fat16.PathIsFile", segments[i]));
            }

            if (entry.FirstCluster < 2)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Fat16.InvalidDirectoryFirstCluster", segments[i], entry.FirstCluster));
            }

            dirCluster = entry.FirstCluster;
        }

        Fat16Image.NamedDirEntry? file = FindInDir(dirCluster, segments[^1]);
        if (file is null)
        {
            throw new FileNotFoundException(CoreLocalization.T("Fat16.FileNotFound", path));
        }

        if (file.IsDirectory)
        {
            throw new IOException(CoreLocalization.T("Fat16.PathIsDirectory", path));
        }

        return ReadClusterChain(file.FirstCluster, file.Size);
    }

    /// <summary>
    /// Convenience rebuild: formats a brand-new FAT16 image of <paramref name="newTotalBytes"/>
    /// bytes with <paramref name="newBytesPerSector"/>-byte sectors, keeping the source volume's
    /// label, volume id and 16384-byte cluster size, then copies every source file byte-for-byte
    /// into the new image (directory structure included, empty directories preserved). Throws
    /// <see cref="IOException"/> when the source tree does not fit into the new size.
    /// </summary>
    public static byte[] CopyPreservingVolumeId(Fat16Volume source, long newTotalBytes, int newBytesPerSector)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        byte[] target = Fat16Format.Format(
            newTotalBytes, newBytesPerSector, source.ClusterBytes, source.VolumeLabel, source.VolumeId);
        CopyEntryTree(source, target, source.ListRoot(), parentPath: string.Empty);
        return target;
    }

    private static void CopyEntryTree(
        Fat16Volume source, byte[] target, IReadOnlyList<Fat16Entry> entries, string parentPath)
    {
        foreach (Fat16Entry entry in entries)
        {
            string name = entry.LongName.Length > 0 ? entry.LongName : entry.ShortName;
            string path = parentPath.Length == 0 ? name : parentPath + "/" + name;
            if (entry.IsDirectory)
            {
                Fat16Format.CreateDirectory(target, path);
                CopyEntryTree(source, target, entry.Children, path);
            }
            else
            {
                Fat16Format.WriteFile(target, path, source.ReadFile(path));
            }
        }
    }

    private IReadOnlyList<Fat16Entry> ExpandDirectory(uint dirCluster, int depth)
    {
        if (depth > MaxDirectoryDepth)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.DirectoryDepthExceeded"));
        }

        List<Fat16Image.NamedDirEntry> named = _image.ReadNamedEntries(dirCluster);
        if (named.Count == 0)
        {
            return Array.Empty<Fat16Entry>();
        }

        var children = new List<Fat16Entry>(named.Count);
        foreach (Fat16Image.NamedDirEntry entry in named)
        {
            IReadOnlyList<Fat16Entry> grandChildren;
            if (entry.IsDirectory)
            {
                if (entry.FirstCluster < 2)
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Fat16.InvalidDirectoryFirstCluster", entry.ShortName, entry.FirstCluster));
                }

                grandChildren = ExpandDirectory(entry.FirstCluster, depth + 1);
            }
            else
            {
                grandChildren = Array.Empty<Fat16Entry>();
            }

            children.Add(new Fat16Entry(
                entry.ShortName, entry.LongName, entry.IsDirectory, entry.Size, entry.FirstCluster, grandChildren));
        }

        return children;
    }

    private Fat16Image.NamedDirEntry? FindInDir(uint dirCluster, string name)
    {
        foreach (Fat16Image.NamedDirEntry entry in _image.ReadNamedEntries(dirCluster))
        {
            if (string.Equals(entry.LongName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.ShortName, name, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private byte[] ReadClusterChain(uint firstCluster, long sizeBytes)
    {
        if (sizeBytes < 0 || sizeBytes > int.MaxValue)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.DeclaredFileSizeInvalid", sizeBytes));
        }

        var data = new byte[sizeBytes];
        if (sizeBytes == 0)
        {
            if (firstCluster != 0)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Fat16.ZeroLengthFileHasCluster", firstCluster));
            }

            return data;
        }

        long copied = 0;
        uint cluster = firstCluster;
        var visited = new HashSet<uint>();
        while (copied < sizeBytes)
        {
            _image.ValidateCluster(cluster);
            if (!visited.Add(cluster))
            {
                throw new InvalidDataException(CoreLocalization.T("Fat16.FileChainCycle", cluster));
            }

            long offset = _image.ClusterByteOffset(cluster);
            int take = (int)Math.Min(sizeBytes - copied, _image.ClusterBytes);
            Buffer.BlockCopy(_image.Image, (int)offset, data, (int)copied, take);
            copied += take;
            if (copied < sizeBytes)
            {
                uint next = _image.GetFatEntry((int)cluster);
                if (_image.IsEndOfChain(next))
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Fat16.FileChainEndedEarly", copied, sizeBytes));
                }

                cluster = next;
            }
        }

        return data;
    }
}

/// <summary>
/// Internal byte-level view of one FAT16 volume: BPB geometry plus the raw FAT and directory
/// helpers shared by <see cref="Fat16Volume"/> (reading) and <see cref="Fat16Format"/> (writing).
/// This is not a public API - both public classes live in the same assembly and are the only
/// callers.
/// </summary>
internal sealed class Fat16Image
{
    internal const int BytesPerDirEntry = 32;
    internal const int MinimumImageBytes = 512;
    internal const int MaxFatCount = 4;

    internal const uint FatEntryFree = 0x0000;
    internal const uint FatEntryBad = 0xFFF7;
    internal const uint FatEntryEndOfChain = 0xFFFF;

    internal const byte AttrVolumeId = 0x08;
    internal const byte AttrDirectory = 0x10;
    internal const byte AttrLongName = 0x0F;
    internal const byte AttrLongNameMask = 0x3F;

    private Fat16Image()
    {
    }

    public byte[] Image { get; private set; } = Array.Empty<byte>();

    public int BytesPerSector { get; private set; }

    public int SectorsPerCluster { get; private set; }

    public int ClusterBytes { get; private set; }

    public int ReservedSectors { get; private set; }

    public int FatCount { get; private set; }

    public int FatSectors { get; private set; }

    public int RootEntries { get; private set; }

    public long TotalSectors { get; private set; }

    public long TotalClusters { get; private set; }

    public long DataStartSector { get; private set; }

    public uint VolumeId { get; private set; }

    public string VolumeLabel { get; private set; } = string.Empty;

    /// <summary>Highest valid data cluster number; data clusters run from 2 through MaxCluster.</summary>
    public int MaxCluster => (int)TotalClusters + 1;

    /// <summary>
    /// Decodes and validates the BPB/EBPB of <paramref name="image"/>. With
    /// <paramref name="enforceEspProfile"/> the installer-specific rules apply on top
    /// (16384-byte clusters and a "FAT16" file system type).
    /// </summary>
    public static Fat16Image Parse(byte[] image, bool enforceEspProfile)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (image.Length < MinimumImageBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.ImageTooSmallForBootSector", image.Length, MinimumImageBytes));
        }

        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(11));
        if (bytesPerSector != 512 && bytesPerSector != 4096)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.BpbBytesPerSectorInvalid", bytesPerSector));
        }

        int sectorsPerCluster = image[13];
        if (sectorsPerCluster == 0)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.BpbSectorsPerClusterZero"));
        }

        long clusterBytes = (long)sectorsPerCluster * bytesPerSector;
        if (enforceEspProfile && clusterBytes != 16384)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.EspClusterSizeInvalid", clusterBytes, sectorsPerCluster, bytesPerSector));
        }

        int reservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(14));
        if (reservedSectors < 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.BpbReservedSectorsInvalid", reservedSectors));
        }

        int fatCount = image[16];
        if (fatCount < 1 || fatCount > MaxFatCount)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.BpbFatCountInvalid", MaxFatCount, fatCount));
        }

        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(17));
        if (rootEntries < 1)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.BpbRootEntriesInvalid"));
        }

        int fatSectors = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(22));
        if (fatSectors < 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.BpbFatSectorsInvalid", fatSectors));
        }

        uint totalSectors16 = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(19));
        uint totalSectors32 = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(32));
        long totalSectors = totalSectors16 != 0 ? totalSectors16 : totalSectors32;
        if (totalSectors == 0)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.BpbTotalSectorsMissing"));
        }

        if (enforceEspProfile)
        {
            string fsType = Encoding.Latin1.GetString(image.AsSpan(54, 8)).TrimEnd('\0').TrimEnd();
            if (fsType != "FAT16")
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "Fat16.BpbFileSystemTypeInvalid", fsType));
            }
        }

        long rootDirSectors = ((long)rootEntries * BytesPerDirEntry + bytesPerSector - 1) / bytesPerSector;
        long dataStartSector = reservedSectors + (long)fatCount * fatSectors + rootDirSectors;
        long totalClusters = (totalSectors - dataStartSector) / sectorsPerCluster;
        if (totalClusters < 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.VolumeHasNoDataClusters", totalSectors));
        }

        long fatBytes = (long)fatSectors * bytesPerSector;
        if ((totalClusters + 2) * 2 > fatBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.FatTooSmallForClusters", fatBytes, totalClusters));
        }

        long totalBytes = totalSectors * bytesPerSector;
        if (image.Length < totalBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.ImageShorterThanDeclaredVolume", image.Length, totalBytes));
        }

        return new Fat16Image
        {
            Image = image,
            BytesPerSector = bytesPerSector,
            SectorsPerCluster = sectorsPerCluster,
            ClusterBytes = (int)clusterBytes,
            ReservedSectors = reservedSectors,
            FatCount = fatCount,
            FatSectors = fatSectors,
            RootEntries = rootEntries,
            TotalSectors = totalSectors,
            TotalClusters = totalClusters,
            DataStartSector = dataStartSector,
            VolumeId = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(39)),
            VolumeLabel = Encoding.Latin1.GetString(image.AsSpan(43, 11)).TrimEnd(),
        };
    }

    /// <summary>True for the end-of-chain marker range 0xFFF8..0xFFFF (bad clusters excluded).</summary>
    public bool IsEndOfChain(uint fatEntry) => (fatEntry & 0xFFF8) == 0xFFF8;

    public void ValidateCluster(uint cluster)
    {
        if (cluster < 2 || cluster > (uint)MaxCluster)
        {
            throw new InvalidDataException(CoreLocalization.T("Fat16.ClusterOutOfRange", cluster, MaxCluster));
        }
    }

    /// <summary>Byte offset of the first byte of <paramref name="cluster"/> in the image.</summary>
    public long ClusterByteOffset(uint cluster) =>
        (DataStartSector + ((long)cluster - 2) * SectorsPerCluster) * BytesPerSector;

    public uint GetFatEntry(int cluster)
    {
        EnsureClusterCoveredByFat(cluster);
        long offset = (long)ReservedSectors * BytesPerSector + (long)cluster * 2;
        return BinaryPrimitives.ReadUInt16LittleEndian(Image.AsSpan((int)offset));
    }

    /// <summary>Writes one FAT entry into every FAT copy so the mirrors stay identical.</summary>
    public void SetFatEntry(int cluster, uint value)
    {
        EnsureClusterCoveredByFat(cluster);
        ushort raw = (ushort)value;
        for (int fatIndex = 0; fatIndex < FatCount; fatIndex++)
        {
            long offset = ((long)ReservedSectors + (long)fatIndex * FatSectors) * BytesPerSector + (long)cluster * 2;
            BinaryPrimitives.WriteUInt16LittleEndian(Image.AsSpan((int)offset), raw);
        }
    }

    private void EnsureClusterCoveredByFat(int cluster)
    {
        if ((long)cluster * 2 + 2 > (long)FatSectors * BytesPerSector)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.ClusterOutsideFatCoverage", cluster, FatSectors));
        }
    }

    public int FreeClusterCount()
    {
        int free = 0;
        for (int cluster = 2; cluster <= MaxCluster; cluster++)
        {
            if (GetFatEntry(cluster) == FatEntryFree)
            {
                free++;
            }
        }

        return free;
    }

    /// <summary>
    /// Builds the slot layout of one directory: the root is a single contiguous run after the
    /// FATs, a subdirectory is one segment per cluster of its chain (validated for loops).
    /// </summary>
    public DirRegion GetDirRegion(uint dirCluster)
    {
        if (dirCluster == 0)
        {
            long rootOffset = ((long)ReservedSectors + (long)FatCount * FatSectors) * BytesPerSector;
            return new DirRegion(this, new List<long> { rootOffset }, RootEntries, searchStart: 1);
        }

        ValidateCluster(dirCluster);
        var segments = new List<long>();
        var visited = new HashSet<uint>();
        uint cluster = dirCluster;
        while (true)
        {
            if (!visited.Add(cluster))
            {
                throw new InvalidDataException(CoreLocalization.T("Fat16.DirectoryChainCycle", cluster));
            }

            segments.Add(ClusterByteOffset(cluster));
            uint next = GetFatEntry((int)cluster);
            if (IsEndOfChain(next))
            {
                break;
            }

            ValidateCluster(next);
            cluster = next;
        }

        return new DirRegion(this, segments, ClusterBytes / BytesPerDirEntry, searchStart: 2);
    }

    /// <summary>
    /// Reads the live entries of one directory. Deleted (0xE5) entries are skipped and the 0x00
    /// terminator stops the scan; volume labels and "."/".." are filtered; VFAT long-name runs are
    /// assembled (sequence and checksum validated) into <see cref="NamedDirEntry.LongName"/>.
    /// </summary>
    public List<NamedDirEntry> ReadNamedEntries(uint dirCluster)
    {
        DirRegion region = GetDirRegion(dirCluster);
        var result = new List<NamedDirEntry>();
        var pending = new List<LfnPart>();
        for (int slot = 0; slot < region.TotalEntries; slot++)
        {
            Span<byte> raw = region.ReadSlot(slot);
            byte firstByte = raw[0];
            if (firstByte == 0x00)
            {
                break;
            }

            if (firstByte == 0xE5)
            {
                pending.Clear();
                continue;
            }

            byte attributes = raw[11];
            if ((attributes & AttrLongNameMask) == AttrLongName)
            {
                pending.Add(ReadLfnPart(raw));
                continue;
            }

            if ((attributes & AttrVolumeId) != 0 || IsDotEntry(raw))
            {
                pending.Clear();
                continue;
            }

            string shortName = DecodeShortName(raw);
            string longName = TryAssembleLongName(pending, raw[0..11]) ?? string.Empty;
            pending.Clear();
            uint firstCluster = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(raw[26..]) |
                (BinaryPrimitives.ReadUInt16LittleEndian(raw[20..]) << 16));
            result.Add(new NamedDirEntry
            {
                ShortName = shortName,
                LongName = longName,
                Attributes = attributes,
                FirstCluster = firstCluster,
                Size = BinaryPrimitives.ReadUInt32LittleEndian(raw[28..]),
            });
        }

        return result;
    }

    /// <summary>VFAT short-name checksum over the 11 raw name bytes.</summary>
    internal static byte ShortNameChecksum(ReadOnlySpan<byte> shortName11)
    {
        byte sum = 0;
        for (int i = 0; i < shortName11.Length; i++)
        {
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + shortName11[i]);
        }

        return sum;
    }

    /// <summary>
    /// Splits a volume path into validated components. Separators are "/" and "\\", leading and
    /// trailing separators are allowed. Components must be non-empty, at most 255 UTF-8 bytes,
    /// free of control characters and of the reserved characters &lt; &gt; : " | ? *, and must
    /// not be "." or "..".
    /// </summary>
    internal static string[] SplitPath(string path)
    {
        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        string[] raw = path.Split('/', '\\');
        var segments = new List<string>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            string part = raw[i];
            if (part.Length == 0)
            {
                bool boundary = i == 0 || i == raw.Length - 1;
                if (!boundary)
                {
                    throw new ArgumentException(
                        CoreLocalization.T("Fat16.PathContainsEmptyComponent"), nameof(path));
                }

                continue;
            }

            if (part is "." or "..")
            {
                throw new ArgumentException(CoreLocalization.T("Fat16.PathContainsDotComponent"), nameof(path));
            }

            foreach (char c in part)
            {
                if (c < 0x20)
                {
                    throw new ArgumentException(CoreLocalization.T(
                        "Fat16.PathContainsControlCharacter", part), nameof(path));
                }

                if (c is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                {
                    throw new ArgumentException(CoreLocalization.T(
                        "Fat16.PathContainsInvalidCharacter", part, c), nameof(path));
                }
            }

            if (Encoding.UTF8.GetByteCount(part) > 255)
            {
                throw new ArgumentException(CoreLocalization.T(
                    "Fat16.PathComponentTooLong", part), nameof(path));
            }

            segments.Add(part);
        }

        if (segments.Count == 0)
        {
            throw new ArgumentException(CoreLocalization.T("Fat16.PathEmpty"), nameof(path));
        }

        return segments.ToArray();
    }

    private static LfnPart ReadLfnPart(ReadOnlySpan<byte> raw)
    {
        byte sequenceByte = raw[0];
        var chars = new char[13];
        for (int i = 0; i < 13; i++)
        {
            int offset = i < 5 ? 1 + (i * 2) : (i < 11 ? 14 + ((i - 5) * 2) : 28 + ((i - 11) * 2));
            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(offset, 2));
        }

        return new LfnPart
        {
            Sequence = sequenceByte & 0x1F,
            IsLast = (sequenceByte & 0x40) != 0,
            Checksum = raw[13],
            Chars = chars,
        };
    }

    private static string? TryAssembleLongName(List<LfnPart> parts, ReadOnlySpan<byte> shortName11)
    {
        if (parts.Count == 0)
        {
            return null;
        }

        byte checksum = ShortNameChecksum(shortName11);
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Sequence != parts.Count - i || parts[i].Checksum != checksum)
            {
                return null;
            }
        }

        if (!parts[0].IsLast)
        {
            return null;
        }

        var chars = new List<char>(parts.Count * 13);
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            bool terminated = false;
            foreach (char c in parts[i].Chars)
            {
                if (c == '\0')
                {
                    terminated = true;
                    break;
                }

                chars.Add(c);
            }

            if (terminated)
            {
                break;
            }
        }

        return new string(chars.ToArray());
    }

    private static bool IsDotEntry(ReadOnlySpan<byte> raw) =>
        raw[0] == 0x2E && (raw[1] == 0x20 || (raw[1] == 0x2E && raw[2] == 0x20));

    private static string DecodeShortName(ReadOnlySpan<byte> raw)
    {
        static string TrimTrailingSpaces(ReadOnlySpan<byte> bytes)
        {
            int end = bytes.Length;
            while (end > 0 && bytes[end - 1] == (byte)' ')
            {
                end--;
            }

            return Encoding.Latin1.GetString(bytes[..end]);
        }

        string baseName = TrimTrailingSpaces(raw[0..8]);
        string extension = TrimTrailingSpaces(raw[8..11]);
        return extension.Length == 0 ? baseName : baseName + "." + extension;
    }

    /// <summary>Directory slot reference: 0 selects the root directory, any other value a cluster.</summary>
    internal readonly record struct DirRef(uint Cluster)
    {
        public static DirRef Root => new(0);
    }

    /// <summary>One directory's slot space: consecutive 32-byte entries over one or more segments.</summary>
    internal sealed class DirRegion
    {
        private readonly Fat16Image _owner;

        internal DirRegion(Fat16Image owner, List<long> segmentOffsets, int entriesPerSegment, int searchStart)
        {
            _owner = owner;
            SegmentOffsets = segmentOffsets;
            EntriesPerSegment = entriesPerSegment;
            SearchStart = searchStart;
        }

        public List<long> SegmentOffsets { get; }

        public int EntriesPerSegment { get; }

        /// <summary>First slot usable for new entries: 1 in the root (slot 0 holds the volume label), 2 in subdirectories ("."/"..").</summary>
        public int SearchStart { get; }

        public int TotalEntries => SegmentOffsets.Count * EntriesPerSegment;

        public long SlotOffset(int slot) =>
            SegmentOffsets[slot / EntriesPerSegment] + (long)(slot % EntriesPerSegment) * BytesPerDirEntry;

        public Span<byte> ReadSlot(int slot) => _owner.Image.AsSpan((int)SlotOffset(slot), BytesPerDirEntry);

        public void WriteSlot(int slot, ReadOnlySpan<byte> data) => data.CopyTo(ReadSlot(slot));

        public bool IsSlotFree(int slot)
        {
            byte first = ReadSlot(slot)[0];
            return first == 0x00 || first == 0xE5;
        }
    }

    internal sealed class NamedDirEntry
    {
        public required string ShortName { get; init; }

        public required string LongName { get; init; }

        public required byte Attributes { get; init; }

        public required uint FirstCluster { get; init; }

        public required uint Size { get; init; }

        public bool IsDirectory => (Attributes & AttrDirectory) != 0;
    }

    private sealed class LfnPart
    {
        public required int Sequence { get; init; }

        public required bool IsLast { get; init; }

        public required byte Checksum { get; init; }

        public required char[] Chars { get; init; }
    }
}
