// Ported from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/Sha256Text.cs, GPL-3.0-or-later).
using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace ArmadaInstaller.Core;

/// <summary>
/// Formats SHA-256 digests as 64 lowercase hex digits and compares digest text case-insensitively.
/// </summary>
internal static class Sha256Text
{
    /// <summary>Exactly 64 ASCII hex characters: the only accepted digest text length.</summary>
    internal const int HexLength = 64;

    private const int BufferSize = 81920;

    /// <summary>SHA-256 of <paramref name="data"/>, lowercase 64-hex.</summary>
    internal static string Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>
    /// SHA-256 of the bytes from the stream's current position to its end, lowercase 64-hex, computed
    /// incrementally with the BCL hash. The stream stays open, is left at its end and stays owned by the
    /// caller. Cancellation is observed before the first read and after every chunk, so a token cancelled
    /// during the first read stops before the end of the stream.
    /// </summary>
    internal static string HexOfStream(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int read = stream.Read(buffer, 0, BufferSize);
                if (read == 0)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// True only for exactly 64 ASCII hex digits. With <paramref name="lowercaseOnly"/> the uppercase
    /// A-F digits are rejected too. Null and every other length are false; the text is never trimmed.
    /// </summary>
    internal static bool IsHex(string? value, bool lowercaseOnly = false)
    {
        if (value is null || value.Length != HexLength)
        {
            return false;
        }

        foreach (char character in value)
        {
            bool isHex = lowercaseOnly
                ? character is >= '0' and <= '9' or >= 'a' and <= 'f'
                : character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Ordinal, case-insensitive comparison of two digest strings. The shape is not validated: null equals
    /// null, empty equals empty, and any other pair only compares its text.
    /// </summary>
    internal static bool EqualsHex(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
