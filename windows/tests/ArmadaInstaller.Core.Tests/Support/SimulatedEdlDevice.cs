using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace ArmadaInstaller.Core.Tests.Support;

/// <summary>One observed device-side command; the tests assert on these records.</summary>
public sealed record SimulatedDeviceCommand(
    string Op,
    int Lun,
    long StartSector,
    long SectorCount,
    long ByteCount,
    string? Path,
    bool Accepted);

/// <summary>
/// Sparse page storage for one simulated LUN: untouched space reads as the fill byte, so a
/// multi-GiB userdata LUN costs no memory until something is actually written to it.
/// </summary>
internal sealed class SparseLun
{
    public const int PageSize = 64 * 1024;

    public SparseLun(int sectorSize, long totalSectors, byte fill)
    {
        SectorSize = sectorSize;
        TotalSectors = totalSectors;
        Fill = fill;
    }

    public int SectorSize { get; }

    public long TotalSectors { get; }

    public byte Fill { get; }

    public long SizeBytes => checked(TotalSectors * SectorSize);

    public Dictionary<long, byte[]> Pages { get; } = new();

    public void ReadBytes(long byteOffset, byte[] target)
    {
        long remaining = target.Length;
        long position = byteOffset;
        int targetOffset = 0;
        while (remaining > 0)
        {
            long pageIndex = Math.DivRem(position, PageSize, out long pageOffset);
            int chunk = (int)Math.Min(remaining, PageSize - pageOffset);
            if (Pages.TryGetValue(pageIndex, out byte[]? page))
            {
                Array.Copy(page, pageOffset, target, targetOffset, chunk);
            }
            else
            {
                Array.Fill(target, Fill, targetOffset, chunk);
            }

            position += chunk;
            targetOffset += chunk;
            remaining -= chunk;
        }
    }

    public void WriteBytes(long byteOffset, byte[] payload)
    {
        long remaining = payload.Length;
        long position = byteOffset;
        int sourceOffset = 0;
        while (remaining > 0)
        {
            long pageIndex = Math.DivRem(position, PageSize, out long pageOffset);
            int chunk = (int)Math.Min(remaining, PageSize - pageOffset);
            if (!Pages.TryGetValue(pageIndex, out byte[]? page))
            {
                page = new byte[PageSize];
                Array.Fill(page, Fill);
                Pages[pageIndex] = page;
            }

            Array.Copy(payload, sourceOffset, page, pageOffset, chunk);
            position += chunk;
            sourceOffset += chunk;
            remaining -= chunk;
        }
    }

    /// <summary>Erases a byte range back to the untouched fill state.</summary>
    public void EraseBytes(long byteOffset, long byteCount)
    {
        long firstPage = byteOffset / PageSize;
        long lastPage = (byteOffset + byteCount - 1) / PageSize;
        for (long page = firstPage; page <= lastPage; page++)
        {
            Pages.Remove(page);
        }
    }
}

/// <summary>
/// An in-memory sparse UFS device standing in for the real 9008 target. The simulated runner
/// mutates only this device, and the tests inspect its command log, so every assertion about
/// "what reached the device" is grounded in the same state the session layer produced.
/// </summary>
public sealed class SimulatedEdlDevice
{
    public const int LunCount = 6;

    private readonly Dictionary<int, SparseLun> _luns = new();
    private readonly object _gate = new();

    public SimulatedEdlDevice(string serialHex, string hardwareIdHex)
    {
        SerialHex = serialHex.ToUpperInvariant();
        HardwareIdHex = hardwareIdHex.ToUpperInvariant();
        InEdlMode = true;
    }

    public string SerialHex { get; }

    public string HardwareIdHex { get; }

    /// <summary>True while the device sits in 9008; a reset or a simulated unplug clears it.</summary>
    public bool InEdlMode { get; set; }

    /// <summary>Readback corruption injection: (lun, startSector, sectorCount) -> replacement bytes.</summary>
    public Dictionary<(int Lun, long Start, long Count), byte[]> ReadbackOverrides { get; } = new();

    /// <summary>Every accepted device-side command, in order.</summary>
    public List<SimulatedDeviceCommand> Commands { get; } = new();

    public int WriteCommandCount => Commands.Count(command => command.Op == "write-sector" && command.Accepted);

    public void AddLun(int lun, int sectorSize, long totalSectors, byte fill = 0x00)
    {
        if (lun < 0 || lun >= LunCount)
        {
            throw new ArgumentOutOfRangeException(nameof(lun));
        }

        _luns[lun] = new SparseLun(sectorSize, totalSectors, fill);
    }

    public (int SectorSize, long TotalSectors) Geometry(int lun) =>
        _luns.TryGetValue(lun, out var geometry)
            ? (geometry.SectorSize, geometry.TotalSectors)
            : throw new InvalidOperationException($"LUN {lun} does not exist on the simulated device.");

    public byte[] ReadSectors(int lun, long startSector, long sectorCount)
    {
        lock (_gate)
        {
            SparseLun storage = RequireLun(lun);
            long byteStart = checked(startSector * storage.SectorSize);
            long byteCount = checked(sectorCount * storage.SectorSize);
            ValidateRange(storage, byteStart, byteCount);

            if (ReadbackOverrides.TryGetValue((lun, startSector, sectorCount), out byte[]? replacement))
            {
                return (byte[])replacement.Clone();
            }

            byte[] result = new byte[byteCount];
            storage.ReadBytes(byteStart, result);
            return result;
        }
    }

    public void WriteSectors(int lun, long startSector, byte[] payload)
    {
        lock (_gate)
        {
            SparseLun storage = RequireLun(lun);
            long byteStart = checked(startSector * storage.SectorSize);
            ValidateRange(storage, byteStart, payload.Length);
            storage.WriteBytes(byteStart, payload);
        }
    }

    public void EraseSectors(int lun, long startSector, long sectorCount)
    {
        lock (_gate)
        {
            SparseLun storage = RequireLun(lun);
            long byteStart = checked(startSector * storage.SectorSize);
            long byteCount = checked(sectorCount * storage.SectorSize);
            ValidateRange(storage, byteStart, byteCount);
            storage.EraseBytes(byteStart, byteCount);
        }
    }

    public void FillBytes(int lun, long byteOffset, byte[] payload)
    {
        lock (_gate)
        {
            SparseLun storage = RequireLun(lun);
            if (byteOffset < 0 || byteOffset + payload.Length > storage.SizeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(byteOffset));
            }

            storage.WriteBytes(byteOffset, payload);
        }
    }

    public int TouchedPageCount(int lun)
    {
        lock (_gate)
        {
            return RequireLun(lun).Pages.Count;
        }
    }

    public static string Sha256(byte[] data)
    {
        return Convert.ToHexStringLower(SHA256.HashData(data));
    }

    private SparseLun RequireLun(int lun)
    {
        if (!InEdlMode)
        {
            throw new InvalidOperationException("The simulated device is not in 9008 mode.");
        }

        return _luns.TryGetValue(lun, out SparseLun? storage)
            ? storage
            : throw new InvalidOperationException($"LUN {lun} does not exist on the simulated device.");
    }

    private static void ValidateRange(SparseLun storage, long byteStart, long byteCount)
    {
        if (byteStart < 0 || byteCount < 0 || byteStart + byteCount > storage.SizeBytes)
        {
            throw new InvalidOperationException(
                $"The range at byte {byteStart} ({byteCount} bytes) is outside the " +
                $"{storage.SizeBytes}-byte LUN.");
        }
    }
}
