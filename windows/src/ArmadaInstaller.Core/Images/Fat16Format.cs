// FAT16 formatter and file writer for the Armada Windows installer.
//
// Format lays out a brand-new volume (16-bit FATs, two copies, 512 root entries, 1 reserved
// sector) and picks the smallest FAT that still covers every data cluster, so the data area is
// used as fully as the FAT16 65524-cluster limit allows. WriteFile adds files (with VFAT long
// names and automatic intermediate directories) into such an image; clusters are allocated
// first-fit, scanning the FAT linearly from its head.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.Images;

/// <summary>
/// Builds brand-new FAT16 images and writes files into them. <see cref="Format"/> produces a
/// complete empty volume (boot sector with BPB/EBPB, two identical FATs seeded with
/// FAT[0]=0xFFF8/FAT[1]=0xFFFF, a volume-label root entry and the 0x55AA boot signature);
/// <see cref="WriteFile"/> fills it. Bad-cluster markers (0xFFF7) are honoured: allocation only
/// ever picks FAT entries reading exactly 0x0000.
/// </summary>
public static class Fat16Format
{
    private const int RootEntryCount = 512;
    private const int FatCopies = 2;
    private const int ReservedSectorCount = 1;
    private const long MaxFat16Clusters = 65524;
    private const byte MediaDescriptor = 0xF8;
    private const byte AttrFile = 0x20;
    private const ushort DosTime = 0x0000;   // 00:00:00
    private const ushort DosDate = 0x5C21;   // 2026-01-01

    /// <summary>
    /// Creates a freshly formatted, completely empty FAT16 image of <paramref name="totalBytes"/>
    /// bytes. The layout is fixed to 16-bit FATs, two copies, 512 root entries and 1 reserved
    /// sector; the smallest FAT that still covers every data cluster is chosen so the data area is
    /// used as fully as possible while staying within the FAT16 limit of 65524 clusters.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The sector size is not 512/4096, the cluster size is not a sector multiple (or outside
    /// 1..128 sectors per cluster), the total size is not a positive sector multiple (or exceeds
    /// 2 GiB), or the geometry cannot host a valid FAT16 (volume too large or too small).
    /// </exception>
    public static byte[] Format(long totalBytes, int bytesPerSector, int clusterBytes, string label, uint volumeId)
    {
        if (bytesPerSector != 512 && bytesPerSector != 4096)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.BytesPerSectorInvalid"), nameof(bytesPerSector));
        }

        if (clusterBytes % bytesPerSector != 0)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.ClusterSizeSectorMultiple"), nameof(clusterBytes));
        }

        int sectorsPerCluster = clusterBytes / bytesPerSector;
        if (sectorsPerCluster < 1 || sectorsPerCluster > 128)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.SectorsPerClusterRange"), nameof(clusterBytes));
        }

        if (totalBytes <= 0 || totalBytes % bytesPerSector != 0)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.VolumeSizePositiveSectorMultiple"), nameof(totalBytes));
        }

        if (totalBytes > int.MaxValue)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.VolumeSizeExceedsArray"), nameof(totalBytes));
        }

        if (label is null)
        {
            throw new ArgumentNullException(nameof(label));
        }

        if (label.Length > 11)
        {
            throw new ArgumentException(CoreLocalization.T("Fat16.VolumeLabelTooLong"), nameof(label));
        }

        long totalSectors = totalBytes / bytesPerSector;
        long rootDirSectors = (RootEntryCount * Fat16Image.BytesPerDirEntry + bytesPerSector - 1) / bytesPerSector;

        // Smallest self-consistent FAT size wins: fewer FAT sectors leave more room for data
        // clusters, and the loop stops at the first candidate whose FAT can hold one 2-byte entry
        // for every data cluster (plus the two reserved entries).
        int fatSectors = 0;
        long clusterCount = 0;
        long maxFatSectors = Math.Min((totalSectors - ReservedSectorCount - rootDirSectors) / FatCopies, 0xFFFFL);
        for (int candidate = 1; candidate <= maxFatSectors; candidate++)
        {
            long dataSectors = totalSectors - ReservedSectorCount - rootDirSectors - (long)FatCopies * candidate;
            long clusters = dataSectors / sectorsPerCluster;
            if (clusters < 1)
            {
                break;   // a larger FAT only shrinks the data area further
            }

            if (clusters > MaxFat16Clusters)
            {
                continue;   // this FAT is still too small to bring the cluster count into range
            }

            long fatBytesNeeded = (clusters + 2) * 2;
            if ((fatBytesNeeded + bytesPerSector - 1) / bytesPerSector <= candidate)
            {
                fatSectors = candidate;
                clusterCount = clusters;
                break;
            }
        }

        if (fatSectors == 0)
        {
            throw new ArgumentException(
                CoreLocalization.T("Fat16.LayoutFailed", totalBytes, clusterBytes, MaxFat16Clusters),
                nameof(totalBytes));
        }

        var image = new byte[totalBytes];

        // Boot sector: jump instruction, OEM name, BPB and EBPB.
        image[0] = 0xEB;
        image[1] = 0x3C;
        image[2] = 0x90;
        Encoding.ASCII.GetBytes("ARMADAW ").CopyTo(image, 3);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(11), (ushort)bytesPerSector);
        image[13] = (byte)sectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(14), ReservedSectorCount);
        image[16] = FatCopies;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(17), RootEntryCount);
        if (totalSectors <= 0xFFFF)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(19), (ushort)totalSectors);
        }

        image[21] = MediaDescriptor;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(22), (ushort)fatSectors);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(24), 63);    // conventional CHS geometry
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(26), 255);
        if (totalSectors > 0xFFFF)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(32), (uint)totalSectors);
        }

        image[36] = 0x80;   // BIOS drive number: fixed disk
        image[38] = 0x29;   // extended boot signature: volume id + label + fs type follow
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(39), volumeId);
        byte[] label11 = EncodeVolumeLabel(label);
        label11.CopyTo(image, 43);
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(image, 54);
        image[510] = 0x55;
        image[511] = 0xAA;

        // Both FAT copies: FAT[0] carries the media descriptor, FAT[1] is the end-of-chain marker.
        for (int fatIndex = 0; fatIndex < FatCopies; fatIndex++)
        {
            long fatOffset = (ReservedSectorCount + (long)fatIndex * fatSectors) * bytesPerSector;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan((int)fatOffset), 0xFFF8);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan((int)fatOffset + 2), (ushort)Fat16Image.FatEntryEndOfChain);
        }

        bool hasLabel = false;
        foreach (byte b in label11)
        {
            if (b != (byte)' ')
            {
                hasLabel = true;
                break;
            }
        }

        if (hasLabel)
        {
            long rootOffset = (ReservedSectorCount + (long)FatCopies * fatSectors) * bytesPerSector;
            WriteVolumeLabelEntry(image, rootOffset, label11);
        }

        return image;
    }

    /// <summary>
    /// Writes one file into a previously formatted image. Intermediate directories are created on
    /// demand (one cluster each), 8.3 short names are generated automatically (uppercase, illegal
    /// characters mapped to "_", "~1" style numeric tails on conflict) and VFAT long-name entries
    /// are written whenever the name is not exactly representable as 8.3. Matching is
    /// case-insensitive; "/" and "\\" both work as separators. Existing entries are never
    /// overwritten.
    /// </summary>
    /// <exception cref="ArgumentNullException">The image, path or content is null.</exception>
    /// <exception cref="ArgumentException">The path is empty or malformed.</exception>
    /// <exception cref="IOException">
    /// The target already exists, the volume runs out of free clusters, a directory has no free
    /// slot run for the new entry, or no unique 8.3 short name can be derived.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// The post-write self-check finds the cluster chain cyclic, out of range, or inconsistent
    /// with the content length.
    /// </exception>
    public static void WriteFile(byte[] image, string path, byte[] content)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        Fat16Image volume = Fat16Image.Parse(image, enforceEspProfile: false);
        string[] segments = Fat16Image.SplitPath(path);
        (Fat16Image.DirRef dir, List<string> missingDirs) =
            ProbeDirPath(volume, segments.AsSpan(0, segments.Length - 1));

        string fileName = segments[^1];
        if (FindInDir(volume, dir.Cluster, fileName) is not null)
        {
            throw new IOException(CoreLocalization.T("Fat16.TargetAlreadyExists", path));
        }

        int fileClusters = (int)((content.Length + (long)volume.ClusterBytes - 1) / volume.ClusterBytes);
        int neededClusters = missingDirs.Count + fileClusters;
        int freeClusters = volume.FreeClusterCount();
        if (neededClusters > freeClusters)
        {
            throw new IOException(CoreLocalization.T(
                "Fat16.InsufficientFreeClusters", neededClusters, fileClusters, missingDirs.Count, freeClusters));
        }

        // The deepest already-existing directory receives exactly one new entry (the first missing
        // directory, or the file itself); make sure it has room before anything is allocated.
        string pendingName = missingDirs.Count > 0 ? missingDirs[0] : fileName;
        Fat16Image.DirRegion targetRegion = volume.GetDirRegion(dir.Cluster);
        (_, _, bool pendingNeedsLfn) = GenerateShortName(targetRegion, pendingName);
        int pendingSlots = 1 + (pendingNeedsLfn ? LfnPartCount(pendingName) : 0);
        if (FindFreeSlotRun(targetRegion, pendingSlots) < 0)
        {
            throw new IOException(CoreLocalization.T(
                "Fat16.DirectoryFullContinuousSlots", pendingName, pendingSlots));
        }

        foreach (string name in missingDirs)
        {
            dir = CreateSubdirectory(volume, dir, name);
        }

        WriteFileEntry(volume, dir, fileName, content);
    }

    /// <summary>
    /// Creates every missing directory along <paramref name="path"/> (one cluster each). Existing
    /// directories are left untouched; a non-directory in the middle of the path fails the call.
    /// Internal helper for <see cref="Fat16Volume.CopyPreservingVolumeId"/> (empty directories).
    /// </summary>
    internal static void CreateDirectory(byte[] image, string path)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        Fat16Image volume = Fat16Image.Parse(image, enforceEspProfile: false);
        (Fat16Image.DirRef dir, List<string> missingDirs) = ProbeDirPath(volume, Fat16Image.SplitPath(path));
        foreach (string name in missingDirs)
        {
            dir = CreateSubdirectory(volume, dir, name);
        }
    }

    private static (Fat16Image.DirRef Dir, List<string> MissingDirs) ProbeDirPath(
        Fat16Image volume, ReadOnlySpan<string> segments)
    {
        var dir = Fat16Image.DirRef.Root;
        var missing = new List<string>();
        foreach (string segment in segments)
        {
            if (missing.Count > 0)
            {
                missing.Add(segment);
                continue;
            }

            Fat16Image.NamedDirEntry? entry = FindInDir(volume, dir.Cluster, segment);
            if (entry is null)
            {
                missing.Add(segment);
            }
            else if (entry.IsDirectory)
            {
                if (entry.FirstCluster < 2)
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "Fat16.InvalidDirectoryFirstCluster", segment, entry.FirstCluster));
                }

                dir = new Fat16Image.DirRef(entry.FirstCluster);
            }
            else
            {
                throw new IOException(CoreLocalization.T("Fat16.PathIsNotDirectory", segment));
            }
        }

        return (dir, missing);
    }

    private static Fat16Image.NamedDirEntry? FindInDir(Fat16Image volume, uint dirCluster, string name)
    {
        foreach (Fat16Image.NamedDirEntry entry in volume.ReadNamedEntries(dirCluster))
        {
            if (string.Equals(entry.LongName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.ShortName, name, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static Fat16Image.DirRef CreateSubdirectory(Fat16Image volume, Fat16Image.DirRef parent, string name)
    {
        int cluster = AllocateCluster(volume, scanFrom: 2);
        long offset = volume.ClusterByteOffset((uint)cluster);
        Array.Clear(volume.Image, (int)offset, volume.ClusterBytes);
        WriteDotEntries(volume, offset, cluster, parent.Cluster);
        AddEntry(volume.GetDirRegion(parent.Cluster), name, Fat16Image.AttrDirectory, (uint)cluster, size: 0);
        return new Fat16Image.DirRef((uint)cluster);
    }

    private static void WriteFileEntry(Fat16Image volume, Fat16Image.DirRef dir, string name, byte[] content)
    {
        int clusterCount = (int)((content.Length + (long)volume.ClusterBytes - 1) / volume.ClusterBytes);
        uint firstCluster = 0;
        if (clusterCount > 0)
        {
            var chain = new List<int>(clusterCount);
            chain.Add(AllocateCluster(volume, scanFrom: 2));
            for (int i = 1; i < clusterCount; i++)
            {
                int next = AllocateCluster(volume, scanFrom: chain[^1] + 1);
                volume.SetFatEntry(chain[^1], (uint)next);
                chain.Add(next);
            }

            int written = 0;
            foreach (int cluster in chain)
            {
                long offset = volume.ClusterByteOffset((uint)cluster);
                int take = Math.Min(content.Length - written, volume.ClusterBytes);
                Buffer.BlockCopy(content, written, volume.Image, (int)offset, take);
                if (take < volume.ClusterBytes)
                {
                    Array.Clear(volume.Image, (int)offset + take, volume.ClusterBytes - take);
                }

                written += take;
            }

            if (written != content.Length)
            {
                throw new InvalidDataException(CoreLocalization.T("Fat16.WrittenByteCountMismatch"));
            }

            firstCluster = (uint)chain[0];
        }

        AddEntry(volume.GetDirRegion(dir.Cluster), name, AttrFile, firstCluster, (uint)content.Length);
        VerifyWrittenChain(volume, firstCluster, clusterCount);
    }

    /// <summary>
    /// Required post-write self-check: the freshly written cluster chain must be acyclic, every
    /// cluster must sit inside the data area, the chain must end at an end-of-chain marker, and
    /// its cluster count must match the content length exactly.
    /// </summary>
    private static void VerifyWrittenChain(Fat16Image volume, uint firstCluster, int expectedClusters)
    {
        if (expectedClusters == 0)
        {
            if (firstCluster != 0)
            {
                throw new InvalidDataException(CoreLocalization.T("Fat16.EmptyFileHasDataCluster"));
            }

            return;
        }

        uint cluster = firstCluster;
        var visited = new HashSet<uint>();
        int count = 0;
        while (true)
        {
            volume.ValidateCluster(cluster);
            if (!visited.Add(cluster))
            {
                throw new InvalidDataException(CoreLocalization.T("Fat16.WrittenChainCycle", cluster));
            }

            count++;
            uint next = volume.GetFatEntry((int)cluster);
            if (volume.IsEndOfChain(next))
            {
                break;
            }

            cluster = next;
        }

        if (count != expectedClusters)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "Fat16.WrittenChainCountMismatch", count, expectedClusters));
        }
    }

    /// <summary>
    /// First-fit allocation scanning the FAT linearly. Nothing in this module ever frees a cluster,
    /// so the used clusters always form a contiguous prefix starting at cluster 2; resuming the
    /// scan right after the previous hit therefore picks exactly the cluster a fresh scan from the
    /// table head would pick. Bad-cluster markers (0xFFF7) and every other non-zero entry are
    /// never allocated.
    /// </summary>
    private static int AllocateCluster(Fat16Image volume, int scanFrom)
    {
        for (int cluster = scanFrom; cluster <= volume.MaxCluster; cluster++)
        {
            if (volume.GetFatEntry(cluster) == Fat16Image.FatEntryFree)
            {
                volume.SetFatEntry(cluster, Fat16Image.FatEntryEndOfChain);
                return cluster;
            }
        }

        for (int cluster = 2; cluster < scanFrom; cluster++)
        {
            if (volume.GetFatEntry(cluster) == Fat16Image.FatEntryFree)
            {
                volume.SetFatEntry(cluster, Fat16Image.FatEntryEndOfChain);
                return cluster;
            }
        }

        throw new IOException(CoreLocalization.T("Fat16.VolumeFull"));
    }

    private static void AddEntry(
        Fat16Image.DirRegion region, string name, byte attributes, uint firstCluster, uint size)
    {
        (_, byte[] name11, bool needsLfn) = GenerateShortName(region, name);
        int lfnParts = needsLfn ? LfnPartCount(name) : 0;
        int firstSlot = FindFreeSlotRun(region, 1 + lfnParts);
        if (firstSlot < 0)
        {
            throw new IOException(CoreLocalization.T(
                "Fat16.DirectoryFullAllocation", name, 1 + lfnParts, region.TotalEntries));
        }

        if (needsLfn)
        {
            WriteLfnEntries(region, firstSlot, name, Fat16Image.ShortNameChecksum(name11));
        }

        WriteShortEntry(region, firstSlot + lfnParts, name11, attributes, firstCluster, size);
    }

    private static (string Display, byte[] Name11, bool NeedsLfn) GenerateShortName(
        Fat16Image.DirRegion region, string component)
    {
        string basePart = component;
        string extensionPart = string.Empty;
        int lastDot = component.LastIndexOf('.');
        if (lastDot > 0 && lastDot < component.Length - 1)
        {
            basePart = component[..lastDot];
            extensionPart = component[(lastDot + 1)..];
        }

        string trimmedBase = basePart.TrimEnd('.');
        if (trimmedBase.Length > 0)
        {
            basePart = trimmedBase;
        }

        (string shortBase, bool lossyBase, bool truncatedBase) = SanitizeComponent(basePart, 8);
        (string shortExt, bool lossyExt, bool truncatedExt) = SanitizeComponent(extensionPart, 3);

        bool tailUsed = false;
        string finalBase = shortBase;
        if (ShortNameTaken(region, MakeName11(shortBase, shortExt)))
        {
            bool resolved = false;
            for (int tail = 1; tail <= 999999 && !resolved; tail++)
            {
                string suffix = "~" + tail.ToString(CultureInfo.InvariantCulture);
                int keep = Math.Min(shortBase.Length, 8 - suffix.Length);
                if (keep < 1)
                {
                    break;
                }

                string candidate = shortBase[..keep] + suffix;
                if (!ShortNameTaken(region, MakeName11(candidate, shortExt)))
                {
                    finalBase = candidate;
                    tailUsed = true;
                    resolved = true;
                }
            }

            if (!resolved)
            {
                throw new IOException(CoreLocalization.T("Fat16.UniqueShortNameUnavailable", component));
            }
        }

        string display = shortExt.Length > 0 ? finalBase + "." + shortExt : finalBase;
        bool needsLfn = lossyBase || lossyExt || truncatedBase || truncatedExt || tailUsed ||
            !string.Equals(component, display, StringComparison.Ordinal);
        return (display, MakeName11(finalBase, shortExt), needsLfn);
    }

    private static (string Result, bool Lossy, bool Truncated) SanitizeComponent(string value, int maxLength)
    {
        var builder = new StringBuilder(value.Length);
        bool lossy = false;
        foreach (char c in value)
        {
            char upper = char.ToUpperInvariant(c);
            if (IsShortNameChar(upper))
            {
                builder.Append(upper);
            }
            else
            {
                builder.Append('_');
                lossy = true;
            }
        }

        bool truncated = builder.Length > maxLength;
        if (truncated)
        {
            builder.Length = maxLength;
        }

        return (builder.ToString(), lossy, truncated);
    }

    private static bool IsShortNameChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || "!#$%&'()-@^_`{}~".Contains(c);

    private static byte[] MakeName11(string basePart, string extensionPart)
    {
        var name = new byte[11];
        for (int i = 0; i < 8; i++)
        {
            name[i] = i < basePart.Length ? (byte)basePart[i] : (byte)' ';
        }

        for (int i = 0; i < 3; i++)
        {
            name[8 + i] = i < extensionPart.Length ? (byte)extensionPart[i] : (byte)' ';
        }

        return name;
    }

    private static bool ShortNameTaken(Fat16Image.DirRegion region, byte[] name11)
    {
        for (int slot = 0; slot < region.TotalEntries; slot++)
        {
            Span<byte> raw = region.ReadSlot(slot);
            if (raw[0] == 0x00)
            {
                break;   // live entries end at the 0x00 terminator
            }

            if (raw[0] == 0xE5)
            {
                continue;
            }

            byte attributes = raw[11];
            if ((attributes & Fat16Image.AttrLongNameMask) == Fat16Image.AttrLongName ||
                (attributes & Fat16Image.AttrVolumeId) != 0)
            {
                continue;
            }

            bool equal = true;
            for (int i = 0; i < 11; i++)
            {
                if (char.ToUpperInvariant((char)raw[i]) != char.ToUpperInvariant((char)name11[i]))
                {
                    equal = false;
                    break;
                }
            }

            if (equal)
            {
                return true;
            }
        }

        return false;
    }

    private static int FindFreeSlotRun(Fat16Image.DirRegion region, int needed)
    {
        for (int slot = region.SearchStart; slot + needed <= region.TotalEntries; slot++)
        {
            bool fits = true;
            for (int offset = 0; offset < needed; offset++)
            {
                if (!region.IsSlotFree(slot + offset))
                {
                    slot += offset;   // jump past the busy slot
                    fits = false;
                    break;
                }
            }

            if (fits)
            {
                return slot;
            }
        }

        return -1;
    }

    private static int LfnPartCount(string name) => Math.Max(1, (name.Length + 12) / 13);

    private static void WriteLfnEntries(Fat16Image.DirRegion region, int firstSlot, string longName, byte checksum)
    {
        int parts = LfnPartCount(longName);
        Span<byte> entry = stackalloc byte[Fat16Image.BytesPerDirEntry];
        for (int part = 0; part < parts; part++)
        {
            // VFAT order: the highest-numbered part (0x40 "last" flag, final 13 chars) sits at the
            // lowest slot; part 1 (the first 13 chars) sits immediately before the short entry.
            int partIndex = parts - 1 - part;
            entry.Clear();
            entry[0] = (byte)((partIndex + 1) | (partIndex == parts - 1 ? 0x40 : 0x00));
            entry[11] = Fat16Image.AttrLongName;
            entry[12] = 0x00;
            entry[13] = checksum;
            for (int i = 0; i < 13; i++)
            {
                int nameIndex = partIndex * 13 + i;
                char c = nameIndex < longName.Length
                    ? longName[nameIndex]
                    : (nameIndex == longName.Length ? '\0' : '\uFFFF');
                int offset = i < 5 ? 1 + (i * 2) : (i < 11 ? 14 + ((i - 5) * 2) : 28 + ((i - 11) * 2));
                BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(offset, 2), c);
            }

            region.WriteSlot(firstSlot + part, entry);
        }
    }

    private static void WriteShortEntry(
        Fat16Image.DirRegion region, int slot, byte[] name11, byte attributes, uint firstCluster, uint size)
    {
        Span<byte> entry = stackalloc byte[Fat16Image.BytesPerDirEntry];
        entry.Clear();
        name11.AsSpan(0, 11).CopyTo(entry);
        entry[11] = attributes;
        entry[12] = 0x00;   // NT case flags: none
        entry[13] = 0x00;   // creation time fine resolution: unused
        BinaryPrimitives.WriteUInt16LittleEndian(entry[14..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[18..], DosDate);   // last access date
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], 0x0000);    // first cluster high (FAT16: 0)
        BinaryPrimitives.WriteUInt16LittleEndian(entry[22..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)firstCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], size);
        region.WriteSlot(slot, entry);
    }

    private static void WriteDotEntries(Fat16Image volume, long dirClusterOffset, int selfCluster, uint parentCluster)
    {
        Span<byte> entry = stackalloc byte[Fat16Image.BytesPerDirEntry];
        WriteDotEntry(volume, entry, dirClusterOffset, (uint)selfCluster, dotCount: 1);
        WriteDotEntry(volume, entry, dirClusterOffset + Fat16Image.BytesPerDirEntry, parentCluster, dotCount: 2);
    }

    private static void WriteDotEntry(Fat16Image volume, Span<byte> entry, long offset, uint firstCluster, int dotCount)
    {
        entry.Clear();
        for (int i = 0; i < dotCount; i++)
        {
            entry[i] = 0x2E;
        }

        for (int i = dotCount; i < 11; i++)
        {
            entry[i] = 0x20;
        }

        entry[11] = Fat16Image.AttrDirectory;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[14..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[18..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[22..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)firstCluster);
        entry.CopyTo(volume.Image.AsSpan((int)offset));
    }

    private static void WriteVolumeLabelEntry(byte[] image, long rootOffset, byte[] label11)
    {
        Span<byte> entry = stackalloc byte[Fat16Image.BytesPerDirEntry];
        entry.Clear();
        label11.AsSpan().CopyTo(entry);
        entry[11] = Fat16Image.AttrVolumeId;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[14..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[18..], DosDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[22..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], DosDate);
        entry.CopyTo(image.AsSpan((int)rootOffset));
    }

    private static byte[] EncodeVolumeLabel(string label)
    {
        var bytes = new byte[11];
        Array.Fill(bytes, (byte)' ');
        int index = 0;
        foreach (char c in label)
        {
            if (index >= 11)
            {
                break;
            }

            bytes[index++] = c >= ' ' && c <= '\u00FF' ? (byte)c : (byte)'_';
        }

        return bytes;
    }
}
