using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ArmadaInstaller.Core.Images;

/// <summary>One partition of the official image, located as absolute byte offsets in the decompressed stream.</summary>
public sealed record UpstreamPartitionRange(
    int MbrIndex,
    long StartByte,
    long LengthBytes,
    string Kind,
    string? FsUuidHex,
    string? VolumeLabel);

/// <summary>
/// Everything the installer records about one verified official <c>armada-YYYYMMDD.img.gz</c>:
/// the download hash, the three-partition MBR layout, the ESP identity and file inventory, and the
/// boot/root filesystem identity evidence. The source file is never modified.
/// </summary>
public sealed record UpstreamImageInfo(
    string FilePath,
    long GzLength,
    string GzSha256,
    long? DecompressedBytes,
    UpstreamPartitionRange Esp,
    UpstreamPartitionRange Boot,
    UpstreamPartitionRange Root,
    uint EspVolumeId,
    string EspVolumeLabel,
    IReadOnlyList<string> EspTopLevelEntries,
    long RootFsTotalBytes,
    string? Version);

/// <summary>
/// Streams an official Armada image through the gzip decompressor, verifies the archive integrity
/// and the verified three-partition MBR layout, and lifts the filesystem identity evidence the
/// install planner needs. Only the checked upstream layout is accepted; anything unexpected fails
/// with a readable error instead of being guessed at.
/// </summary>
public static class UpstreamImage
{
    private const int ImageSectorSize = 512;
    private const long BootLengthBytes = 1024L * 1024 * 1024;        // upstream BOOT_SIZE = 1 GiB
    // Plan evidence: the verified 20261109 official image root (MBR p3) is 56,330,207 sectors =
    // ~26.87 GiB by design. The 32 GiB ROOT_MIN is an install *planning* rule (enforced by
    // InstallPlanner capacity math), not an image layout rule; inspection must accept the
    // shipped layout as long as the root partition is at least ~26 GiB.
    private const long ImageRootMinimumBytes = 26L * 1024 * 1024 * 1024;
    private const long EspMaximumBytes = 511L * 1024 * 1024;
    private const long EspMinimumBytes = 400L * 1024 * 1024;
    private const long TrailingSlackBytes = 1024L * 1024;

    private static readonly string[] RequiredEspEntries = { "KERNEL", "DTBS", "LOADER", "OPENABL" };

    private static readonly Regex VersionRegex =
        new(@"armada-(?<version>\d{8})\.img\.gz\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string? VersionFromFileName(string path)
    {
        string name = Path.GetFileName(path);
        Match match = VersionRegex.Match(name);
        return match.Success ? match.Groups["version"].Value : null;
    }

    /// <summary>
    /// Inspects one official image. When <paramref name="expectedGzSha256"/> is given, the computed
    /// hash must equal it before any further parsing. When <paramref name="fullValidation"/> is set
    /// the decompressed stream is read to the end so the gzip trailer (compression integrity) is
    /// proven and the exact decompressed length is recorded.
    /// </summary>
    public static async Task<UpstreamImageInfo> InspectAsync(
        string gzPath,
        string? expectedGzSha256,
        bool fullValidation,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gzPath);
        if (!File.Exists(gzPath))
        {
            throw new FileNotFoundException("The official image file does not exist.", gzPath);
        }

        cancellationToken.ThrowIfCancellationRequested();

        string gzSha256 = await ComputeFileSha256Async(gzPath, progress, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(expectedGzSha256) &&
            !string.Equals(gzSha256, expectedGzSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The image file hash {gzSha256} does not match the expected official hash " +
                $"{expectedGzSha256}; refusing to use an unverified image.");
        }

        long gzLength = new FileInfo(gzPath).Length;

        await using FileStream source = new(
            gzPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        await using var gzip = new GZipStream(source, CompressionMode.Decompress);
        var stream = new CountingDecompressedStream(gzip);

        // ---- LBA0: the MBR and its three partition entries --------------------------------------
        byte[] lba0 = await ReadExactlyAsync(stream, ImageSectorSize, cancellationToken).ConfigureAwait(false);
        if (lba0[510] != 0x55 || lba0[511] != 0xAA)
        {
            throw new InvalidDataException("The image does not carry an MBR boot signature (0x55AA at LBA0).");
        }

        List<(int Index, uint StartSector, uint Sectors, byte Type)> entries = new();
        for (int index = 0; index < 4; index++)
        {
            int offset = 446 + index * 16;
            byte type = lba0[offset + 4];
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(lba0.AsSpan(offset + 8, 4));
            uint sectors = BinaryPrimitives.ReadUInt32LittleEndian(lba0.AsSpan(offset + 12, 4));
            if (type != 0 && sectors > 0)
            {
                entries.Add((index + 1, start, sectors, type));
            }
        }

        if (entries.Count != 3)
        {
            throw new InvalidDataException(
                $"The image MBR carries {entries.Count} partitions; the verified upstream layout has exactly 3.");
        }

        if (entries[0].Type == 0xEE)
        {
            throw new InvalidDataException(
                "The image MBR looks like a GPT protective layout; the official Armada image is a " +
                "three-partition MBR image.");
        }

        entries.Sort((left, right) => left.StartSector.CompareTo(right.StartSector));

        // NOTE: the sector counts are uint; every product is widened to long explicitly because a
        // uint * const-int expression would otherwise be evaluated in 32-bit arithmetic and wrap
        // for partitions larger than 8 GiB (the exact bug the real 20261109 image exposed).
        long espStartByte = (long)entries[0].StartSector * ImageSectorSize;
        long espBytes = (long)entries[0].Sectors * ImageSectorSize;
        long bootStartByte = (long)entries[1].StartSector * ImageSectorSize;
        long bootBytes = (long)entries[1].Sectors * ImageSectorSize;
        long rootStartByte = (long)entries[2].StartSector * ImageSectorSize;
        long rootBytes = (long)entries[2].Sectors * ImageSectorSize;

        if (bootStartByte != espStartByte + espBytes ||
            rootStartByte != bootStartByte + bootBytes)
        {
            throw new InvalidDataException("The image partitions are not contiguous; refusing an unexpected layout.");
        }

        if (espBytes < EspMinimumBytes || espBytes > EspMaximumBytes)
        {
            throw new InvalidDataException(
                $"The ESP partition is {espBytes} bytes; the verified upstream ESP is about 501 MiB " +
                $"(accepted range {EspMinimumBytes}..{EspMaximumBytes}).");
        }

        if (bootBytes != BootLengthBytes)
        {
            throw new InvalidDataException(
                $"The /boot partition is {bootBytes} bytes; the upstream installer always creates " +
                $"exactly {BootLengthBytes} bytes (1 GiB).");
        }

        if (rootBytes < ImageRootMinimumBytes)
        {
            throw new InvalidDataException(
                $"The root partition is {rootBytes} bytes, below the verified upstream image root " +
                $"minimum of {ImageRootMinimumBytes} bytes (~26 GiB; the 32 GiB rule applies to install " +
                $"planning, not image inspection). Parsed MBR: {DescribeEntries(entries)}.");
        }

        // ---- ESP: the FAT16 filesystem with the loader payload -----------------------------------
        stream.SeekTo(espStartByte);
        byte[] espImage = await ReadExactlyAsync(stream, espBytes, cancellationToken).ConfigureAwait(false);
        progress?.Report(stream.Absolute);

        Fat16Volume espVolume;
        try
        {
            // The official image ESP carries the mkfs.vfat default geometry for its 501 MiB size
            // (8 KiB clusters), not this installer's 16384-byte convention, so only the generic
            // FAT16 rules are enforced here.
            espVolume = Fat16Volume.Parse(espImage, enforceEspProfile: false);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidDataException(
                "The first image partition is not a valid FAT16 ESP: " + exception.Message,
                exception);
        }

        var topLevel = espVolume.ListRoot()
            .Select(entry => (entry.LongName.Length > 0 ? entry.LongName : entry.ShortName).ToUpperInvariant())
            .ToList();
        foreach (string required in RequiredEspEntries)
        {
            if (!topLevel.Any(name => name.StartsWith(required, StringComparison.Ordinal)))
            {
                throw new InvalidDataException(
                    $"The ESP root directory is missing '{required}'; the verified upstream ESP " +
                    "carries KERNEL, DTBS, LOADER and OPENABL.");
            }
        }

        // ---- /boot: the ext4 superblock ----------------------------------------------------------
        stream.SeekTo(bootStartByte + 1024);   // ext4 superblock starts 1024 bytes into the partition
        byte[] ext4Super = await ReadExactlyAsync(stream, 1024, cancellationToken).ConfigureAwait(false);
        ushort ext4Magic = BinaryPrimitives.ReadUInt16LittleEndian(ext4Super.AsSpan(0x38, 2));
        if (ext4Magic != 0xEF53)
        {
            throw new InvalidDataException("The second image partition does not carry an ext4 superblock.");
        }

        string bootUuid = Convert.ToHexString(ext4Super.AsSpan(0x68, 16));
        string bootLabel = ReadFixedString(ext4Super, 0x78, 16);

        // ---- root: the Btrfs superblock ----------------------------------------------------------
        stream.SeekTo(rootStartByte + 65536);  // btrfs primary superblock sits at byte 64 KiB
        byte[] btrfsSuper = await ReadExactlyAsync(stream, 4096, cancellationToken).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(btrfsSuper, 64, 8) != "_BHRfS_M")
        {
            throw new InvalidDataException("The third image partition does not carry a Btrfs superblock.");
        }

        string rootFsid = Convert.ToHexString(btrfsSuper.AsSpan(32, 16));
        long rootFsTotalBytes = BinaryPrimitives.ReadInt64LittleEndian(btrfsSuper.AsSpan(112, 8));

        // ---- optional full-stream validation -----------------------------------------------------
        long? decompressed = null;
        if (fullValidation)
        {
            byte[] buffer = new byte[1024 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                progress?.Report(stream.Absolute);
            }

            decompressed = stream.Absolute;

            long expectedEnd = rootStartByte + rootBytes;
            if (decompressed < expectedEnd || decompressed > expectedEnd + TrailingSlackBytes)
            {
                throw new InvalidDataException(
                    $"The decompressed image is {decompressed} bytes, but the partition table describes " +
                    $"{expectedEnd}; refusing an unexpected layout.");
            }
        }

        return new UpstreamImageInfo(
            Path.GetFullPath(gzPath),
            gzLength,
            gzSha256,
            decompressed,
            new UpstreamPartitionRange(entries[0].Index, espStartByte, espBytes, "esp-fat16", null, espVolume.VolumeLabel),
            new UpstreamPartitionRange(entries[1].Index, bootStartByte, bootBytes, "boot-ext4", bootUuid, bootLabel),
            new UpstreamPartitionRange(entries[2].Index, rootStartByte, rootBytes, "root-btrfs", rootFsid, null),
            espVolume.VolumeId,
            espVolume.VolumeLabel,
            topLevel,
            rootFsTotalBytes,
            VersionFromFileName(gzPath));
    }

    /// <summary>
    /// Copies one contiguous decompressed byte range of the image into a new file while computing
    /// its SHA-256. Used by the install executor to materialise the /boot and root payloads from
    /// the official archive without holding them in memory.
    /// </summary>
    public static async Task<ExtractedRange> ExtractRangeAsync(
        string gzPath,
        long startByte,
        long lengthBytes,
        string newOutputPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(newOutputPath))
        {
            throw new IOException($"The extraction target '{newOutputPath}' already exists.");
        }

        string? parent = Path.GetDirectoryName(Path.GetFullPath(newOutputPath));
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new IOException($"The extraction target '{newOutputPath}' requires an existing parent directory.");
        }

        await using FileStream source = new(
            gzPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        await using var gzip = new GZipStream(source, CompressionMode.Decompress);
        var stream = new CountingDecompressedStream(gzip);

        stream.SeekTo(startByte);

        await using var target = new FileStream(
            newOutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[1024 * 1024];
        long remaining = lengthBytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, buffer.Length);
            int read = await stream.ReadAsync(buffer.AsMemory(0, chunk), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new EndOfStreamException("The decompressed image ended inside the requested range.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            _ = sha.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
            progress?.Report(lengthBytes - remaining);
        }

        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return new ExtractedRange(newOutputPath, lengthBytes, Convert.ToHexStringLower(sha.Hash!));
    }

    public sealed record ExtractedRange(string Path, long LengthBytes, string Sha256);

    // ------------------------------------------------------------------ stream plumbing

    /// <summary>
    /// Forward-only wrapper over the gzip stream that tracks the absolute offset in the decompressed
    /// image so later structures can be located without seeking (gzip does not support seeks).
    /// </summary>
    private sealed class CountingDecompressedStream : Stream
    {
        private readonly Stream _inner;
        private long _absolute;

        public CountingDecompressedStream(Stream inner)
        {
            _inner = inner;
        }

        public long Absolute => _absolute;

        public void SeekTo(long absolute)
        {
            long delta = absolute - _absolute;
            if (delta < 0)
            {
                throw new InvalidDataException(
                    "The image layout is not sequential; gzip streams cannot be read backwards.");
            }

            SkipBytes(delta);
        }

        public void SkipBytes(long count)
        {
            byte[] scratch = new byte[64 * 1024];
            while (count > 0)
            {
                int chunk = (int)Math.Min(count, scratch.Length);
                int read = _inner.Read(scratch, 0, chunk);
                if (read <= 0)
                {
                    throw new EndOfStreamException(
                        "The decompressed image ended earlier than the layout requires.");
                }

                count -= read;
                _absolute += read;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            _absolute += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            _absolute += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, long count, CancellationToken cancellationToken)
    {
        var result = new byte[count];
        int offset = 0;
        while (offset < result.Length)
        {
            int read = await stream.ReadAsync(
                result.AsMemory(offset, result.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new EndOfStreamException(
                    "The decompressed image ended earlier than the layout requires.");
            }

            offset += read;
        }

        return result;
    }

    private static async Task<string> ComputeFileSha256Async(
        string path, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _ = sha.TransformBlock(buffer, 0, read, null, 0);
            total += read;
            progress?.Report(total);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexStringLower(sha.Hash!);
    }

    private static string ReadFixedString(byte[] buffer, int offset, int length)
    {
        int end = offset;
        while (end < offset + length && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(buffer, offset, end - offset);
    }

    /// <summary>
    /// Renders the parsed MBR entries as one diagnostic string so layout rejections carry the
    /// numbers that were actually read (index, type, first sector, sector count, byte length).
    /// </summary>
    private static string DescribeEntries(
        IReadOnlyList<(int Index, uint StartSector, uint Sectors, byte Type)> entries) =>
        string.Join(
            "; ",
            entries.Select(entry =>
                $"p{entry.Index}: type=0x{entry.Type:X2} first={entry.StartSector} " +
                $"sectors={entry.Sectors} bytes={(long)entry.Sectors * ImageSectorSize}"));
}
