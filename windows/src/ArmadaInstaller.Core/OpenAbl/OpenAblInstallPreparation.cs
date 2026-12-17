using System.Security.Cryptography;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>
/// Freeze the signed ABL and the changed type-4 banks of this device's Qualcomm UEFI store.
/// Keep the full store hashes even when no settings write is necessary.
/// </summary>
public sealed record OpenAblInstallPreparation(
    IReadOnlyList<InstallWriteItem> Writes,
    string Model,
    byte Language,
    ushort Rotation,
    string OriginalAblASha256,
    string OriginalAblBSha256,
    string OriginalSettingsSha256,
    string TargetSettingsSha256,
    int SettingsLun,
    long SettingsStartSector,
    long SettingsSectorCount)
{
    public OpenAblTargetSettings Target => OpenAblTargetSettings.ForInstall(Model, Language, Rotation);

    public static async Task<OpenAblInstallPreparation> PrepareAsync(
        DeviceSnapshot snapshot,
        OpenAblImagePackage package,
        EdlSession session,
        byte language,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrEmpty(workDirectory);
        if (!string.Equals(session.Binding.BusSerialHex, snapshot.SerialHex, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(session.Toolchain.Profile.ProfileId, snapshot.Profile.ProfileId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(CoreLocalization.T("OpenAbl.SessionChanged"));
        }

        LocatedPartition ablA = FindUnique(snapshot, "abl_a");
        LocatedPartition ablB = FindUnique(snapshot, "abl_b");
        LocatedPartition store = FindUnique(snapshot, "uefivarstore");
        int sectorSize = store.Lun.Geometry.SectorSize;
        long storeBytes = checked(store.Partition.SectorCount * sectorSize);
        if (sectorSize is not (512 or 4096) || storeBytes <= 0 || storeBytes > 16 * 1024 * 1024 ||
            storeBytes % UefiVarStoreFormat.PageSize != 0)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.VarStoreSizeInvalid", storeBytes));
        }

        if (ablA.Lun.Lun != ablB.Lun.Lun ||
            ablA.Lun.Geometry.SectorSize != ablB.Lun.Geometry.SectorSize)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.AblGeometryMismatch"));
        }

        int ablSectorSize = ablA.Lun.Geometry.SectorSize;
        byte[] ablBytes = package.AblBytes.ToArray();
        int ablPaddedLength = checked((int)AlignUp((uint)ablBytes.Length, (uint)ablSectorSize));
        byte[] ablPadded = new byte[ablPaddedLength];
        ablBytes.CopyTo(ablPadded, 0);
        if ((long)ablPaddedLength > ablA.Partition.SectorCount * ablSectorSize ||
            (long)ablPaddedLength > ablB.Partition.SectorCount * ablSectorSize)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.AblPayloadTooLarge"));
        }

        string ablPath = Path.Combine(workDirectory, "openabl-abl-padded.bin");
        await File.WriteAllBytesAsync(ablPath, ablPadded, cancellationToken).ConfigureAwait(false);
        string ablHash = Convert.ToHexStringLower(SHA256.HashData(ablPadded));
        var writes = new List<InstallWriteItem>
        {
            CreateWrite("openabl-abl-a", "OpenAbl.WriteAblA", ablA, ablPath, ablPaddedLength, ablHash),
            CreateWrite("openabl-abl-b", "OpenAbl.WriteAblB", ablB, ablPath, ablPaddedLength, ablHash),
        };

        long ablSectorCount = ablPaddedLength / ablSectorSize;
        byte[] originalAblA = await ReadStablePartitionAsync(
            session,
            ablA,
            ablSectorCount,
            Path.Combine(workDirectory, "openabl-abl-a-original.bin"),
            Path.Combine(workDirectory, "openabl-abl-a-stability.bin"),
            cancellationToken).ConfigureAwait(false);
        byte[] originalAblB = await ReadStablePartitionAsync(
            session,
            ablB,
            ablSectorCount,
            Path.Combine(workDirectory, "openabl-abl-b-original.bin"),
            Path.Combine(workDirectory, "openabl-abl-b-stability.bin"),
            cancellationToken).ConfigureAwait(false);
        string originalAblAHash = Convert.ToHexStringLower(SHA256.HashData(originalAblA));
        string originalAblBHash = Convert.ToHexStringLower(SHA256.HashData(originalAblB));

        byte[] original = await ReadStablePartitionAsync(
            session, store, store.Partition.SectorCount,
            Path.Combine(workDirectory, "openabl-uefivarstore-original.bin"),
            Path.Combine(workDirectory, "openabl-uefivarstore-stability.bin"),
            cancellationToken).ConfigureAwait(false);
        byte[] target = UefiVarStore.Rewrite(original, package.Model, language, package.Rotation);
        if (UefiVarStore.ReadTarget(target) != OpenAblTargetSettings.ForInstall(package.Model, language, package.Rotation))
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.TargetVerificationFailed"));
        }

        // Never program the PTBL or unrelated stores. Verify one bank before touching the other.
        foreach (UefiVarStoreBank bank in UefiVarStoreFormat.Parse(target).Banks)
        {
            int offset = bank.FirstDescriptorOffset;
            int length = bank.LastDescriptorOffset + UefiVarStoreFormat.PageSize - offset;
            var payload = target.AsMemory(offset, length);
            if (payload.Span.SequenceEqual(original.AsSpan(offset, length)))
            {
                continue;
            }

            string id = $"openabl-settings-{bank.Index}";
            string path = Path.Combine(workDirectory, id + ".bin");
            await File.WriteAllBytesAsync(path, payload, cancellationToken).ConfigureAwait(false);
            writes.Add(CreateWrite(id, "OpenAbl.WriteSettings", store, path, length,
                Convert.ToHexStringLower(SHA256.HashData(payload.Span)),
                checked(store.Partition.StartSector + offset / sectorSize)));
        }

        return new OpenAblInstallPreparation(
            writes.AsReadOnly(),
            package.Model,
            language,
            package.Rotation,
            originalAblAHash,
            originalAblBHash,
            Convert.ToHexStringLower(SHA256.HashData(original)),
            Convert.ToHexStringLower(SHA256.HashData(target)),
            store.Lun.Lun,
            store.Partition.StartSector,
            store.Partition.SectorCount);
    }

    private static async Task<byte[]> ReadStablePartitionAsync(
        EdlSession session,
        LocatedPartition located,
        long sectorCount,
        string originalPath,
        string stablePath,
        CancellationToken cancellationToken)
    {
        byte[] original = await ReadPartitionAsync(
            session, located, originalPath, sectorCount, cancellationToken).ConfigureAwait(false);
        byte[] stable = await ReadPartitionAsync(
            session, located, stablePath, sectorCount, cancellationToken).ConfigureAwait(false);
        if (!original.AsSpan().SequenceEqual(stable))
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.AblChanged", located.Partition.Name));
        }

        File.Delete(stablePath);
        return original;
    }

    private static async Task<byte[]> ReadPartitionAsync(
        EdlSession session,
        LocatedPartition located,
        string path,
        long sectorCount,
        CancellationToken cancellationToken)
    {
        await session.ReadAsync(
            located.Lun.Lun,
            located.Partition.StartSector,
            sectorCount,
            path,
            progress: null,
            logPrefix: null,
            cancellationToken).ConfigureAwait(false);
        return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static InstallWriteItem CreateWrite(
        string id,
        string descriptionKey,
        LocatedPartition located,
        string sourcePath,
        long lengthBytes,
        string sha256,
        long? startSector = null)
    {
        int sectorSize = located.Lun.Geometry.SectorSize;
        long first = startSector ?? located.Partition.StartSector;
        long count = sectorSize > 0 ? lengthBytes / sectorSize : 0;
        long relative = first - located.Partition.StartSector;
        if (lengthBytes <= 0 || sectorSize <= 0 || lengthBytes % sectorSize != 0 ||
            count > located.Partition.SectorCount || relative < 0 ||
            relative > located.Partition.SectorCount - count)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.WriteLengthInvalid", id));
        }

        return new InstallWriteItem(
            id,
            CoreLocalization.T(descriptionKey),
            located.Lun.Lun,
            first,
            count,
            sourcePath,
            lengthBytes,
            sha256);
    }

    private static LocatedPartition FindUnique(DeviceSnapshot snapshot, string name)
    {
        LocatedPartition[] matches = snapshot.Luns
            .SelectMany(lun => lun.Table.Partitions
                .Where(partition => string.Equals(partition.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(partition => new LocatedPartition(lun, partition)))
            .ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidDataException(CoreLocalization.T("OpenAbl.PartitionNotUnique", name, matches.Length));
        }

        return matches[0];
    }

    private static long AlignUp(long value, long alignment) => checked((value + alignment - 1) / alignment * alignment);

    private sealed record LocatedPartition(LunSnapshot Lun, GptPartition Partition);
}
