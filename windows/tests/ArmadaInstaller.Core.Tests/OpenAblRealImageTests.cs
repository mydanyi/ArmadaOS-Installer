using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Install;
using System.Text;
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

            if (isOfficial20261109)
            {
                const string entry = "loader/entries/armada-ostree-1.conf";
                Assert.Equal(28_841_062_400L, image.RootFsTotalBytes);
                Assert.Equal("5CA1D36F394644E0930D12C39DCD4242", image.Root.FsUuidHex);
                string original = Encoding.UTF8.GetString(esp.ReadFile(entry));
                Assert.Contains("root=UUID=5ca1d36f-3946-44e0-930d-12c39dcd4242 ", original);
                Assert.DoesNotContain("systemd.wants=systemd-growfs@var.service", original);
                byte[] target = RootGrowth.RebuildEsp(esp, image.Root.FsUuidHex, InstallConstants.EspBytes, 4096, out var entries);
                Assert.Equal(entry, Assert.Single(entries), ignoreCase: true);
                Fat16Volume rebuilt = Fat16Volume.Parse(target, enforceEspProfile: false);
                Assert.Equal(esp.VolumeId, rebuilt.VolumeId);
                Assert.Equal(4096, rebuilt.BytesPerSector);
                Assert.Equal(original.Replace("\nlinux ", " systemd.wants=systemd-growfs@var.service\nlinux "),
                    Encoding.UTF8.GetString(rebuilt.ReadFile(entry)));
                Assert.Equal(esp.ReadFile("loader/loader.conf"), rebuilt.ReadFile("loader/loader.conf"));
                Assert.Equal(esp.ReadFile("dtbs/qcom/cq8725s-ayn-odin3portal.dtb"),
                    rebuilt.ReadFile("dtbs/qcom/cq8725s-ayn-odin3portal.dtb"));
            }

            var packages = new List<OpenAblImagePackage>();
            byte[] store105 = Support.UefiVarStoreFixture.LoadRealSample();
            Support.UefiVarStoreFixture.RemoveOpenAblGroups(store105);
            Support.UefiVarStoreFixture.SetGenerations(store105, 38);
            byte[] store104 = (byte[])store105.Clone();
            Support.UefiVarStoreFixture.SetDescriptorVersion(store104, 0x0104);
            foreach (ArmadaSupportedDevice device in ArmadaDeviceCatalog.Devices)
            {
                if (isOfficial20261109 && device.DtbName is
                    "qcs8550-ayaneo-pocketsmini" or "sm7750-retroidpocket-duo-lite-plus")
                {
                    Assert.Throws<FileNotFoundException>(() => esp.ReadFile($"dtbs/qcom/{device.DtbName}.dtb"));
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
                if (isOfficial20261109 && device.DtbName == "cq8725s-ayn-odin3portal")
                {
                    Assert.Equal("AYN Odin 3 Portal", package.Model);
                    Assert.Equal(270, package.Rotation);
                }
                foreach (byte[] store in new[] { store104, store105 })
                {
                    byte[] target = UefiVarStore.Rewrite(store, package.Model, 1, package.Rotation);
                    Assert.Equal(new OpenAblTargetSettings(1, device.DisplayName, package.Rotation, device.DisplayName, 1, 0, 1),
                        UefiVarStore.ReadTarget(target));
                }
                packages.Add(package);
            }

            Assert.Equal(isOfficial20261109 ? 29 : ArmadaDeviceCatalog.Devices.Count, packages.Count);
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
