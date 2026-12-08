using System.Text.Json;
using ArmadaInstaller.Core.Edl;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class RecoveryPackageRealTests
{
    [Fact]
    public void Eighteen_public_recovery_packages_generate_nineteen_strict_install_templates()
    {
        string? root = Environment.GetEnvironmentVariable("ARMADA_RECOVERY_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return;
        }

        (string Directory, string Model)[] packages =
        {
            ("odin2-selected", "AYN Odin 2"),
            ("odin2mini-selected", "AYN Odin 2 Mini"),
            ("odin2portal-selected", "AYN Odin 2 Portal"),
            ("odin3portal-selected", "AYN Odin 3 Portal"),
            ("thor-selected", "AYN Thor"),
            ("rp6-selected", "Retroid Pocket 6"),
            ("rpduo-selected", "Retroid Pocket Duo"),
            ("rpn-selected", "Retroid Pocket Nova"),
            ("ayaneo-s", "AYANEO Pocket S 1K"),
            ("ayaneo-s", "AYANEO Pocket S 2K"),
            ("ayaneo-s2", "AYANEO Pocket S2"),
            ("ayaneo-ds", "AYANEO Pocket DS"),
            ("konkr-fit", "KONKR Pocket FIT"),
            ("konkr-fit-elite", "KONKR Pocket FIT Elite"),
            ("mangmi-air-y-pro", "MANGMI Air Y Pro"),
            ("mangmi-pocket-max", "MANGMI Pocket Max"),
            ("retroid-mini", "Retroid Pocket Mini"),
            ("retroid-rp5", "Retroid Pocket 5"),
            ("retroid-rp5-visionox", "Retroid Pocket 5 Visionox"),
        };
        var evidence = new List<object>();
        foreach ((string directory, string model) in packages)
        {
            ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices.Single(item =>
                item.DisplayName == model);
            DeviceProfile template = RecoveryProfileFactory.CreateFromFolder(
                device, Path.Combine(root, directory));
            Assert.True(template.IsLoaderTemplate);
            Assert.False(template.IsComplete);
            Assert.Equal(device.DisplayName, template.Model);
            Assert.Equal(device.Soc, template.Soc);
            Assert.Equal(6, template.Storage.LunCount);
            Assert.Equal(0, template.Storage.UserdataLun);
            Assert.Equal(0, template.AndroidInit.MiscLun);
            Assert.Equal(6, template.Storage.ExpectedSectorSizes.Count);
            Assert.All(template.Storage.ExpectedSectorSizes.Values, size => Assert.Equal(4096, size));
            DeviceLoaderMaterial loader = Assert.Single(template.Materials);
            Assert.True(loader.Bytes > 0);
            Assert.Equal(64, loader.Sha256.Length);
            evidence.Add(new
            {
                model,
                directory,
                profileId = template.ProfileId,
                loader = loader.RelativePath,
                loader.Bytes,
                loader.Sha256,
                lunCount = template.Storage.LunCount,
                userdataLun = template.Storage.UserdataLun,
                miscLun = template.AndroidInit.MiscLun,
                sectorSizes = template.Storage.ExpectedSectorSizes,
            });
        }

        Assert.Equal(19, evidence.Count);
        string? output = Environment.GetEnvironmentVariable("ARMADA_RECOVERY_EVIDENCE");
        if (!string.IsNullOrWhiteSpace(output))
        {
            File.WriteAllText(output, JsonSerializer.Serialize(evidence, new JsonSerializerOptions
            {
                WriteIndented = true,
            }) + Environment.NewLine);
        }
    }

    [Fact]
    public void Flip2_complete_lun_recovery_package_generates_a_strict_base_model_template()
    {
        string? root = Environment.GetEnvironmentVariable("ARMADA_RECOVERY_ROOT");
        string directory = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "retroid-flip2");
        if (!Directory.Exists(directory))
        {
            return;
        }

        ArmadaSupportedDevice device = ArmadaDeviceCatalog.Devices.Single(item =>
            item.DisplayName == "Retroid Pocket Flip2");
        DeviceProfile template = RecoveryProfileFactory.CreateFromFolder(device, directory);
        Assert.True(template.IsLoaderTemplate);
        Assert.False(template.IsComplete);
        Assert.Equal(device.DisplayName, template.Model);
        Assert.Equal(device.Soc, template.Soc);
        Assert.Equal(6, template.Storage.LunCount);
        Assert.Equal(0, template.Storage.UserdataLun);
        Assert.Equal(0, template.AndroidInit.MiscLun);
        Assert.Equal(6, template.Storage.ExpectedSectorSizes.Count);
        Assert.All(template.Storage.ExpectedSectorSizes.Values, size => Assert.Equal(4096, size));
        DeviceLoaderMaterial loader = Assert.Single(template.Materials);
        Assert.Equal(705808, loader.Bytes);
        Assert.Equal("4155cd565422dc00c95a35a9325c7b47f7b42213b1df487a9f2fd1e241111807", loader.Sha256);

        string? output = Environment.GetEnvironmentVariable("ARMADA_FLIP2_EVIDENCE");
        if (!string.IsNullOrWhiteSpace(output))
        {
            File.WriteAllText(output, JsonSerializer.Serialize(new
            {
                model = device.DisplayName,
                packageFormat = "complete-lun",
                profileId = template.ProfileId,
                loader = loader.RelativePath,
                loader.Bytes,
                loader.Sha256,
                lunCount = template.Storage.LunCount,
                userdataLun = template.Storage.UserdataLun,
                miscLun = template.AndroidInit.MiscLun,
                sectorSizes = template.Storage.ExpectedSectorSizes,
                sourceReview = template.SourceReview,
                variantBoundary = "The public package names the base Flip2 only; Visionox compatibility is not claimed.",
            }, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        }
    }
}
