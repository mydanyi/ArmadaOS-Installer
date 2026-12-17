using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.Core.Install;

/// <summary>Upstream layout constants, mirrored from the official armada-installer script.</summary>
public static class InstallConstants
{
    public const long EspBytes = 512L * 1024 * 1024;              // ARMADA ESP, FAT16, 16 KiB clusters
    public const long BootBytes = 1024L * 1024 * 1024;            // ARMADA_BOOT, ext4
    public const long RootMinimumBytes = 32L * 1024 * 1024 * 1024;
    public const long SlackBytes = 64L * 1024 * 1024;
    public const long ReserveBytes = EspBytes + BootBytes + RootMinimumBytes + SlackBytes;
    public const long AndroidMinimumGiB = 8;
    public const long UserdataZeroBytes = 8L * 1024 * 1024;       // fresh-mode dd zero of the userdata head
    public const long Mebibyte = 1024L * 1024;
    public const long Gibibyte = 1024L * 1024 * 1024;

    public const string EspTypeGuid = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";
    public const string LinuxTypeGuid = "0fc63daf-8483-4772-8e79-3d69d8477de4";
}

/// <summary>Where the userdata tail is free versus already occupied, mirroring the upstream states.</summary>
public enum InstallLayoutState
{
    Fresh,
    Repartition,
    Occupied,
    TooSmall,
    Unavailable,
}

/// <summary>The capacity-slider range for one snapshot, computed with checked 64-bit byte math.</summary>
public sealed record CapacityRange(
    InstallLayoutState State,
    int MinimumGiB,
    int MaximumGiB,
    int RecommendedGiB,
    long UserdataStartSector,
    long UserdataEndSector,
    int SectorSize,
    long CurrentAndroidGiB,
    string? RefusalReason)
{
    public bool IsInstallable => State is InstallLayoutState.Fresh or InstallLayoutState.Repartition;
}

/// <summary>What one concrete slider value means in bytes; the UI renders exactly these numbers.</summary>
public sealed record SliderReading(
    int AndroidGiB,
    long AndroidActualBytes,
    long LinuxTotalBytes,
    long EspBytes,
    long BootBytes,
    long RootPartitionBytes,
    long RootSourceImageBytes,
    long RootReserveBytes);

/// <summary>One payload the executor writes and independently verifies.</summary>
public sealed record InstallWriteItem(
    string Id,
    string Description,
    int Lun,
    long StartSector,
    long SectorCount,
    string SourcePath,
    long LengthBytes,
    string Sha256);

/// <summary>
/// The frozen install plan: snapshot, verified image, slider choice, the exact new partition list,
/// the GPT fragments to commit, and every write with its verified source. The UI renders from this
/// plan and the executor writes exactly these ranges — no second source of numbers exists.
/// </summary>
public sealed record InstallPlan(
    DeviceSnapshot Snapshot,
    UpstreamImageInfo Image,
    CapacityRange Range,
    int AndroidGiB,
    SliderReading Reading,
    IReadOnlyList<string> RootGrowthEntries,
    Guid DiskGuid,
    long FirstUsableSector,
    long LastUsableSector,
    int EntryCount,
    IReadOnlyList<GptPartitionSpec> NewTable,
    GptPartitionSpec UserdataSpec,
    IReadOnlyList<GptPartitionSpec> CreatedPartitions,
    IReadOnlyList<InstallWriteItem> PayloadWrites,
    InstallWriteItem GptPrimaryWrite,
    InstallWriteItem GptBackupWrite,
    string WorkDirectory,
    string ConfirmationSummary)
{
    /// <summary>Signed ABL slots and changed UEFI variable banks, empty only for synthetic legacy plan tests.</summary>
    public IReadOnlyList<InstallWriteItem> OpenAblWrites { get; init; } = Array.Empty<InstallWriteItem>();

    /// <summary>Model, language, rotation and original/target hashes frozen for the OpenABL writes.</summary>
    public OpenAblInstallPreparation? OpenAblPreparation { get; init; }

    /// <summary>
    /// The fresh-mode userdata head zeroing, executed after the new table is committed and
    /// verified, mirroring the upstream dd step that follows the sfdisk write.
    /// </summary>
    public InstallWriteItem UserdataZeroWrite { get; init; }

    /// <summary>Each write has its own retained readback, even when two slots share one source.</summary>
    public IEnumerable<InstallWriteItem> EnumerateWrites() => OpenAblWrites.Concat(PayloadWrites)
        .Append(GptPrimaryWrite).Append(GptBackupWrite).Append(UserdataZeroWrite);

    /// <summary>Retained write readbacks plus the full UEFI store before and after programming.</summary>
    public long ReadbackBytes => checked(EnumerateWrites().Sum(item => item.LengthBytes) +
        (OpenAblPreparation is { } p ? 2L * p.SettingsSectorCount * Snapshot.Lun(p.SettingsLun).Geometry.SectorSize : 0));
}

public sealed record InstallExecutionItem(
    string Id,
    string Description,
    long StartSector,
    long SectorCount,
    string WriteSha256,
    string ReadbackSha256,
    bool Verified);

public sealed record InstallExecutionResult(
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    IReadOnlyList<InstallExecutionItem> Items,
    bool GptVerified,
    bool ResetAccepted = false,
    string? ResetFailure = null);

/// <summary>Injectable GUID source so tests can pin the partition UUIDs deterministically.</summary>
public delegate Guid GuidFactory();

/// <summary>
/// All payloads are materialised and hashed in the work directory before confirmation.
/// </summary>
public static class InstallPlanner
{
    /// <summary>
    /// Budget the source ESP, staged payloads and their independent readbacks. The work directory's
    /// reserve covers the smaller OpenABL, GPT and evidence files until the exact plan is available.
    /// </summary>
    public static long EstimateWorkBytes(UpstreamImageInfo image, int sectorSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSize);
        long rootBytes = AlignUp(image.Root.LengthBytes, sectorSize);
        return checked(image.Esp.LengthBytes + 2 * (InstallConstants.EspBytes +
            image.Boot.LengthBytes + rootBytes + InstallConstants.UserdataZeroBytes));
    }

    /// <summary>
    /// Assesses the userdata tail of one snapshot exactly like the upstream detector: the tail is
    /// purely positional (every partition starting at or after userdata's end), occupancy refuses
    /// the install, and a tail that cannot host the reserve space reports TooSmall.
    /// </summary>
    public static CapacityRange AssessLayout(DeviceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        LunSnapshot lun = snapshot.UserdataLun;
        GptPartition? userdata = snapshot.Userdata;
        if (userdata is null)
        {
            return new CapacityRange(
                InstallLayoutState.Unavailable, 0, 0, 0, 0, 0, lun.Geometry.SectorSize, 0,
                CoreLocalization.T("Install.UserdataMissingOnLun", lun.Lun));
        }

        if (lun.Table.Partitions.Count(partition =>
                string.Equals(partition.Name, "userdata", StringComparison.OrdinalIgnoreCase)) != 1)
        {
            return new CapacityRange(
                InstallLayoutState.Unavailable, 0, 0, 0, 0, 0, lun.Geometry.SectorSize, 0,
                CoreLocalization.T("Install.MultipleUserdataPartitions"));
        }

        int sectorSize = lun.Geometry.SectorSize;
        var tail = lun.Table.Partitions
            .Where(partition => partition.StartSector >= userdata.StartSector + userdata.SectorCount)
            .OrderBy(partition => partition.StartSector)
            .ToList();

        long startBytes = userdata.StartSector * (long)sectorSize;
        long endBytes = (userdata.StartSector + userdata.SectorCount) * (long)sectorSize;
        long startAligned = AlignUp(startBytes, InstallConstants.Mebibyte);
        long endAligned = AlignDown(endBytes, InstallConstants.Mebibyte);
        long freeable = endAligned - startAligned;
        long currentAndroidGiB = (endBytes - startBytes) / InstallConstants.Gibibyte;

        if (tail.Count > 0)
        {
            string names = string.Join(", ", tail.Select(partition => partition.Name));
            if (IsSupportedArmadaTail(tail, userdata, sectorSize, lun.Table.LastUsableSector))
            {
                // Repartitioning may reuse the whole existing Android + Armada allocation. The
                // existing root's end, not the current userdata end, is the upper byte boundary.
                long existingRootEnd = tail[^1].StartSector + tail[^1].SectorCount;
                long existingFreeable = AlignDown(
                    existingRootEnd * (long)sectorSize, InstallConstants.Mebibyte) - startAligned;
                long existingMaximum = (existingFreeable - InstallConstants.ReserveBytes) /
                    InstallConstants.Gibibyte;
                if (existingMaximum >= InstallConstants.AndroidMinimumGiB)
                {
                    int existingRecommended = (int)Math.Clamp(
                        currentAndroidGiB,
                        InstallConstants.AndroidMinimumGiB,
                        existingMaximum);
                    return new CapacityRange(
                        InstallLayoutState.Repartition,
                        (int)InstallConstants.AndroidMinimumGiB,
                        (int)existingMaximum,
                        existingRecommended,
                        userdata.StartSector, userdata.StartSector + userdata.SectorCount,
                        sectorSize, currentAndroidGiB, null);
                }

                return new CapacityRange(
                    InstallLayoutState.TooSmall, 0, 0, 0,
                    userdata.StartSector, userdata.StartSector + userdata.SectorCount,
                    sectorSize, currentAndroidGiB,
                    CoreLocalization.T("Install.ExistingAllocationTooSmall"));
            }

            return new CapacityRange(
                InstallLayoutState.Occupied, 0, 0, 0,
                userdata.StartSector, userdata.StartSector + userdata.SectorCount,
                sectorSize, currentAndroidGiB,
                CoreLocalization.T("Install.UnrecognizedTailPartitions", names));
        }

        long maximumGiB = (freeable - InstallConstants.ReserveBytes) / InstallConstants.Gibibyte;
        if (maximumGiB < InstallConstants.AndroidMinimumGiB)
        {
            return new CapacityRange(
                InstallLayoutState.TooSmall, 0, 0, 0,
                userdata.StartSector, userdata.StartSector + userdata.SectorCount,
                sectorSize, currentAndroidGiB,
                CoreLocalization.T("Install.InsufficientUserdataSpace"));
        }

        int recommended = (int)Math.Min(maximumGiB, 32);
        return new CapacityRange(
            InstallLayoutState.Fresh,
            (int)InstallConstants.AndroidMinimumGiB,
            (int)maximumGiB,
            recommended,
            userdata.StartSector,
            userdata.StartSector + userdata.SectorCount,
            sectorSize,
            currentAndroidGiB,
            null);
    }

    /// <summary>What one slider value means in bytes. The UI must render these numbers verbatim.</summary>
    public static SliderReading ReadSlider(
        CapacityRange range, DeviceSnapshot snapshot, UpstreamImageInfo image, int androidGiB)
    {
        ValidateSliderValue(range, androidGiB);

        GptPartition userdata = snapshot.Userdata
            ?? throw new InvalidOperationException(CoreLocalization.T("Install.SnapshotUserdataMissing"));
        int sectorSize = range.SectorSize;

        long userdataStartBytes = userdata.StartSector * (long)sectorSize;
        long newEndBytes = AlignUp(userdataStartBytes, InstallConstants.Mebibyte)
            + androidGiB * InstallConstants.Gibibyte;
        long newEndSector = newEndBytes / sectorSize;
        long startSector = newEndSector;
        long espSectors = InstallConstants.EspBytes / sectorSize;
        long bootSectors = InstallConstants.BootBytes / sectorSize;
        long bootEndSector = startSector + espSectors + bootSectors;
        long endSector = AlignDown(
            AllocationEndSector(snapshot, range.State) * (long)sectorSize,
            InstallConstants.Mebibyte) / sectorSize;
        long rootSectors = endSector - bootEndSector;

        return new SliderReading(
            androidGiB,
            (newEndSector - userdata.StartSector) * (long)sectorSize,
            (endSector - startSector) * (long)sectorSize,
            espSectors * (long)sectorSize,
            bootSectors * (long)sectorSize,
            rootSectors * (long)sectorSize,
            image.Root.LengthBytes,
            rootSectors * (long)sectorSize - image.Root.LengthBytes);
    }

    /// <summary>
    /// Freezes one executable install plan. All payload files (rebuilt ESP, /boot and root ranges,
    /// the userdata zero block and both GPT fragments) are materialised under
    /// <paramref name="workDirectory"/> before this call returns.
    /// </summary>
    public static async Task<InstallPlan> PrepareInstallAsync(
        DeviceSnapshot snapshot,
        UpstreamImageInfo image,
        int androidGiB,
        string workDirectory,
        GuidFactory? guidFactory = null,
        CancellationToken cancellationToken = default,
        EdlSession? openAblSession = null,
        byte openAblLanguage = UefiVarStore.EnglishLanguage)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(image);

        CapacityRange range = AssessLayout(snapshot);
        if (!range.IsInstallable)
        {
            throw new InvalidOperationException(
                range.RefusalReason ?? CoreLocalization.T("Install.LayoutNotInstallable"));
        }

        SliderReading reading = ReadSlider(range, snapshot, image, androidGiB);
        if (image.RootFsTotalBytes <= 0 || image.RootFsTotalBytes > image.Root.LengthBytes ||
            AlignUp(image.Root.LengthBytes, range.SectorSize) > reading.RootPartitionBytes)
        {
            throw new InvalidDataException(CoreLocalization.T("Install.InvalidRootVolume"));
        }

        if (!Directory.Exists(workDirectory))
        {
            Directory.CreateDirectory(workDirectory);
        }

        GuidFactory newGuid = guidFactory ?? (() => Guid.NewGuid());
        LunSnapshot target = snapshot.UserdataLun;
        GptPartition userdata = snapshot.Userdata
            ?? throw new InvalidOperationException(CoreLocalization.T("Install.SnapshotUserdataMissing"));
        int sectorSize = range.SectorSize;

        long userdataStartBytes = userdata.StartSector * (long)sectorSize;
        long newEndBytes = AlignUp(userdataStartBytes, InstallConstants.Mebibyte)
            + androidGiB * InstallConstants.Gibibyte;
        long newEndSector = newEndBytes / sectorSize;
        long startSector = newEndSector;
        long espSectors = InstallConstants.EspBytes / sectorSize;
        long bootSectors = InstallConstants.BootBytes / sectorSize;
        long espEndSector = startSector + espSectors;
        long bootEndSector = espEndSector + bootSectors;
        long endSector = AlignDown(
            AllocationEndSector(snapshot, range.State) * (long)sectorSize,
            InstallConstants.Mebibyte) / sectorSize;
        long totalSectors = target.Geometry.TotalSectors;

        // Prefer slots after userdata, then the lowest free slots.
        // A supported reinstall removes the old Armada tail, so its usual three numbers are free again.
        long oldUserdataEnd = userdata.StartSector + userdata.SectorCount;
        var used = target.Table.Partitions
            .Where(partition => range.State != InstallLayoutState.Repartition ||
                partition.StartSector < oldUserdataEnd)
            .Select(partition => partition.Number)
            .ToHashSet();
        var preferred = new[] { userdata.Number + 1, userdata.Number + 2, userdata.Number + 3 };
        int[] numbers;
        if (preferred.All(number => !used.Contains(number) && number <= target.Table.EntryCount))
        {
            numbers = preferred;
        }
        else
        {
            numbers = Enumerable.Range(1, target.Table.EntryCount)
                .Where(number => !used.Contains(number))
                .Take(3)
                .ToArray();
        }

        if (numbers.Length != 3)
        {
            throw new InvalidOperationException(CoreLocalization.T("Install.GptFreeSlotsInsufficient"));
        }

        var userdataSpec = new GptPartitionSpec(
            userdata.Number,
            userdata.Name,
            userdata.TypeGuid,
            Guid.Parse(userdata.PartUuid),
            userdata.StartSector,
            newEndSector - userdata.StartSector,
            userdata.Attributes);

        var espSpec = new GptPartitionSpec(
            numbers[0], "ARMADA", InstallConstants.EspTypeGuid, newGuid(),
            startSector, espSectors);
        var bootSpec = new GptPartitionSpec(
            numbers[1], "ARMADA_BOOT", InstallConstants.LinuxTypeGuid, newGuid(),
            espEndSector, bootSectors);
        var rootSpec = new GptPartitionSpec(
            numbers[2], "ARMADA_ROOT", InstallConstants.LinuxTypeGuid, newGuid(),
            bootEndSector, endSector - bootEndSector);

        var newTable = new List<GptPartitionSpec>();
        foreach (GptPartition partition in target.Table.Partitions)
        {
            if (partition.StartSector >= oldUserdataEnd)
            {
                if (range.State != InstallLayoutState.Repartition)
                {
                    // A tail partition in a fresh layout would have been refused already; this is a guard.
                    throw new InvalidOperationException(CoreLocalization.T("Install.LayoutChangedDuringPlanning"));
                }

                // AssessLayout has already proved that the whole tail is exactly the old Armada trio.
                continue;
            }

            newTable.Add(partition.Number == userdata.Number
                ? userdataSpec
                : new GptPartitionSpec(
                    partition.Number,
                    partition.Name,
                    partition.TypeGuid,
                    Guid.Parse(partition.PartUuid),
                    partition.StartSector,
                    partition.SectorCount,
                    partition.Attributes));
        }
        newTable.Add(espSpec);
        newTable.Add(bootSpec);
        newTable.Add(rootSpec);

        Guid diskGuid = Guid.Parse(target.Table.DiskGuid);
        (byte[] primary, byte[] backup) = GptBuilder.Build(
            sectorSize,
            totalSectors,
            diskGuid,
            target.Table.FirstUsableSector,
            target.Table.LastUsableSector,
            target.Table.EntryCount,
            newTable);

        string espSourceFile = Path.Combine(workDirectory, "esp-source.img");
        await UpstreamImage.ExtractRangeAsync(
            image.FilePath,
            image.Esp.StartByte,
            image.Esp.LengthBytes,
            espSourceFile,
            null,
            cancellationToken).ConfigureAwait(false);

        byte[] espSourceBytes = await File.ReadAllBytesAsync(espSourceFile, cancellationToken).ConfigureAwait(false);
        byte[] espTargetBytes;
        IReadOnlyList<string> rootGrowthEntries;
        OpenAblInstallPreparation? openAblPreparation = null;
        try
        {
            // The ESP source comes straight out of the official image, whose mkfs.vfat default
            // geometry (8 KiB clusters for the 501 MiB size) differs from this installer's
            // 16384-byte convention; only the generic FAT16 rules apply to it.
            Fat16Volume espSourceVolume = Fat16Volume.Parse(espSourceBytes, enforceEspProfile: false);
            if (openAblSession is not null)
            {
                ArmadaSupportedDevice supported = ArmadaDeviceCatalog.FindByAndroidModel(snapshot.Profile.Model)
                    ?? throw new InvalidDataException(CoreLocalization.T(
                        "OpenAbl.ModelNotInCatalog", snapshot.Profile.Model));
                if (!string.Equals(supported.Soc, snapshot.Profile.Soc, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(CoreLocalization.T(
                        "OpenAbl.SocMismatch", supported.DisplayName, snapshot.Profile.Soc, supported.Soc));
                }

                OpenAblImagePackage package = OpenAblImagePackage.Load(
                    espSourceVolume, supported, OpenAblReleasePins.RequireSha256(supported.Soc));
                openAblPreparation = await OpenAblInstallPreparation.PrepareAsync(
                    snapshot,
                    package,
                    openAblSession,
                    openAblLanguage,
                    workDirectory,
                    cancellationToken).ConfigureAwait(false);
            }

            espTargetBytes = RootGrowth.RebuildEsp(
                espSourceVolume, image.Root.FsUuidHex, InstallConstants.EspBytes, sectorSize, out rootGrowthEntries);
        }
        finally
        {
            espSourceBytes = Array.Empty<byte>();
        }

        string espTargetFile = Path.Combine(workDirectory, "esp-target.img");
        await File.WriteAllBytesAsync(espTargetFile, espTargetBytes, cancellationToken).ConfigureAwait(false);
        espTargetBytes = Array.Empty<byte>();

        string bootFile = Path.Combine(workDirectory, "boot.img");
        UpstreamImage.ExtractedRange bootExtract = await UpstreamImage.ExtractRangeAsync(
            image.FilePath,
            image.Boot.StartByte,
            image.Boot.LengthBytes,
            bootFile,
            null,
            cancellationToken).ConfigureAwait(false);

        string rootFile = Path.Combine(workDirectory, "root.img");
        UpstreamImage.ExtractedRange rootExtract = await UpstreamImage.ExtractRangeAsync(
            image.FilePath,
            image.Root.StartByte,
            image.Root.LengthBytes,
            rootFile,
            null,
            cancellationToken).ConfigureAwait(false);

        // The official MBR describes the root in 512-byte sectors. A 4 Kn target needs the final
        // partial sector padded with zeros; the write/readback hash must cover those actual bytes.
        long rootWriteBytes = PadFileToSector(rootFile, sectorSize);
        string rootWriteSha256 = HashFile(rootFile);

        string zeroFile = Path.Combine(workDirectory, "userdata-zero.bin");
        long zeroSectors = InstallConstants.UserdataZeroBytes / sectorSize;
        await using (FileStream zeroStream = File.Create(zeroFile))
        {
            zeroStream.SetLength(InstallConstants.UserdataZeroBytes);
        }

        string gptPrimaryFile = Path.Combine(workDirectory, "gpt-primary.bin");
        string gptBackupFile = Path.Combine(workDirectory, "gpt-backup.bin");
        await File.WriteAllBytesAsync(gptPrimaryFile, primary, cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(gptBackupFile, backup, cancellationToken).ConfigureAwait(false);

        var payloadWrites = new List<InstallWriteItem>
        {
            new(
                "esp",
                CoreLocalization.T("Install.WriteEspDescription"),
                target.Lun,
                startSector,
                espSectors,
                espTargetFile,
                InstallConstants.EspBytes,
                HashFile(espTargetFile)),
            new(
                "boot",
                CoreLocalization.T("Install.WriteBootDescription"),
                target.Lun,
                espEndSector,
                bootSectors,
                bootExtract.Path,
                bootExtract.LengthBytes,
                bootExtract.Sha256),
            new(
                "root",
                CoreLocalization.T("Install.WriteRootDescription"),
                target.Lun,
                bootEndSector,
                rootWriteBytes / sectorSize,
                rootExtract.Path,
                rootWriteBytes,
                rootWriteSha256),
        };

        InstallWriteItem gptPrimaryWrite = new(
            "gpt-primary",
            CoreLocalization.T("Install.CommitGptPrimaryDescription"),
            target.Lun,
            0,
            primary.Length / sectorSize,
            gptPrimaryFile,
            primary.Length,
            HashFile(gptPrimaryFile));
        InstallWriteItem gptBackupWrite = new(
            "gpt-backup",
            CoreLocalization.T("Install.CommitGptBackupDescription"),
            target.Lun,
            totalSectors - backup.Length / sectorSize,
            backup.Length / sectorSize,
            gptBackupFile,
            backup.Length,
            HashFile(gptBackupFile));
        InstallWriteItem userdataZeroWrite = new(
            "userdata-zero",
            CoreLocalization.T("Install.ZeroUserdataDescription"),
            target.Lun,
            userdata.StartSector,
            zeroSectors,
            zeroFile,
            InstallConstants.UserdataZeroBytes,
            HashFile(zeroFile));

        string reinstallWarning = range.State == InstallLayoutState.Repartition
            ? CoreLocalization.T("Install.ReinstallWarning")
            : string.Empty;
        string summary = CoreLocalization.T(
            "Install.ConfirmationSummary",
            snapshot.Profile.Model,
            snapshot.SerialHex,
            image.Version ?? CoreLocalization.T("Install.UnknownVersion"),
            image.GzSha256[..12],
            range.CurrentAndroidGiB,
            androidGiB,
            reinstallWarning,
            reading.LinuxTotalBytes / (double)InstallConstants.Gibibyte,
            reading.RootPartitionBytes / (double)InstallConstants.Gibibyte,
            image.RootFsTotalBytes / (double)InstallConstants.Gibibyte);
        if (openAblPreparation is not null)
        {
            string languageName = CoreLocalization.T(openAblPreparation.Language == UefiVarStore.ChineseLanguage
                ? "Install.OpenAblLanguageChinese"
                : "Install.OpenAblLanguageEnglish");
            string rotation = openAblPreparation.Rotation == UefiVarStore.NoModelRotation
                ? CoreLocalization.T("Install.OpenAblRotationNone")
                : $"{openAblPreparation.Rotation}°";
            summary += "\n" + CoreLocalization.T(
                "Install.OpenAblSummary",
                openAblPreparation.Model,
                languageName,
                rotation);
        }

        return new InstallPlan(
            snapshot,
            image,
            range,
            androidGiB,
            reading,
            rootGrowthEntries,
            diskGuid,
            target.Table.FirstUsableSector,
            target.Table.LastUsableSector,
            target.Table.EntryCount,
            newTable,
            userdataSpec,
            new[] { espSpec, bootSpec, rootSpec },
            payloadWrites,
            gptPrimaryWrite,
            gptBackupWrite,
            workDirectory,
            summary)
        {
            UserdataZeroWrite = userdataZeroWrite,
            OpenAblWrites = openAblPreparation?.Writes ?? Array.Empty<InstallWriteItem>(),
            OpenAblPreparation = openAblPreparation,
        };
    }

    private static bool IsSupportedArmadaTail(
        IReadOnlyList<GptPartition> tail,
        GptPartition userdata,
        int sectorSize,
        long lastUsableSector)
    {
        if (tail.Count != 3)
        {
            return false;
        }

        string[] names = { "ARMADA", "ARMADA_BOOT", "ARMADA_ROOT" };
        string[] types =
        {
            InstallConstants.EspTypeGuid,
            InstallConstants.LinuxTypeGuid,
            InstallConstants.LinuxTypeGuid,
        };
        for (int index = 0; index < 3; index++)
        {
            if (!string.Equals(tail[index].Name, names[index], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(tail[index].TypeGuid, types[index], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Names alone are insufficient: require the exact contiguous layout produced by the
        // official installer, including its 512 MiB ESP, 1 GiB boot and at least 32 GiB root.
        long expectedStart = AlignUp(
            (userdata.StartSector + userdata.SectorCount) * (long)sectorSize,
            InstallConstants.Mebibyte) / sectorSize;
        if (tail[0].StartSector != expectedStart ||
            tail[0].SectorCount != InstallConstants.EspBytes / sectorSize)
        {
            return false;
        }

        expectedStart += tail[0].SectorCount;
        if (tail[1].StartSector != expectedStart ||
            tail[1].SectorCount != InstallConstants.BootBytes / sectorSize)
        {
            return false;
        }

        expectedStart += tail[1].SectorCount;
        long rootEnd = tail[2].StartSector + tail[2].SectorCount;
        return tail[2].StartSector == expectedStart &&
            tail[2].SectorCount >= InstallConstants.RootMinimumBytes / sectorSize &&
            rootEnd <= lastUsableSector + 1;
    }

    private static long AllocationEndSector(DeviceSnapshot snapshot, InstallLayoutState state)
    {
        GptPartition userdata = snapshot.Userdata
            ?? throw new InvalidOperationException(CoreLocalization.T("Install.SnapshotUserdataMissing"));
        long userdataEnd = userdata.StartSector + userdata.SectorCount;
        if (state != InstallLayoutState.Repartition)
        {
            return userdataEnd;
        }

        var tail = snapshot.UserdataLun.Table.Partitions
            .Where(partition => partition.StartSector >= userdataEnd)
            .OrderBy(partition => partition.StartSector)
            .ToList();
        if (!IsSupportedArmadaTail(tail, userdata, snapshot.UserdataLun.Geometry.SectorSize,
                snapshot.UserdataLun.Table.LastUsableSector))
        {
            throw new InvalidOperationException(CoreLocalization.T("Install.UnsupportedArmadaTail"));
        }

        return tail[^1].StartSector + tail[^1].SectorCount;
    }

    private static void ValidateSliderValue(CapacityRange range, int androidGiB)
    {
        if (!range.IsInstallable)
        {
            throw new InvalidOperationException(
                range.RefusalReason ?? CoreLocalization.T("Install.LayoutNotInstallable"));
        }

        if (androidGiB < range.MinimumGiB || androidGiB > range.MaximumGiB)
        {
            throw new InvalidOperationException(CoreLocalization.T(
                "Install.AndroidCapacityOutOfRange", range.MinimumGiB, range.MaximumGiB, androidGiB));
        }
    }

    internal static long AlignUp(long value, long alignment)
    {
        long remainder = value % alignment;
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }

    internal static long AlignDown(long value, long alignment) => value - (value % alignment);

    internal static long PadFileToSector(string path, int sectorSize)
    {
        if (sectorSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sectorSize));
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        long padded = AlignUp(stream.Length, sectorSize);
        if (stream.Length != padded)
        {
            stream.SetLength(padded);
        }

        return padded;
    }

    private static string HashFile(string path)
    {
        using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            _ = sha.TransformBlock(buffer, 0, read, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexStringLower(sha.Hash!);
    }
}
