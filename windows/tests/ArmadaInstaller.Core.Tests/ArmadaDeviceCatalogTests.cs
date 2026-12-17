using System;
using System.Linq;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Tests.Support;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class ArmadaDeviceCatalogTests
{
    [Fact]
    public void Catalog_matches_reviewed_OpenABL_models_and_variants()
    {
        (string Model, string Soc, string Dtb)[] expected =
        {
            ("AYANEO Pocket ACE", "SM8550", "qcs8550-ayaneo-pocketace"),
            ("AYANEO Pocket DMG", "SM8550", "qcs8550-ayaneo-pocketdmg"),
            ("AYANEO Pocket DS", "SM8550", "qcs8550-ayaneo-pocketds"),
            ("AYANEO Pocket EVO", "SM8550", "qcs8550-ayaneo-pocketevo"),
            ("AYANEO Pocket MICRO 2", "SM8250", "sm8250-ayaneo-pocket-micro2"),
            ("AYANEO Pocket S 1K", "SM8550", "qcs8550-ayaneo-pockets1k"),
            ("AYANEO Pocket S 2K", "SM8550", "qcs8550-ayaneo-pockets2k"),
            ("AYANEO Pocket S Mini", "SM8550", "qcs8550-ayaneo-pocketsmini"),
            ("AYANEO Pocket S2", "SM8650", "sm8650-ayaneo-ps2"),
            ("AYN Odin 2", "SM8550", "qcs8550-ayn-odin2"),
            ("AYN Odin 2 Mini", "SM8550", "qcs8550-ayn-odin2mini"),
            ("AYN Odin 2 Portal", "SM8550", "qcs8550-ayn-odin2portal"),
            ("AYN Odin 3", "SM8750", "cq8725s-ayn-odin3"),
            ("AYN Odin 3 Portal", "SM8750", "cq8725s-ayn-odin3portal"),
            ("AYN Thor", "SM8550", "qcs8550-ayn-thor"),
            ("AYN Thor Lite", "SM8250", "sm8250-ayn-thorlite"),
            ("KONKR Pocket FIT", "SM8650", "sm8650-konkr-pf"),
            ("KONKR Pocket FIT Elite", "SM8750", "sm8750-konkr-pf-elite"),
            ("MANGMI Air Y Pro", "SM8250", "sm8250-mangmi-air-y-pro"),
            ("MANGMI Pocket Max", "SM8250", "sm8250-mangmi-pocket-max"),
            ("Retroid Pocket 5", "SM8250", "sm8250-retroidpocket-rp5"),
            ("Retroid Pocket 5 Visionox", "SM8250", "sm8250-retroidpocket-rp5-visionox"),
            ("Retroid Pocket 6", "SM8550", "qcs8550-retroidpocket-rp6"),
            ("Retroid Pocket 6 TOP-DPAD", "SM8550", "qcs8550-retroidpocket-rp6-top-dpad"),
            ("Retroid Pocket Duo", "SM7750", "sm7750-retroidpocket-duo"),
            ("Retroid Pocket Duo Lite Plus", "SM7750", "sm7750-retroidpocket-duo-lite-plus"),
            ("Retroid Pocket Flip2", "SM8250", "sm8250-retroidpocket-flip2"),
            ("Retroid Pocket Flip2 Visionox", "SM8250", "sm8250-retroidpocket-flip2-visionox"),
            ("Retroid Pocket Mini", "SM8250", "sm8250-retroidpocket-rpmini"),
            ("Retroid Pocket Mini V2", "SM8250", "sm8250-retroidpocket-rpminiv2"),
            ("Retroid Pocket Nova", "SM8550", "qcs8550-retroidpocket-rpnova"),
        };

        Assert.Equal(expected.Length, ArmadaDeviceCatalog.Devices.Count);
        Assert.Equal(expected.Length, ArmadaDeviceCatalog.Devices.DistinctBy(device => device.DisplayName).Count());
        Assert.Equal(expected.Length, ArmadaDeviceCatalog.Devices.DistinctBy(device => device.DtbName).Count());
        foreach ((string model, string soc, string dtb) in expected)
        {
            ArmadaSupportedDevice device = Assert.Single(ArmadaDeviceCatalog.Devices,
                candidate => candidate.DisplayName == model);
            Assert.Equal(soc, device.Soc);
            Assert.Equal(dtb, device.DtbName);
            Assert.Same(device, ArmadaDeviceCatalog.FindByAndroidModel(model));
        }

        var aliases = ArmadaDeviceCatalog.Devices.SelectMany(device =>
            device.AndroidModels.Select(alias => (Alias: alias, Device: device))).ToArray();
        Assert.Equal(aliases.Length, aliases.DistinctBy(item => item.Alias, StringComparer.OrdinalIgnoreCase).Count());

        foreach (string tablet in new[] { "TB322FC", "TB323FU", "TB710FU" })
        {
            Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel(tablet));
        }

        Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel("MANGMI AIR Y Pro (4 GB)"));
        Assert.Equal("AYANEO Pocket S Mini", ArmadaDeviceCatalog.FindByAndroidModel("Pocket S mini")!.DisplayName);
    }

    [Fact]
    public void OpenABL_panel_and_control_variants_are_independently_addressable()
    {
        Assert.Equal("Retroid Pocket 5",
            ArmadaDeviceCatalog.FindByAndroidModel("Pocket 5")!.DisplayName);
        Assert.Equal("Retroid Pocket 5 Visionox",
            ArmadaDeviceCatalog.FindByAndroidModel("Retroid Pocket 5 Visionox")!.DisplayName);
        Assert.Equal("Retroid Pocket Flip2 Visionox",
            ArmadaDeviceCatalog.FindByAndroidModel("Retroid Pocket Flip2 Visionox")!.DisplayName);
        Assert.Equal("Retroid Pocket 6 TOP-DPAD",
            ArmadaDeviceCatalog.FindByAndroidModel("Retroid Pocket 6 TOP-DPAD")!.DisplayName);
    }

    [Fact]
    public void Former_web_labels_remain_exact_aliases_of_the_OpenABL_models()
    {
        Assert.Same(ArmadaDeviceCatalog.FindByAndroidModel("KONKR Pocket FIT"),
            ArmadaDeviceCatalog.FindByAndroidModel("KONKR Pocket FIT (G3 Gen 3)"));
        Assert.Same(ArmadaDeviceCatalog.FindByAndroidModel("KONKR Pocket FIT Elite"),
            ArmadaDeviceCatalog.FindByAndroidModel("KONKR Pocket FIT (8 Elite)"));
        Assert.Same(ArmadaDeviceCatalog.FindByAndroidModel("MANGMI Air Y Pro"),
            ArmadaDeviceCatalog.FindByAndroidModel("MANGMI AIR Y Pro (8 GB)"));
        Assert.Same(ArmadaDeviceCatalog.FindByAndroidModel("Retroid Pocket Flip2"),
            ArmadaDeviceCatalog.FindByAndroidModel("Retroid Pocket Flip 2"));
    }

    [Fact]
    public void Reviewed_odin3_profile_never_captures_user_cache_or_metadata_payloads()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "odin3.json");
        DeviceProfile profile = DeviceProfile.FromFile(path);

        Assert.True(profile.IsComplete);
        Assert.Equal("Odin3", profile.Model);
        Assert.Equal("SM8750", profile.Soc);
        foreach (string excluded in new[] { "userdata", "cache", "metadata", "rawdump" })
        {
            Assert.Contains(profile.Backup.ExcludedPartitions, name => name == excluded);
        }
    }

    [Fact]
    public void Odin3_Portal_stock_model_selects_only_the_Portal_profile()
    {
        const string model = "Odin3 Portal";
        var portal = ArmadaDeviceCatalog.FindByAndroidModel(model);
        Assert.NotNull(portal);
        Assert.Equal("cq8725s-ayn-odin3portal", portal.DtbName);
        Assert.Same(portal, ArmadaDeviceCatalog.FindByAndroidModel("Odin3Portal"));
        Assert.True(ArmadaDeviceCatalog.IsSameDeviceModel(model, "AYN Odin 3 Portal"));
        Assert.False(ArmadaDeviceCatalog.IsSameDeviceModel(model, "Odin3"));
        Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel("Odin3 Portal "));
    }

    [Fact]
    public void Odin3_is_an_explicit_SM8750_alias_without_fuzzy_matching()
    {
        ArmadaSupportedDevice odin = ArmadaDeviceCatalog.FindByAndroidModel("Odin3")!;
        Assert.NotNull(odin);
        Assert.Equal("AYN Odin 3", odin.DisplayName);
        Assert.Equal("SM8750", odin.Soc);
        Assert.Same(odin, ArmadaDeviceCatalog.FindByAndroidModel("odin3"));
        Assert.Same(odin, ArmadaDeviceCatalog.FindByAndroidModel("AYN Odin 3"));

        Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel("Odin 3"));
        Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel("Odin3 "));
        Assert.Null(ArmadaDeviceCatalog.FindByAndroidModel("Samsung Odin3"));
    }

    [Fact]
    public void Official_support_without_a_complete_profile_is_not_device_readiness()
    {
        ArmadaSupportedDevice odin = ArmadaDeviceCatalog.FindByAndroidModel("Odin3")!;
        Assert.Null(ArmadaDeviceCatalog.FindCompleteProfile(odin, Array.Empty<DeviceProfile>()));
    }

    [Fact]
    public void Freedom_tablet_profile_cannot_be_selected_for_Odin3()
    {
        ArmadaSupportedDevice odin = ArmadaDeviceCatalog.FindByAndroidModel("Odin3")!;
        DeviceProfile tablet = TestRig.CreateProfile("TB710FU", "SM8650");

        Assert.Null(ArmadaDeviceCatalog.FindCompleteProfile(odin, new[] { tablet }));
        Assert.False(ArmadaDeviceCatalog.IsSameDeviceModel("Odin3", tablet.Model));
    }

    [Fact]
    public void Complete_profile_is_selected_only_through_the_same_devices_explicit_aliases()
    {
        ArmadaSupportedDevice odin = ArmadaDeviceCatalog.FindByAndroidModel("Odin3")!;
        DeviceProfile profile = TestRig.CreateProfile("AYN Odin 3", "SM8750");

        Assert.Same(profile, ArmadaDeviceCatalog.FindCompleteProfile(odin, new[] { profile }));
        Assert.True(ArmadaDeviceCatalog.IsSameDeviceModel("Odin3", profile.Model));
        Assert.False(ArmadaDeviceCatalog.IsSameDeviceModel("Odin3Portal", profile.Model));
    }

    [Fact]
    public async Task Android_alias_can_match_its_profile_without_any_adb_or_device_command()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile profile = TestRig.CreateProfile("AYN Odin 3", "SM8750");
        const string socSerial = "2718281828";
        string expected = EdlSerial.ExpectedBusSerial(socSerial);
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(expected));
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        EdlEntryResult result = await entry.WaitForPresentAsync(
            new AndroidEntryIdentity(socSerial, "Odin3"), profile);

        Assert.Equal(expected, result.BusSerialHex);
        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }

    [Fact]
    public async Task Odin3_sysfs_soc_serial_proves_the_real_9008_serial()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile profile = TestRig.CreateProfile("AYN Odin 3", "SM8750");
        const string socSerial = "19088743";
        const string expected = "01234567";
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(expected));
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        EdlEntryResult result = await entry.WaitForPresentAsync(
            new AndroidEntryIdentity(socSerial, "Odin3"), profile);

        Assert.Equal(expected, EdlSerial.ExpectedBusSerial(socSerial));
        Assert.Equal(expected, result.BusSerialHex);
        Assert.NotEqual("0123ABCD", result.BusSerialHex);
        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }

    [Fact]
    public async Task Missing_loader_cannot_reach_adb_reboot()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile incomplete = TestRig.CreateProfile(
            "Odin3", "SM8750", hardwareId: null, includeLoader: false);
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        await Assert.ThrowsAsync<InvalidOperationException>(() => entry.EnterAsync(
            new AndroidEntryIdentity("2718281828", "Odin3"), incomplete));

        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }

    [Fact]
    public async Task Hardware_id_template_can_observe_the_matching_endpoint_without_rebooting_android()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile template = TestRig.CreateProfile("Odin3", "SM8750", hardwareId: null);
        const string socSerial = "2718281828";
        string expected = EdlSerial.ExpectedBusSerial(socSerial);
        rig.Discovery.Present.Clear();
        rig.Discovery.Present.Add(FakeEdlEndpointDiscovery.Endpoint(expected));
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        EdlEntryResult result = await entry.WaitForPresentAsync(
            new AndroidEntryIdentity(socSerial, "Odin3"), template);

        Assert.Equal(expected, result.BusSerialHex);
        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }

    [Fact]
    public async Task Mismatched_soc_cannot_reach_adb_reboot()
    {
        using TestRig rig = TestRig.Create();
        DeviceProfile wrongSoc = TestRig.CreateProfile("Odin3", "SM8650");
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => entry.EnterAsync(new AndroidEntryIdentity("2718281828", "Odin3"), wrongSoc));

        Assert.Contains("SM8750", failure.Message);
        Assert.Contains("SM8650", failure.Message);
        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }

    [Fact]
    public async Task Manual_entry_does_not_need_an_arbitrary_profile_or_start_a_process()
    {
        using TestRig rig = TestRig.Create();
        var entry = new EdlEntry("adb", rig.Runner, rig.Discovery, new SteppingTimeProvider());

        EdlEntryResult result = await entry.WaitForManualEntryAsync(TestRig.SerialHex);

        Assert.Equal(TestRig.SerialHex, result.BusSerialHex);
        Assert.Equal(0, rig.Runner.Invocations);
        Assert.Empty(rig.Device.Commands);
    }
}
