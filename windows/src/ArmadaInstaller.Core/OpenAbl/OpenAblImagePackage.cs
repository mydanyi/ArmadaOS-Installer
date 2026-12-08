using System;
using System.IO;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Images;

namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>
/// One verified model/DTB and signed ABL payload lifted from an official Armada ESP.
/// All properties are get-only; ABL content is exposed as read-only memory owned by this record.
/// </summary>
public sealed record OpenAblImagePackage
{
    public const ushort NoPanelRotation = DtbInspector.NoPanelRotation;

    private readonly byte[] _ablBytes;

    private OpenAblImagePackage(
        string model,
        ushort rotation,
        ReadOnlySpan<byte> ablBytes,
        string ablSha256,
        string dtbPath,
        string ablPath,
        string ablSha256Path)
    {
        Model = model;
        Rotation = rotation;
        _ablBytes = ablBytes.ToArray();
        AblSha256 = ablSha256;
        DtbPath = dtbPath;
        AblPath = ablPath;
        AblSha256Path = ablSha256Path;
    }

    /// <summary>The exact UTF-8 root model, equal to the selected catalog DisplayName.</summary>
    public string Model { get; }

    /// <summary>0/90/180/270, or <see cref="NoPanelRotation"/> when OpenABL reports no usable rotation.</summary>
    public ushort Rotation { get; }

    /// <summary>The non-empty, sidecar-verified signed ABL ELF bytes.</summary>
    public ReadOnlyMemory<byte> AblBytes => _ablBytes;

    /// <summary>Computed SHA-256 of <see cref="AblBytes"/>, as 64 lowercase hexadecimal digits.</summary>
    public string AblSha256 { get; }

    public string DtbPath { get; }

    public string AblPath { get; }

    public string AblSha256Path { get; }

    /// <summary>
    /// Reads <c>dtbs/qcom/{DtbName}.dtb</c> and <c>openabl/{Soc}/abl_signed-{Soc}.elf</c>
    /// plus that ELF's <c>.sha256</c> sidecar. The DTB root model must ordinal-equal DisplayName.
    /// SM7750 deliberately follows this same rule and reads the image's SM7750-named copy directly.
    /// No filesystem outside the supplied ESP and no device is accessed.
    /// </summary>
    public static OpenAblImagePackage Load(
        Fat16Volume esp,
        ArmadaSupportedDevice device,
        string? expectedAblSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(esp);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(device.DisplayName);
        ValidateDtbName(device.DtbName);
        string soc = ValidateSoc(device.Soc);

        string dtbPath = $"dtbs/qcom/{device.DtbName}.dtb";
        string ablFileName = $"abl_signed-{soc}.elf";
        string ablPath = $"openabl/{soc}/{ablFileName}";
        string ablSha256Path = ablPath + ".sha256";

        DtbInspection dtb = DtbInspector.Inspect(esp.ReadFile(dtbPath), device.DisplayName);
        byte[] ablBytes = esp.ReadFile(ablPath);
        byte[] sidecar = esp.ReadFile(ablSha256Path);
        string ablSha256 = OpenAblPayload.Verify(ablBytes, sidecar, ablFileName);
        if (expectedAblSha256 is not null &&
            !string.Equals(ablSha256, expectedAblSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(CoreLocalization.T(
                "OpenAbl.ReleasePinMismatch", soc, ablSha256, expectedAblSha256));
        }

        return new OpenAblImagePackage(
            dtb.Model,
            dtb.Rotation,
            ablBytes,
            ablSha256,
            dtbPath,
            ablPath,
            ablSha256Path);
    }

    private static string ValidateSoc(string soc) => soc switch
    {
        "SM7750" or "SM8250" or "SM8550" or "SM8650" or "SM8750" => soc,
        _ => throw new InvalidDataException($"Unsupported OpenABL SoC directory name '{soc}'."),
    };

    private static void ValidateDtbName(string dtbName)
    {
        if (string.IsNullOrEmpty(dtbName) || dtbName is "." or ".." ||
            dtbName.IndexOf('/') >= 0 || dtbName.IndexOf('\\') >= 0 || dtbName.IndexOf('\0') >= 0)
        {
            throw new InvalidDataException($"Invalid OpenABL DTB basename '{dtbName}'.");
        }
    }
}
