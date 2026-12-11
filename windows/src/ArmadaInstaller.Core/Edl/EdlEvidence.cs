// Adapted from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/EdlClient.cs evidence
// records, GPL-3.0-or-later).

using System;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// Geometry of one explicitly requested LUN, as reported inside the DEBUG-prefixed Firehose
/// <c>storage_info</c> payload. <see cref="TotalSectors"/> is <c>total_blocks</c> (sectors, not bytes) and
/// <see cref="SectorSize"/> is the reported logical <c>block_size</c> for that same LUN context.
/// <para>
/// Geometry applies only to the probed LUN. UFS product, serial and firmware fields do not identify
/// the bound USB endpoint.
/// </para>
/// </summary>
public sealed record EdlGeometry(int Lun, int SectorSize, long TotalSectors);

/// <summary>
/// Evidence of one successful probe. <see cref="BusSerialHex"/> is the 8-digit hex serial of the endpoint
/// the client actually selected; <see cref="SaharaSerialHex"/> and <see cref="HardwareId"/> are present only
/// when the initial loader upload proved them.
/// <para>
/// Exit code 0 and the transport and probe markers establish probe success, not write readiness.
/// </para>
/// </summary>
public sealed record EdlProbeEvidence(
    EdlGeometry Geometry,
    string BusSerialHex,
    string? SaharaSerialHex,
    string? HardwareId,
    ProcessResult Command);

/// <summary>
/// Evidence of one completed sector read. <see cref="Length"/> and <see cref="Sha256"/> are computed from the
/// file the client actually wrote and length-checked against <c>SectorCount * SectorSize</c>; the rounded size
/// printed in the tool log is not trusted. <see cref="FilePath"/> is the caller-supplied new path.
/// </summary>
public sealed record EdlReadEvidence(
    EdlGeometry Geometry,
    long StartSector,
    long SectorCount,
    string FilePath,
    long Length,
    string Sha256,
    ProcessResult Command);

/// <summary>
/// Caller-declared file evidence for a write. The client still reopens the path and rechecks length and
/// SHA-256 immediately before running the command, so this record is a claim to verify, not authority.
/// </summary>
public sealed record VerifiedEdlFile(string Path, long Length, string Sha256);

/// <summary>
/// Evidence of one acknowledged sector write. <see cref="Length"/> and <see cref="Sha256"/> describe the
/// bytes the client verified immediately before invoking the tool.
/// <para>
/// A successful write means the Firehose program operation was acknowledged ("final ACK received"). It is
/// never readback verification, and no implicit read-back or retry is performed.
/// </para>
/// </summary>
public sealed record EdlWriteEvidence(
    EdlGeometry Geometry,
    long StartSector,
    long SectorCount,
    long Length,
    string Sha256,
    ProcessResult Command);

/// <summary>
/// Independent readback of the sector range matched both the expected file length and SHA-256.
/// </summary>
public sealed record EdlReadbackEvidence(
    EdlGeometry Geometry,
    long StartSector,
    long SectorCount,
    long Length,
    string ExpectedSha256,
    string ActualSha256,
    EdlWriteEvidence Write,
    EdlReadEvidence Readback)
{
    public bool Verified => string.Equals(ExpectedSha256, ActualSha256, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Evidence of one acknowledged sector erase. <see cref="Command"/> is the single Firehose erase
/// invocation; the result only establishes that the erase command was acknowledged, never that the
/// sectors were verified or read back.
/// </summary>
public sealed record EdlEraseEvidence(
    EdlGeometry Geometry,
    long StartSector,
    long SectorCount,
    ProcessResult Command);

/// <summary>
/// Evidence of one accepted reset. <see cref="CommandAccepted"/> means the Firehose power command was sent
/// and acknowledged; it does not mean Android booted or Recovery was entered.
/// </summary>
public sealed record EdlResetEvidence(bool CommandAccepted, ProcessResult Command);
