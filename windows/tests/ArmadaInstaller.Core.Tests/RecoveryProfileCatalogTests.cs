using System.Security.Cryptography;
using ArmadaInstaller.Core.Edl;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class RecoveryProfileCatalogTests
{
    [Fact]
    public void Every_bundled_recovery_template_matches_its_catalog_model_loader_and_embedded_resources()
    {
        string windows = FindWindowsRoot();
        string project = File.ReadAllText(Path.Combine(
            windows, "src", "ArmadaInstaller.App", "ArmadaInstaller.App.csproj"));
        string[] paths = Directory.GetFiles(Path.Combine(windows, "profiles"), "recovery-*.json")
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(21, paths.Length);
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            DeviceProfile profile = DeviceProfile.FromFile(path);
            Assert.True(profile.IsLoaderTemplate);
            Assert.False(profile.IsComplete);
            Assert.Null(profile.FullHardwareId);
            ArmadaSupportedDevice device = ArmadaDeviceCatalog.FindByAndroidModel(profile.Model)
                ?? throw new InvalidDataException("Unknown profile model " + profile.Model);
            Assert.Equal(device.DisplayName, profile.Model);
            Assert.Equal(device.Soc, profile.Soc);
            Assert.True(models.Add(profile.Model));
            Assert.Equal(6, profile.Storage.LunCount);
            Assert.Equal(0, profile.Storage.UserdataLun);
            Assert.Equal(0, profile.AndroidInit.MiscLun);
            Assert.Equal("none", profile.AndroidInit.Strategy);
            DeviceLoaderMaterial loader = Assert.Single(profile.Materials);
            string loaderPath = Path.Combine(windows, "assets",
                loader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            byte[] bytes = File.ReadAllBytes(loaderPath);
            Assert.Equal(loader.Bytes, bytes.LongLength);
            Assert.Equal(loader.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Contains($"LogicalName=\"profiles/{Path.GetFileName(path)}\"", project, StringComparison.Ordinal);
            Assert.Contains($"LogicalName=\"assets/{loader.RelativePath}\"", project, StringComparison.Ordinal);
        }
    }

    private static string FindWindowsRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }.Distinct())
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "profiles", "odin3.json")) &&
                    File.Exists(Path.Combine(
                        directory.FullName, "src", "ArmadaInstaller.App", "ArmadaInstaller.App.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the windows source root.");
    }
}
