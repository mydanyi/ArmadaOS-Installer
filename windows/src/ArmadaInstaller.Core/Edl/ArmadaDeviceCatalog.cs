using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// One device in Armada OS's official support matrix. This is deliberately separate from
/// <see cref="DeviceProfile"/>: official Armada support does not prove that this Windows prototype
/// has a reviewed Sahara hardware id, loader, storage geometry and partition layout.
/// </summary>
public sealed class ArmadaSupportedDevice
{
    internal ArmadaSupportedDevice(
        string displayName,
        string soc,
        string dtbName,
        params string[] androidModels)
    {
        DisplayName = displayName;
        Soc = soc;
        DtbName = dtbName;
        AndroidModels = new ReadOnlyCollection<string>(
            new[] { displayName }.Concat(androidModels).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>Exact root <c>model</c> string that OpenABL reads from this device's DTB.</summary>
    public string DisplayName { get; }

    /// <summary>OpenABL-facing SoC name, normalized from the DTB compatible strings.</summary>
    public string Soc { get; }

    /// <summary>DTB basename below <c>dtbs/qcom</c> in the verified official Armada image.</summary>
    public string DtbName { get; }

    /// <summary>
    /// Exact Android <c>ro.product.model</c> aliases reviewed for this row. Matching is
    /// case-insensitive but otherwise exact: no trimming, punctuation removal or fuzzy matching.
    /// </summary>
    public IReadOnlyList<string> AndroidModels { get; }

    public bool MatchesAndroidModel(string? model) =>
        model is not null && AndroidModels.Contains(model, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The exact OpenABL model menu exposed by verified Armada images. OpenABL v1.2 scans
/// dtbs/qcom/*.dtb and displays each DTB root model; these 30 names include panel and control-layout
/// variants. The Freedom tablet profile catalog is not an input and must never be presented as one.
/// </summary>
public static class ArmadaDeviceCatalog
{
    public const string OfficialSupportUrl = "https://armadaos.dev/devices/supported-devices/";

    private static readonly ArmadaSupportedDevice[] Entries =
    {
        new("AYANEO Pocket ACE", "SM8550", "qcs8550-ayaneo-pocketace", "Pocket ACE"),
        new("AYANEO Pocket DMG", "SM8550", "qcs8550-ayaneo-pocketdmg", "Pocket DMG"),
        new("AYANEO Pocket DS", "SM8550", "qcs8550-ayaneo-pocketds", "Pocket DS"),
        new("AYANEO Pocket EVO", "SM8550", "qcs8550-ayaneo-pocketevo", "Pocket EVO"),
        new("AYANEO Pocket MICRO 2", "SM8250", "sm8250-ayaneo-pocket-micro2", "Pocket MICRO 2"),
        new("AYANEO Pocket S 1K", "SM8550", "qcs8550-ayaneo-pockets1k", "Pocket S 1K"),
        new("AYANEO Pocket S 2K", "SM8550", "qcs8550-ayaneo-pockets2k", "Pocket S 2K"),
        new("AYANEO Pocket S Mini", "SM8550", "qcs8550-ayaneo-pocketsmini", "Pocket S mini"),
        new("AYANEO Pocket S2", "SM8650", "sm8650-ayaneo-ps2", "Pocket S2"),

        // AYN's compact aliases agree with the Armada DTS and AYN recovery-package device names.
        // Odin3 is also the exact Android value in the reported rejection; do not fuzzy-match it.
        new("AYN Odin 2", "SM8550", "qcs8550-ayn-odin2", "Odin2"),
        new("AYN Odin 2 Mini", "SM8550", "qcs8550-ayn-odin2mini", "Odin2Mini"),
        new("AYN Odin 2 Portal", "SM8550", "qcs8550-ayn-odin2portal", "Odin2Portal"),
        new("AYN Odin 3", "SM8750", "cq8725s-ayn-odin3", "Odin3"),
        new("AYN Odin 3 Portal", "SM8750", "cq8725s-ayn-odin3portal", "Odin3Portal"),
        new("AYN Thor", "SM8550", "qcs8550-ayn-thor", "Thor"),
        new("AYN Thor Lite", "SM8250", "sm8250-ayn-thorlite", "ThorLite"),

        // Keep the former web-page labels as aliases, but expose OpenABL's exact model names.
        new("KONKR Pocket FIT", "SM8650", "sm8650-konkr-pf",
            "KONKR Pocket FIT (G3 Gen 3)", "Pocket FIT (G3 Gen 3)"),
        new("KONKR Pocket FIT Elite", "SM8750", "sm8750-konkr-pf-elite",
            "KONKR Pocket FIT (8 Elite)", "Pocket FIT (8 Elite)"),

        new("MANGMI Air Y Pro", "SM8250", "sm8250-mangmi-air-y-pro", "MANGMI AIR Y Pro (8 GB)"),
        new("MANGMI Pocket Max", "SM8250", "sm8250-mangmi-pocket-max", "Pocket Max"),

        new("Retroid Pocket 5", "SM8250", "sm8250-retroidpocket-rp5", "Pocket 5"),
        new("Retroid Pocket 5 Visionox", "SM8250", "sm8250-retroidpocket-rp5-visionox"),
        new("Retroid Pocket 6", "SM8550", "qcs8550-retroidpocket-rp6", "Pocket 6"),
        new("Retroid Pocket 6 TOP-DPAD", "SM8550", "qcs8550-retroidpocket-rp6-top-dpad"),
        new("Retroid Pocket Duo", "SM7750", "sm7750-retroidpocket-duo", "Pocket Duo"),
        new("Retroid Pocket Flip2", "SM8250", "sm8250-retroidpocket-flip2",
            "Retroid Pocket Flip 2", "Pocket Flip 2"),
        new("Retroid Pocket Flip2 Visionox", "SM8250", "sm8250-retroidpocket-flip2-visionox"),
        new("Retroid Pocket Mini", "SM8250", "sm8250-retroidpocket-rpmini", "Pocket Mini"),
        new("Retroid Pocket Mini V2", "SM8250", "sm8250-retroidpocket-rpminiv2", "Pocket Mini V2"),
        new("Retroid Pocket Nova", "SM8550", "qcs8550-retroidpocket-rpnova", "Pocket Nova"),
    };

    public static IReadOnlyList<ArmadaSupportedDevice> Devices { get; } =
        new ReadOnlyCollection<ArmadaSupportedDevice>(Entries);

    /// <summary>Resolves one exact, reviewed Android model alias; unknown aliases return null.</summary>
    public static ArmadaSupportedDevice? FindByAndroidModel(string? model)
    {
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        ArmadaSupportedDevice[] matches = Entries.Where(entry => entry.MatchesAndroidModel(model)).ToArray();
        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                $"Android model alias '{model}' is assigned to more than one Armada support-matrix row.");
        }

        return matches.SingleOrDefault();
    }

    /// <summary>
    /// Selects exactly one complete EDL profile whose model is an explicit alias of this official
    /// device. A missing profile returns null; ambiguous profile aliases are rejected.
    /// </summary>
    public static DeviceProfile? FindCompleteProfile(
        ArmadaSupportedDevice device,
        IEnumerable<DeviceProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(profiles);

        DeviceProfile[] matches = profiles
            .Where(profile => profile.IsComplete && device.MatchesAndroidModel(profile.Model))
            .ToArray();
        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                $"Armada device '{device.DisplayName}' has more than one complete EDL profile; " +
                "automatic selection requires exactly one.");
        }

        return matches.SingleOrDefault();
    }

    /// <summary>
    /// Finds one model-matched loader/layout template. A template has all static loader and storage rules
    /// but may defer its full hardware id to the live Sahara identify performed before loader upload.
    /// </summary>
    public static DeviceProfile? FindProfileTemplate(
        ArmadaSupportedDevice device,
        IEnumerable<DeviceProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(profiles);
        DeviceProfile[] matches = profiles
            .Where(profile => profile.IsLoaderTemplate && device.MatchesAndroidModel(profile.Model))
            .ToArray();
        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                $"Armada device '{device.DisplayName}' has more than one EDL loader template; " +
                "automatic selection requires exactly one.");
        }

        return matches.SingleOrDefault();
    }

    /// <summary>Allows exact test-profile matching and exact aliases of the same official device.</summary>
    public static bool IsSameDeviceModel(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return true;
        }

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ArmadaSupportedDevice? leftDevice = FindByAndroidModel(left);
        return leftDevice is not null && ReferenceEquals(leftDevice, FindByAndroidModel(right));
    }
}
