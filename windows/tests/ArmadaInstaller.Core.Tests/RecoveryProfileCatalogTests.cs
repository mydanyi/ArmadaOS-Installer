using System.Security.Cryptography;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Tests.Support;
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
        Assert.Equal(23, paths.Length);
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            DeviceProfile profile = DeviceProfile.FromFile(path);
            Assert.True(profile.IsLoaderTemplate);
            if (profile.Model == "AYN Odin 3 Portal")
            {
                Assert.True(profile.IsComplete);
                Assert.Equal("003140E100000000", profile.FullHardwareId);
            }
            else
            {
                Assert.False(profile.IsComplete);
                Assert.Null(profile.FullHardwareId);
            }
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

    [Theory]
    [InlineData("Odin3", "loaders/odin3/xbl_s_devprg_ns.melf")]
    [InlineData("Odin3 Portal", "loaders/odin3portal/xbl_s_devprg_ns.melf")]
    [InlineData("Odin3Portal", "loaders/odin3portal/xbl_s_devprg_ns.melf")]
    public async Task Shared_hwid_selects_only_the_exact_model_on_the_same_endpoint(string model, string loader)
    {
        using TestRig rig = TestRig.Create();
        string root = Path.Combine(FindWindowsRoot(), "profiles");
        DeviceProfile odin = DeviceProfile.FromFile(Path.Combine(root, "odin3.json"));
        DeviceProfile portal = DeviceProfile.FromFile(Path.Combine(root, "recovery-cq8725s-ayn-odin3portal-9008.json"));
        Assert.Equal(odin.FullHardwareId, portal.FullHardwareId);
        Assert.NotEqual(odin.Materials.Single().Sha256, portal.Materials.Single().Sha256);
        DeviceProfileCatalog.ReplaceAll(new[] { odin, portal });
        var device = ArmadaDeviceCatalog.FindByAndroidModel(model)!;
        var selected = ArmadaDeviceCatalog.FindCompleteProfile(device, DeviceProfileCatalog.GetProfiles())!;
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());
        var android = new AndroidEntryIdentity(Convert.ToUInt32(TestRig.SerialHex, 16).ToString(), model);
        EdlEntryResult proof = await entry.WaitForPresentAsync(android, selected);
        var raw = new EdlRawIdentity(proof.BusSerialHex, proof.Endpoint.DeviceInstanceId, odin.FullHardwareId!);

        Assert.Equal(loader, selected.LoaderEntryPath);
        Assert.Same(selected, EdlHardwareDetection.ResolveKnownProfile(raw, proof));
        DeviceProfileCatalog.ReplaceAll(new[] { portal, odin });
        Assert.Same(selected, EdlHardwareDetection.ResolveKnownProfile(raw, proof));
        Assert.Throws<InvalidOperationException>(() => DeviceProfileCatalog.FindByHardwareId(raw.FullHardwareId));
        Assert.Throws<InvalidOperationException>(() => EdlHardwareDetection.ResolveKnownProfile(raw,
            proof with { AndroidIdentity = null }));
        Assert.Throws<InvalidOperationException>(() => EdlHardwareDetection.ResolveKnownProfile(raw,
            proof with { AndroidIdentity = android with { Model = "KONKR Pocket FIT Elite" } }));
        Assert.Throws<InvalidOperationException>(() => EdlHardwareDetection.ResolveKnownProfile(
            raw with { BusSerialHex = "01234567" }, proof));
        Assert.Throws<InvalidOperationException>(() => EdlHardwareDetection.ResolveKnownProfile(
            raw with { DeviceInstanceId = "another port" }, proof));
        Assert.Throws<InvalidOperationException>(() => selected.BindHardwareIdentity("003140E100000001"));
        DeviceProfileCatalog.ReplaceAll(new[] { selected, selected });
        Assert.Throws<InvalidOperationException>(() => EdlHardwareDetection.ResolveKnownProfile(raw, proof));
        Assert.Equal(0, rig.Runner.Invocations);
    }

    [Fact]
    public void Every_catalog_model_has_one_bundled_loader_or_explicitly_needs_recovery_materials()
    {
        string root = Path.Combine(FindWindowsRoot(), "profiles");
        DeviceProfile[] profiles = Directory.GetFiles(root, "recovery-*.json")
            .Append(Path.Combine(root, "odin3.json")).Select(DeviceProfile.FromFile).ToArray();
        var missing = new List<string>();
        foreach (ArmadaSupportedDevice device in ArmadaDeviceCatalog.Devices)
        {
            DeviceProfile? profile = ArmadaDeviceCatalog.FindProfileTemplate(device, profiles);
            if (profile is null)
            {
                missing.Add(device.DisplayName);
                continue;
            }

            Assert.Equal(device.Soc, profile.Soc);
            foreach (string alias in device.AndroidModels)
            {
                Assert.Same(device, ArmadaDeviceCatalog.FindByAndroidModel(alias));
                Assert.True(ArmadaDeviceCatalog.IsSameDeviceModel(alias, profile.Model));
            }
        }

        Assert.Equal(new[]
        {
            "AYANEO Pocket DMG", "AYANEO Pocket EVO", "AYANEO Pocket MICRO 2",
            "AYN Thor Lite", "Retroid Pocket Duo Lite Plus", "Retroid Pocket Flip2 Visionox", "Retroid Pocket Mini V2",
        }, missing);
    }

    [Theory]
    [InlineData("Pocket ACE", "recovery-qcs8550-ayaneo-pocketace-9008")]
    [InlineData("Retroid Pocket 6", "recovery-qcs8550-retroidpocket-rp6-9008")]
    [InlineData("Retroid Pocket 6 TOP-DPAD", "recovery-qcs8550-retroidpocket-rp6-top-dpad-9008")]
    public void Android_model_selects_the_bundled_recovery_template(string androidModel, string expectedId)
    {
        string root = Path.Combine(FindWindowsRoot(), "profiles");
        var profiles = Directory.GetFiles(root, "*.json").Select(DeviceProfile.FromFile).ToArray();
        var device = ArmadaDeviceCatalog.FindByAndroidModel(androidModel);
        Assert.NotNull(device);
        var selected = ArmadaDeviceCatalog.FindCompleteProfile(device, profiles)
            ?? ArmadaDeviceCatalog.FindProfileTemplate(device, profiles);
        Assert.NotNull(selected);
        Assert.Equal(expectedId, selected.ProfileId);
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
