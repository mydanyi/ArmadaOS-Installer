// Adapted from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (EdlClient.cs / EdlEntry.cs serial helpers,
// GPL-3.0-or-later). Shared, unchanged serial rules for the EDL bus identity.

using System;
using System.Globalization;
using System.Linq;

namespace ArmadaInstaller.Core.Edl;

/// <summary>Strict EDL bus-serial rules shared by the entry and session layers.</summary>
public static class EdlSerial
{
    public const string EdlVid = "VID_05C6";
    public const string EdlPid = "PID_9008";
    public const int SerialHexLength = 8;

    /// <summary>Exactly eight hex digits (no trimming, no sign).</summary>
    public static bool IsBusSerialHex(string? value) =>
        value is { Length: SerialHexLength } && value.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Strict 8-hex bus serial: no trimming, and zero or broadcast serials are unusable.
    /// Returns the uppercased serial.
    /// </summary>
    public static string NormalizeBusSerial(string? value, string description)
    {
        if (!IsBusSerialHex(value))
        {
            throw new InvalidOperationException(
                $"The {description} '{value ?? "<none>"}' is not exactly {SerialHexLength} hex digits.");
        }

        string normalized = value!.ToUpperInvariant();

        if (string.Equals(normalized, "00000000", StringComparison.Ordinal) ||
            string.Equals(normalized, "FFFFFFFF", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The {description} '{value}' is not a usable EDL bus serial (zero or broadcast).");
        }

        return normalized;
    }

    /// <summary>Uppercase 8-hex serial derived from the decimal SoC serial Android reported.</summary>
    public static string ExpectedBusSerial(string? socSerial)
    {
        if (!uint.TryParse(socSerial, NumberStyles.None, CultureInfo.InvariantCulture, out uint value))
        {
            throw new InvalidOperationException(
                $"SoC serial '{socSerial ?? "<none>"}' is not an unsigned decimal 32-bit value.");
        }

        if (value == 0 || value == uint.MaxValue)
        {
            throw new InvalidOperationException(
                $"SoC serial '{socSerial}' is not a usable EDL bus serial (zero or broadcast).");
        }

        return value.ToString("X8", CultureInfo.InvariantCulture);
    }

    public static bool IsEdlInstance(string? deviceInstanceId) =>
        !string.IsNullOrEmpty(deviceInstanceId) &&
        deviceInstanceId.IndexOf(EdlVid, StringComparison.OrdinalIgnoreCase) >= 0 &&
        deviceInstanceId.IndexOf(EdlPid, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Extracts the serial from a description such as <c>QUSB_BULK_CID:045A_SN:C1D2E3F4</c>. Exactly one
    /// <c>SN:</c> label must exist and its value must be exactly eight hex digits; a missing, duplicated,
    /// short, long or non-hex value is unusable.
    /// </summary>
    public static string ParseEndpointBusSerial(string? description)
    {
        if (string.IsNullOrEmpty(description))
        {
            throw new InvalidOperationException(
                "An EDL endpoint reports no bus description, so the SoC serial cannot be proven.");
        }

        string[] tokens = description.Split('_');
        int labels = 0;
        string? value = null;

        foreach (string token in tokens)
        {
            if (token.StartsWith("SN:", StringComparison.OrdinalIgnoreCase))
            {
                labels++;
                value = token.Substring(3);
            }
        }

        if (labels != 1)
        {
            throw new InvalidOperationException(
                $"The EDL bus description '{description}' must contain exactly one SN: label, found {labels}.");
        }

        if (!IsBusSerialHex(value))
        {
            throw new InvalidOperationException(
                $"The EDL bus description '{description}' does not carry an exactly eight-digit hex serial.");
        }

        return value!.ToUpperInvariant();
    }
}
