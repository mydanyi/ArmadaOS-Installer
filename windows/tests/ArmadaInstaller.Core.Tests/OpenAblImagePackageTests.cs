using System;
using System.IO;
using System.Linq;
using System.Text;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class OpenAblImagePackageTests
{
    [Theory]
    [InlineData("Retroid Pocket Duo")]
    [InlineData("Retroid Pocket Duo Lite Plus")]
    public void Load_uses_sm7750_named_copy_and_returns_verified_immutable_result(string model)
    {
        ArmadaSupportedDevice device = Sm7750Device(model);
        byte[] dtb = SyntheticFdt.Root(device.DisplayName)
            .BeginNode("panel@0")
            .Property("rotation", 270UL)
            .EndNode()
            .EndNode()
            .Build();
        byte[] payload = { 0x7F, 0x45, 0x4C, 0x46, 0x53, 0x4D, 0x37, 0x37, 0x35, 0x30 };
        Fat16Volume esp = CreateEsp(device, dtb, payload, sidecarText: null);

        OpenAblImagePackage package = OpenAblImagePackage.Load(esp, device, Sha256Text.Hex(payload));

        Assert.Equal(device.DisplayName, package.Model);
        Assert.Equal((ushort)270, package.Rotation);
        Assert.Equal(payload, package.AblBytes.ToArray());
        Assert.Equal(Sha256Text.Hex(payload), package.AblSha256);
        Assert.Equal($"dtbs/qcom/{device.DtbName}.dtb", package.DtbPath);
        Assert.Equal("openabl/SM7750/abl_signed-SM7750.elf", package.AblPath);
        Assert.Equal("openabl/SM7750/abl_signed-SM7750.elf.sha256", package.AblSha256Path);
    }

    [Fact]
    public void Load_rejects_a_dtb_whose_root_model_is_not_the_selected_display_name()
    {
        ArmadaSupportedDevice device = Sm7750Device();
        byte[] dtb = SyntheticFdt.Root("Not the selected model").EndNode().Build();
        byte[] payload = { 1, 2, 3 };
        Fat16Volume esp = CreateEsp(device, dtb, payload, sidecarText: null);

        Assert.Throws<InvalidDataException>(() => OpenAblImagePackage.Load(esp, device));
    }

    [Fact]
    public void Load_rejects_a_bad_sidecar_from_the_selected_soc_directory()
    {
        ArmadaSupportedDevice device = Sm7750Device();
        byte[] dtb = SyntheticFdt.Root(device.DisplayName).EndNode().Build();
        byte[] payload = { 4, 5, 6 };
        Fat16Volume esp = CreateEsp(
            device,
            dtb,
            payload,
            $"{new string('0', 64)}  abl_signed-SM7750.elf\n");

        Assert.Throws<InvalidDataException>(() => OpenAblImagePackage.Load(esp, device));
    }

    [Fact]
    public void Load_rejects_a_matching_image_sidecar_that_disagrees_with_the_upstream_release_pin()
    {
        ArmadaSupportedDevice device = Sm7750Device();
        byte[] dtb = SyntheticFdt.Root(device.DisplayName).EndNode().Build();
        byte[] payload = { 7, 8, 9 };
        Fat16Volume esp = CreateEsp(device, dtb, payload, sidecarText: null);

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() =>
            OpenAblImagePackage.Load(esp, device, new string('0', 64)));
        Assert.Contains("Release", failure.Message, StringComparison.Ordinal);
    }

    private static Fat16Volume CreateEsp(
        ArmadaSupportedDevice device,
        byte[] dtb,
        byte[] payload,
        string? sidecarText)
    {
        string hash = Sha256Text.Hex(payload);
        sidecarText ??= $"{hash}  abl_signed-{device.Soc}.elf\n";

        byte[] image = Fat16Format.Format(
            2 * 1024 * 1024, 512, 16384, "ARMADA", 0x0AB10001);
        Fat16Format.WriteFile(image, $"dtbs/qcom/{device.DtbName}.dtb", dtb);
        Fat16Format.WriteFile(image, $"openabl/{device.Soc}/abl_signed-{device.Soc}.elf", payload);
        Fat16Format.WriteFile(
            image,
            $"openabl/{device.Soc}/abl_signed-{device.Soc}.elf.sha256",
            Encoding.ASCII.GetBytes(sidecarText));
        return Fat16Volume.Parse(image, enforceEspProfile: false);
    }

    private static ArmadaSupportedDevice Sm7750Device(string model = "Retroid Pocket Duo") =>
        ArmadaDeviceCatalog.Devices.Single(device => device.Soc == "SM7750" && device.DisplayName == model);
}
