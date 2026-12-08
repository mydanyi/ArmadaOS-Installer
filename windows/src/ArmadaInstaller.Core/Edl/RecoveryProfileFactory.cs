using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// Builds an install-only loader/layout template from an extracted official Qualcomm recovery folder.
/// No device is accessed and no HWID is guessed: <see cref="DeviceProfile.BindHardwareIdentity"/> must
/// bind the result to the present Sahara endpoint before a toolchain can be staged.
/// </summary>
public static class RecoveryProfileFactory
{
    private const int MaximumFiles = 4096;
    private const int MaximumLoaderBytes = 32 * 1024 * 1024;
    private const int MaximumXmlBytes = 4 * 1024 * 1024;
    private const int MaximumGptFragmentBytes = 16 * 1024 * 1024;
    private const int MaximumGptEntryArrayBytes = 4 * 1024 * 1024;
    private const int GptEntrySize = 128;

    private sealed record ProgramRecord(
        int Lun,
        int SectorSize,
        string Label,
        string FileName,
        long SectorCount);

    private sealed record GptArrayLocation(long EntryArrayLba, int EntryArrayBytes, long AlternateLba);

    public static DeviceProfile CreateFromFolder(ArmadaSupportedDevice device, string directory)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(CoreLocalization.T("RecoveryProfile.DirectoryMissing", root));
        }

        string[] files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive,
        }).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0 || files.Length > MaximumFiles)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FileCountInvalid", files.Length, MaximumFiles));
        }

        string[] loaderCandidates = files.Where(IsLoaderCandidate).ToArray();
        if (loaderCandidates.Length != 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.LoaderNotUnique", device.DisplayName, loaderCandidates.Length));
        }

        string loaderPath = loaderCandidates[0];
        var loaderInfo = new FileInfo(loaderPath);
        if (loaderInfo.Length <= 0 || loaderInfo.Length > MaximumLoaderBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.LoaderLengthInvalid", loaderInfo.Length));
        }

        byte[] loaderBytes = File.ReadAllBytes(loaderPath);
        if (!loaderPath.EndsWith(".mbn", StringComparison.OrdinalIgnoreCase) &&
            (loaderBytes.Length < 4 || !loaderBytes.AsSpan(0, 4).SequenceEqual(new byte[] { 0x7F, 0x45, 0x4C, 0x46 })))
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.LoaderNotElf"));
        }

        string loaderHash = Convert.ToHexStringLower(SHA256.HashData(loaderBytes));
        string loaderRelative = RelativePath(root, loaderPath);
        string[] rawProgramFiles = files.Where(path =>
            Path.GetFileName(path).StartsWith("rawprogram", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToArray();
        (int Lun, string Path)[] fullLunFiles = FindFullLunFiles(files);
        if (rawProgramFiles.Length == 0 && fullLunFiles.Length > 0)
        {
            return CreateFromFullLuns(
                device, root, loaderRelative, loaderBytes, loaderHash, fullLunFiles);
        }

        if (rawProgramFiles.Length == 0)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.RawProgramMissing"));
        }

        if (fullLunFiles.Length > 0)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.MixedRecoveryFormats"));
        }

        var programs = new List<ProgramRecord>();
        foreach (string path in rawProgramFiles)
        {
            programs.AddRange(ReadPrograms(path));
        }

        ProgramRecord[] primary = programs.Where(record =>
            record.Label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (primary.Length == 0 || primary.Select(record => record.Lun).Distinct().Count() != primary.Length)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.PrimaryGptInvalid"));
        }

        int lunCount = primary.Max(record => record.Lun) + 1;
        if (lunCount < 1 || lunCount > 32 ||
            !primary.Select(record => record.Lun).Order().SequenceEqual(Enumerable.Range(0, lunCount)))
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.LunRangeInvalid", lunCount));
        }

        var expectedSectorSizes = new Dictionary<int, int>();
        for (int lun = 0; lun < lunCount; lun++)
        {
            ProgramRecord main = primary.Single(record => record.Lun == lun);
            ProgramRecord[] backups = programs.Where(record =>
                record.Lun == lun && record.Label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (backups.Length != 1)
            {
                throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.BackupGptInvalid", lun));
            }

            ProgramRecord backup = backups[0];
            if (main.SectorSize != backup.SectorSize)
            {
                throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.GptSectorMismatch", lun));
            }

            VerifyGptFile(files, main, lun);
            VerifyGptFile(files, backup, lun);
            VerifyPatchFile(files, lun, main.SectorSize);
            expectedSectorSizes.Add(lun, main.SectorSize);
        }

        int userdataLun = UniquePartitionLun(programs, "userdata");
        int miscLun = UniquePartitionLun(programs, "misc");
        var storage = new DeviceStorageConfig
        {
            LunCount = lunCount,
            ExpectedSectorSizes = expectedSectorSizes,
            UserdataLun = userdataLun,
        };
        var backupConfig = new DeviceBackupConfig
        {
            ExcludedPartitions = new[]
            {
                "userdata", "cache", "metadata", "rawdump",
                "ARMADA", "ARMADA_BOOT", "ARMADA_ROOT",
            },
        };
        var androidInit = new DeviceAndroidInitConfig
        {
            // Imported profiles never issue an automatic restore-time BCB write. The standard misc-head
            // read remains enabled so the existing backup preflight can reject a pending command.
            Strategy = "none",
            MiscLun = miscLun,
            MiscPartitionName = "misc",
            MiscByteOffset = 0,
        };
        string sourceReview =
            $"Flat-build recovery-folder import: loader {loaderRelative}, {loaderBytes.Length} bytes, " +
            $"SHA-256 {loaderHash}; {rawProgramFiles.Length} rawprogram files and {lunCount} GPT LUNs " +
            "cross-checked with backup GPT and patch XML. Live Sahara HWID, geometry and GPT are still " +
            "required before writes. Imported profiles do not issue restore-time BCB writes.";

        return new DeviceProfile(
            $"recovery-{device.DtbName}-9008",
            device.DisplayName,
            device.Soc,
            fullHardwareId: null,
            new[] { loaderRelative },
            EdlLoaderKind.Single,
            loaderRelative,
            new[] { new DeviceLoaderMaterial("firehose", null, loaderRelative, loaderBytes.Length, loaderHash) },
            storage,
            backupConfig,
            androidInit,
            sourceReview,
            root);
    }

    private static DeviceProfile CreateFromFullLuns(
        ArmadaSupportedDevice device,
        string root,
        string loaderRelative,
        byte[] loaderBytes,
        string loaderHash,
        IReadOnlyList<(int Lun, string Path)> files)
    {
        int lunCount = files.Count;
        if (lunCount < 1 || lunCount > 32 ||
            !files.Select(item => item.Lun).SequenceEqual(Enumerable.Range(0, lunCount)))
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.LunRangeInvalid", lunCount));
        }

        var expectedSectorSizes = new Dictionary<int, int>();
        var tableEvidence = new List<string>();
        var tables = new List<GptTable>();
        foreach ((int lun, string path) in files)
        {
            (GptTable table, bool backupPresent) = ReadFullLunGpt(path);
            expectedSectorSizes.Add(lun, table.SectorSize);
            tables.Add(table);
            tableEvidence.Add(
                $"LUN{lun}={(backupPresent ? "primary+backup" : "primary-only")}:{table.SourceFingerprint}");
        }

        int userdataLun = UniqueFullLunPartitionLun(tables, "userdata");
        int miscLun = UniqueFullLunPartitionLun(tables, "misc");
        var storage = new DeviceStorageConfig
        {
            LunCount = lunCount,
            ExpectedSectorSizes = expectedSectorSizes,
            UserdataLun = userdataLun,
        };
        var backupConfig = new DeviceBackupConfig
        {
            ExcludedPartitions = new[]
            {
                "userdata", "cache", "metadata", "rawdump",
                "ARMADA", "ARMADA_BOOT", "ARMADA_ROOT",
            },
        };
        var androidInit = new DeviceAndroidInitConfig
        {
            Strategy = "none",
            MiscLun = miscLun,
            MiscPartitionName = "misc",
            MiscByteOffset = 0,
        };
        string sourceReview =
            $"Full-LUN recovery-folder import: loader {loaderRelative}, {loaderBytes.Length} bytes, " +
            $"SHA-256 {loaderHash}; {lunCount} LUN images had their primary GPT decoded; backup coverage " +
            $"is recorded per LUN ({string.Join(", ", tableEvidence)}). Live Sahara HWID, geometry and " +
            "primary+backup GPT are still required before writes. Imported profiles do not issue " +
            "restore-time BCB writes. Live primary and backup GPT validation remains mandatory.";

        return new DeviceProfile(
            $"recovery-{device.DtbName}-9008",
            device.DisplayName,
            device.Soc,
            fullHardwareId: null,
            new[] { loaderRelative },
            EdlLoaderKind.Single,
            loaderRelative,
            new[] { new DeviceLoaderMaterial("firehose", null, loaderRelative, loaderBytes.Length, loaderHash) },
            storage,
            backupConfig,
            androidInit,
            sourceReview,
            root);
    }

    private static (int Lun, string Path)[] FindFullLunFiles(IEnumerable<string> files)
    {
        var result = new List<(int Lun, string Path)>();
        foreach (string path in files)
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith("lun", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith("_complete.bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string number = name.Substring(3, name.Length - 3 - "_complete.bin".Length);
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int lun) ||
                lun < 0 || lun > 31 ||
                !name.Equals($"lun{lun}_complete.bin", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "RecoveryProfile.FullLunSetInvalid", name));
            }

            result.Add((lun, path));
        }

        (int Lun, string Path)[] ordered = result.OrderBy(item => item.Lun).ToArray();
        if (ordered.Select(item => item.Lun).Distinct().Count() != ordered.Length)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunSetInvalid", "duplicate LUN"));
        }

        return ordered;
    }

    private static (GptTable Table, bool BackupPresent) ReadFullLunGpt(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.RandomAccess);
        int sectorSize = DetectFullLunSectorSize(stream, path);
        byte[] primaryHeader = ReadRange(stream, sectorSize, sectorSize);
        byte[] backupHeader = ReadRange(stream, stream.Length - sectorSize, sectorSize);
        GptArrayLocation primary = ReadGptArrayLocation(primaryHeader, path);

        long primaryEnd = checked(primary.EntryArrayLba * (long)sectorSize + primary.EntryArrayBytes);
        long primaryLength = checked((primaryEnd + sectorSize - 1) / sectorSize * sectorSize);
        primaryLength = Math.Max(primaryLength, 2L * sectorSize);
        if (primaryLength <= 0 || primaryLength > MaximumGptFragmentBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        byte[] primaryFragment = ReadRange(stream, 0, primaryLength);
        if (primary.AlternateLba < 3)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        long declaredDiskBytes = checked((primary.AlternateLba + 1) * (long)sectorSize);
        bool backupPresent = backupHeader.Any(value => value != 0);
        if (!backupPresent)
        {
            return (OriginalGptImporter.ParsePrimaryRecoveryFragment(
                primaryFragment, sectorSize, declaredDiskBytes), false);
        }

        GptArrayLocation backup = ReadGptArrayLocation(backupHeader, path);
        long backupStart = checked(backup.EntryArrayLba * (long)sectorSize);
        long backupLength = checked(stream.Length - backupStart);
        if (backupStart < 0 || backupLength <= 0 || backupLength > MaximumGptFragmentBytes)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        byte[] backupFragment = ReadRange(stream, backupStart, backupLength);
        return (OriginalGptImporter.Parse(
            primaryFragment, backupFragment, sectorSize, stream.Length), true);
    }

    private static int DetectFullLunSectorSize(FileStream stream, string path)
    {
        bool sector512 = HasGptSignature(stream, 512);
        bool sector4096 = HasGptSignature(stream, 4096);
        if (sector512 == sector4096)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunSectorInvalid", path));
        }

        int sectorSize = sector512 ? 512 : 4096;
        if (stream.Length <= 4L * sectorSize || stream.Length % sectorSize != 0)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        return sectorSize;
    }

    private static bool HasGptSignature(FileStream stream, long headerOffset)
    {
        if (headerOffset < 0 || headerOffset > stream.Length - 8)
        {
            return false;
        }

        return ReadRange(stream, headerOffset, 8).AsSpan().SequenceEqual("EFI PART"u8);
    }

    private static GptArrayLocation ReadGptArrayLocation(byte[] header, string path)
    {
        if (!header.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        long entryArrayLba = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(72, 8));
        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80, 4));
        uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84, 4));
        long alternateLba = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32, 8));
        if (entryArrayLba < 0 || entryCount == 0 || entrySize != GptEntrySize ||
            alternateLba < 0 || alternateLba >= long.MaxValue / 4096 ||
            entryCount > MaximumGptEntryArrayBytes / GptEntrySize)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", path));
        }

        return new GptArrayLocation(
            entryArrayLba, checked((int)entryCount * GptEntrySize), alternateLba);
    }

    private static byte[] ReadRange(FileStream stream, long offset, long length)
    {
        if (offset < 0 || length <= 0 || offset > stream.Length - length)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.FullLunGptInvalid", stream.Name));
        }

        byte[] data = new byte[checked((int)length)];
        stream.Position = offset;
        stream.ReadExactly(data);
        return data;
    }

    private static bool IsLoaderCandidate(string path)
    {
        string name = Path.GetFileName(path);
        if (name.Equals("xbl_s_devprg_ns.melf", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.Contains("firehose", StringComparison.OrdinalIgnoreCase) &&
            (name.EndsWith(".elf", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith(".mbn", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith(".melf", StringComparison.OrdinalIgnoreCase));
    }

    private static List<ProgramRecord> ReadPrograms(string path)
    {
        XDocument document = ReadXml(path);
        var records = new List<ProgramRecord>();
        foreach (XElement element in document.Descendants().Where(element =>
                     element.Name.LocalName is "program" or "erase"))
        {
            int lun = ReadInt(element, "physical_partition_number");
            int sectorSize = ReadInt(element, "SECTOR_SIZE_IN_BYTES");
            if (lun < 0 || lun > 31 || sectorSize is not 512 and not 4096)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "RecoveryProfile.ProgramGeometryInvalid", path));
            }

            long sectorCount = ReadLong(element, "num_partition_sectors");
            if (sectorCount < 0)
            {
                throw new InvalidDataException(CoreLocalization.T(
                    "RecoveryProfile.ProgramLengthInvalid", path));
            }

            records.Add(new ProgramRecord(
                lun,
                sectorSize,
                RequiredAttribute(element, "label"),
                (string?)element.Attribute("filename") ?? string.Empty,
                sectorCount));
        }

        return records;
    }

    private static void VerifyGptFile(
        IReadOnlyList<string> files,
        ProgramRecord record,
        int lun)
    {
        if (record.FileName.Length == 0 || record.SectorCount <= 0)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.GptReferenceInvalid", lun));
        }

        string path = FindNamedFile(files, record.FileName);
        long expected = checked(record.SectorCount * (long)record.SectorSize);
        long actual = new FileInfo(path).Length;
        if (actual != expected)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.GptLengthMismatch", record.FileName, actual, expected));
        }

    }

    private static void VerifyPatchFile(
        IReadOnlyList<string> files,
        int lun,
        int sectorSize)
    {
        string path = FindNamedFile(files, $"patch{lun}.xml");
        XDocument document = ReadXml(path);
        bool found = document.Descendants("patch").Any(element =>
            ReadInt(element, "physical_partition_number") == lun &&
            ReadInt(element, "SECTOR_SIZE_IN_BYTES") == sectorSize);
        if (!found)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.PatchMismatch", lun));
        }

    }

    private static int UniquePartitionLun(IEnumerable<ProgramRecord> programs, string name)
    {
        int[] luns = programs.Where(record => record.Label.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(record => record.Lun).Distinct().ToArray();
        if (luns.Length != 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.PartitionLunNotUnique", name, luns.Length));
        }

        return luns[0];
    }

    private static int UniqueFullLunPartitionLun(IEnumerable<GptTable> tables, string name)
    {
        int[] luns = tables.SelectMany((table, lun) => table.Partitions
                .Where(partition => partition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(_ => lun))
            .Distinct().ToArray();
        if (luns.Length != 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.PartitionLunNotUnique", name, luns.Length));
        }

        return luns[0];
    }

    private static XDocument ReadXml(string path)
    {
        if (new FileInfo(path).Length <= 0 || new FileInfo(path).Length > MaximumXmlBytes)
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.XmlLengthInvalid", path));
        }

        using FileStream stream = File.OpenRead(path);
        using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        });
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static string FindNamedFile(IEnumerable<string> files, string name)
    {
        if (name.Length == 0 || name != Path.GetFileName(name))
        {
            throw new InvalidDataException(CoreLocalization.T("RecoveryProfile.UnsafeMemberName", name));
        }

        string[] matches = files.Where(path =>
            Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidDataException(CoreLocalization.T(
                "RecoveryProfile.NamedFileNotUnique", name, matches.Length));
        }

        return matches[0];
    }

    private static int ReadInt(XElement element, string name) =>
        int.Parse(RequiredAttribute(element, name), NumberStyles.None, CultureInfo.InvariantCulture);

    private static long ReadLong(XElement element, string name) =>
        long.Parse(RequiredAttribute(element, name), NumberStyles.None, CultureInfo.InvariantCulture);

    private static string RequiredAttribute(XElement element, string name) =>
        (string?)element.Attribute(name) ?? throw new InvalidDataException(CoreLocalization.T(
            "RecoveryProfile.XmlAttributeMissing", element.Name.LocalName, name));

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');
}
