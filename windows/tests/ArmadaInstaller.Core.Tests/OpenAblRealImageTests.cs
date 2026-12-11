using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.OpenAbl;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class OpenAblRealImageTests
{
    private const string Official20261109Sha256 =
        "5e27e294ba73bda74c09d4b1b7b3913c497f1640d63dd961e138ba98f6712d9f";

    [Fact]
    public async Task Real_image_loads_expected_models_and_verifies_every_soc_abl_payload()
    {
        string? imagePath = Environment.GetEnvironmentVariable("ARMADA_REAL_IMAGE");
        string? expectedSha = Environment.GetEnvironmentVariable("ARMADA_REAL_IMAGE_SHA");
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return;
        }

        string directory = Path.Combine(Path.GetTempPath(), "armada-openabl-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            UpstreamImageInfo image = await UpstreamImage.InspectAsync(
                imagePath, expectedSha, fullValidation: false, null, CancellationToken.None);
            string espPath = Path.Combine(directory, "esp.img");
            await UpstreamImage.ExtractRangeAsync(
                image.FilePath,
                image.Esp.StartByte,
                image.Esp.LengthBytes,
                espPath,
                null,
                CancellationToken.None);
            Fat16Volume esp = Fat16Volume.Parse(
                await File.ReadAllBytesAsync(espPath, CancellationToken.None),
                enforceEspProfile: false);

            bool isOfficial20261109 = string.Equals(
                image.GzSha256, Official20261109Sha256, StringComparison.OrdinalIgnoreCase);

            var packages = new List<OpenAblImagePackage>();
            foreach (ArmadaSupportedDevice device in ArmadaDeviceCatalog.Devices)
            {
                if (isOfficial20261109 && device.DtbName == "qcs8550-ayaneo-pocketsmini")
                {
                    continue;
                }

                OpenAblImagePackage package = OpenAblImagePackage.Load(
                    esp, device, OpenAblReleasePins.RequireSha256(device.Soc));
                Assert.Equal(device.DisplayName, package.Model);
                Assert.Equal($"dtbs/qcom/{device.DtbName}.dtb", package.DtbPath);
                Assert.Equal($"openabl/{device.Soc}/abl_signed-{device.Soc}.elf", package.AblPath);
                Assert.False(package.AblBytes.IsEmpty);
                Assert.Equal(64, package.AblSha256.Length);
                Assert.True(package.Rotation == OpenAblImagePackage.NoPanelRotation ||
                    package.Rotation % 90 == 0 && package.Rotation <= 270);
                packages.Add(package);
            }

            Assert.Equal(isOfficial20261109 ? 29 : 30, packages.Count);
            foreach (IGrouping<string, OpenAblImagePackage> group in packages.GroupBy(package =>
                         package.AblPath.Split('/')[1]))
            {
                Assert.Single(group.Select(package => package.AblSha256).Distinct(StringComparer.Ordinal));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
