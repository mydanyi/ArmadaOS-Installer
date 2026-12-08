using System;
using System.IO;
using System.Text;

namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>Validation for one signed ABL ELF and its official image SHA-256 sidecar.</summary>
internal static class OpenAblPayload
{
    private const int DigestBytes = 64;

    /// <summary>
    /// Requires a non-empty payload and exactly one official sidecar record:
    /// 64 ASCII hex digits, two spaces (Armada's printf "%s  %s"), the exact ELF basename,
    /// then an optional LF or CRLF.
    /// Returns the computed lowercase SHA-256; no digest is located by substring searching.
    /// </summary>
    internal static string Verify(
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> sidecar,
        string expectedFileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedFileName);
        if (payload.IsEmpty)
        {
            throw new InvalidDataException($"ABL payload '{expectedFileName}' is empty.");
        }

        int contentLength = sidecar.Length;
        if (contentLength > 0 && sidecar[contentLength - 1] == (byte)'\n')
        {
            contentLength--;
            if (contentLength > 0 && sidecar[contentLength - 1] == (byte)'\r')
            {
                contentLength--;
            }
        }

        long expectedLength = DigestBytes + 2L + expectedFileName.Length;
        if (contentLength != expectedLength || sidecar[DigestBytes] != (byte)' ' ||
            sidecar[DigestBytes + 1] != (byte)' ')
        {
            throw BadSidecar(expectedFileName);
        }

        string expectedHash = Encoding.ASCII.GetString(sidecar[..DigestBytes]);
        if (!Sha256Text.IsHex(expectedHash))
        {
            throw BadSidecar(expectedFileName);
        }

        ReadOnlySpan<byte> actualName = sidecar.Slice(DigestBytes + 2, contentLength - DigestBytes - 2);
        for (int index = 0; index < actualName.Length; index++)
        {
            char expected = expectedFileName[index];
            if (expected > 0x7F || actualName[index] != (byte)expected)
            {
                throw BadSidecar(expectedFileName);
            }
        }

        string actualHash = Sha256Text.Hex(payload);
        if (!Sha256Text.EqualsHex(actualHash, expectedHash))
        {
            throw new InvalidDataException(
                $"ABL payload '{expectedFileName}' SHA-256 is {actualHash}, " +
                $"but its sidecar requires {expectedHash}.");
        }

        return actualHash;
    }

    private static InvalidDataException BadSidecar(string expectedFileName) =>
        new($"Invalid SHA-256 sidecar for '{expectedFileName}'; expected exactly " +
            "'<64 hex digits>  <exact ELF basename>' (two spaces) with an optional LF or CRLF.");
}
