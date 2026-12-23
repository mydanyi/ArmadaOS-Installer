using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// A physical reconnect requires fresh device identification before reusing a profile.
/// </summary>
public sealed class AppDeviceContext
{
    private readonly WindowsEdlEndpointDiscovery _discovery = new();
    private readonly WorkDirectoryManager _work;
    private readonly object _gate = new();

    public AppDeviceContext(WorkDirectoryManager work)
    {
        _work = work;
    }

    public BundledAssets Assets { get; } = new();

    /// <summary>
    /// UI boundary for an unlisted HWID or a model without a bundled profile. The callback returns a
    /// model-matched loader/layout template, or null when the user cancels before any loader upload.
    /// </summary>
    public Func<ArmadaSupportedDevice?, string, DeviceProfile?>? ProfileTemplateResolver { get; set; }

    public Func<string, bool>? ConfirmFirehoseReentry { get; set; }

    public bool BundledToolsReady => Assets.IsReady;

    public string BundledDriversDir => Assets.DriversDir;

    public DeviceProfile? Profile { get; private set; }

    public EdlToolchain? Toolchain { get; private set; }

    public EdlSession? Session { get; private set; }

    public DeviceSnapshot? Snapshot { get; private set; }

    public string PrepareProfile()
    {
        string status = App.LoadProfiles();
        string current = Profile is null
            ? Localization.T("Device.ProfileUnknown")
            : Localization.T("Device.ProfileCurrent", Profile.Model, Profile.ProfileId);
        return status + Localization.T(
            "Device.CatalogSummary", ArmadaDeviceCatalog.Devices.Count, current);
    }

    private void InvalidateDetectedState()
    {
        EdlToolchain? previous;
        lock (_gate)
        {
            previous = Toolchain;
            Profile = null;
            Toolchain = null;
            Session = null;
            Snapshot = null;
        }

        previous?.Dispose();
    }

    /// <summary>
    /// For manual 9008 entry, match the endpoint serial and identify the HWID with a read-only
    /// Sahara query before selecting a loader.
    /// </summary>
    public async Task<EdlSession> EnsureSessionAsync(
        Action<UiMessage> report,
        CancellationToken cancellationToken)
    {
        if (!BundledToolsReady)
        {
            throw new InvalidOperationException(Localization.T("Device.ToolsNotReady"));
        }

        if (!_work.IsReady)
        {
            throw new InvalidOperationException(Localization.T("Device.WorkNotReady"));
        }

        // After a backup the loader is already running. A second Sahara identify would fail.
        // Keep only a proven, still-connected session; the next step captures fresh GPTs.
        if (Session is { HasInitialSaharaProof: true } active)
        {
            Snapshot = null;
            try
            {
                RequireSession();
                await active.RecheckConnectionAsync(cancellationToken);
                report(Localization.M("Device.SessionRechecked", active.Toolchain.Model));
                return active;
            }
            catch
            {
                InvalidateDetectedState();
                throw;
            }
        }

        InvalidateDetectedState();
        report(Localization.M("Device.Waiting9008"));
        var entry = new EdlEntry("adb", new ProcessRunner(), _discovery);
        EdlEntryResult entryResult = await entry.WaitForManualEntryAsync(
            expectedSerialHex: null, token: cancellationToken);
        return await ProveSessionAsync(entryResult, report, cancellationToken);
    }

    /// <summary>
    /// Issue one <c>adb reboot edl</c> and match the resulting 9008 endpoint to Android's SoC serial.
    /// </summary>
    public async Task<EdlSession> EnsureSessionFromAndroidAsync(
        Action<UiMessage> report,
        CancellationToken cancellationToken)
    {
        if (!BundledToolsReady)
        {
            throw new InvalidOperationException(Localization.T("Device.ToolsNotReady"));
        }

        if (!_work.IsReady)
        {
            throw new InvalidOperationException(Localization.T("Device.WorkNotReady"));
        }

        string adb = Path.Combine(Assets.ToolsDir, "adb.exe");
        var runner = new ProcessRunner();

        InvalidateDetectedState();
        report(Localization.M("Device.WaitingAndroid"));
        ProcessResult wait = await runner.RunAsync(
            new ProcessCommand(adb, new[] { "wait-for-device" }, TimeSpan.FromSeconds(60)), cancellationToken);
        if (wait.ExitCode != 0)
        {
            throw new IOException(Localization.T("Device.AndroidNotAuthorized"));
        }

        // Android's USB serial is not necessarily the SoC serial shown by Sahara. Qualcomm exposes
        // the latter as decimal text here (for example, 19088743 -> 01234567); older profiles without
        // that sysfs node retain the previous ro.serialno/ro.boot.serialno fallback.
        string serial = await GetSocSerialAsync(runner, adb, cancellationToken);
        if (serial.Length == 0)
        {
            serial = await GetPropAsync(runner, adb, "ro.serialno", cancellationToken);
        }
        if (serial.Length == 0)
        {
            serial = await GetPropAsync(runner, adb, "ro.boot.serialno", cancellationToken);
        }

        string model = await GetPropAsync(runner, adb, "ro.product.model", cancellationToken);
        if (serial.Length == 0 || model.Length == 0)
        {
            throw new IOException(Localization.T("Device.AndroidIdentityReadFailed"));
        }

        report(Localization.M("Device.AndroidConnected", model, serial));
        ArmadaSupportedDevice supported = ArmadaDeviceCatalog.FindByAndroidModel(model)
            ?? throw new InvalidOperationException(Localization.T(
                "Device.AndroidModelUnsupported", model, ArmadaDeviceCatalog.OfficialSupportUrl));

        DeviceProfile? profile = ArmadaDeviceCatalog.FindCompleteProfile(
            supported, DeviceProfileCatalog.GetProfiles())
            ?? ArmadaDeviceCatalog.FindProfileTemplate(supported, DeviceProfileCatalog.GetProfiles());
        if (profile is null)
        {
            profile = ProfileTemplateResolver?.Invoke(supported, string.Empty)
                ?? throw new InvalidOperationException(Localization.T("Device.ProfileImportCancelled"));
        }

        profile.RequireLoaderTemplate();
        if (!string.Equals(profile.Soc, supported.Soc, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Localization.T(
                "Device.AndroidProfileSocMismatch", supported.DisplayName, profile.Soc, supported.Soc));
        }

        Profile = profile;
        string expectedBusSerial;
        try
        {
            expectedBusSerial = EdlSerial.ExpectedBusSerial(serial);
        }
        catch (InvalidOperationException)
        {
            // Odin 3 uses a hexadecimal ADB instance serial, while its Android USB bus description
            // already carries the future Sahara SN. Read that proof before reboot instead of
            // weakening the subsequent endpoint match.
            expectedBusSerial = _discovery.ReadAndroidBusSerial(serial);
            report(Localization.M("Device.AndroidBusSerialProof", expectedBusSerial));
        }

        report(Localization.M(
            "Device.AndroidProfileReady", supported.DisplayName, supported.Soc, profile.ProfileId));
        var entry = new EdlEntry(adb, runner, _discovery);
        EdlEntryResult entryResult = await entry.EnterWithKnownBusSerialAsync(
            new AndroidEntryIdentity(serial, model), profile, expectedBusSerial, cancellationToken);
        return await ProveSessionAsync(entryResult, report, cancellationToken, profile);
    }

    private static async Task<string> GetSocSerialAsync(
        ProcessRunner runner, string adb, CancellationToken cancellationToken)
    {
        ProcessResult result = await runner.RunAsync(
            new ProcessCommand(
                adb,
                new[] { "shell", "cat", "/sys/devices/soc0/serial_number" },
                TimeSpan.FromSeconds(10)),
            cancellationToken);
        return result.ExitCode == 0 ? (result.StandardOutput ?? string.Empty).Trim() : string.Empty;
    }

    private static async Task<string> GetPropAsync(
        ProcessRunner runner, string adb, string property, CancellationToken cancellationToken)
    {
        ProcessResult result = await runner.RunAsync(
            new ProcessCommand(adb, new[] { "shell", "getprop", property }, TimeSpan.FromSeconds(10)),
            cancellationToken);
        return result.ExitCode == 0 ? (result.StandardOutput ?? string.Empty).Trim() : string.Empty;
    }

    private async Task<EdlSession> ProveSessionAsync(
        EdlEntryResult entryResult,
        Action<UiMessage> report,
        CancellationToken cancellationToken,
        DeviceProfile? profileTemplate = null)
    {
        report(Localization.M("Device.EdlBound", entryResult.BusSerialHex));
        var runner = new ProcessRunner();
        EdlRawIdentity identity;
        if (entryResult.AndroidIdentity is null)
        {
            (identity, entryResult) = await EdlHardwareDetection.DetectManualIdentityAsync(
                Assets.ClientPath, runner, _discovery, entryResult, serial =>
                {
                    report(Localization.M("Device.FirehoseDetected", serial));
                    bool approved = ConfirmFirehoseReentry?.Invoke(serial) == true;
                    if (approved)
                    {
                        report(Localization.M("Device.FirehoseReconnecting"));
                    }

                    return approved;
                }, cancellationToken);
        }
        else
        {
            identity = await EdlHardwareDetection.DetectRawIdentityAsync(
                Assets.ClientPath, runner, _discovery, entryResult.BusSerialHex, cancellationToken);
        }

        DeviceProfile? known = EdlHardwareDetection.ResolveKnownProfile(identity, entryResult);

        if (profileTemplate is not null && known is not null &&
            !ArmadaDeviceCatalog.IsSameDeviceModel(known.Model, profileTemplate.Model))
        {
            throw new InvalidOperationException(Localization.T(
                "Device.TemplateKnownModelMismatch", known.Model, profileTemplate.Model));
        }

        DeviceProfile? selected;
        if (profileTemplate is null)
        {
            selected = known;
        }
        else if (known is not null)
        {
            // A complete profile matching the live HWID is stronger evidence than the profile chosen
            // from Android's model string before reboot.
            selected = known;
        }
        else if (profileTemplate.IsComplete &&
                 !string.Equals(
                     profileTemplate.FullHardwareId,
                     identity.FullHardwareId,
                     StringComparison.OrdinalIgnoreCase))
        {
            // Android model selection alone must not pin a different HWID. If the same official model
            // has a bindable template, use it; otherwise BindHardwareIdentity below refuses the write path.
            ArmadaSupportedDevice selectedDevice = ArmadaDeviceCatalog.FindByAndroidModel(profileTemplate.Model)
                ?? throw new InvalidOperationException(Localization.T(
                    "Device.EdlModelUnsupported", identity.FullHardwareId, profileTemplate.Model));
            selected = ArmadaDeviceCatalog.FindProfileTemplate(
                selectedDevice, DeviceProfileCatalog.GetProfiles()) ?? profileTemplate;
        }
        else
        {
            selected = profileTemplate;
        }

        if (selected is null)
        {
            selected = ProfileTemplateResolver?.Invoke(null, identity.FullHardwareId)
                ?? throw new InvalidOperationException(Localization.T("Device.ProfileImportCancelled"));
        }

        selected.RequireLoaderTemplate();
        DeviceProfile bound = selected.BindHardwareIdentity(identity.FullHardwareId);
        if (entryResult.AndroidIdentity?.Model is { } androidModel &&
            !ArmadaDeviceCatalog.IsSameDeviceModel(androidModel, bound.Model))
        {
            throw new InvalidOperationException(Localization.T(
                "Device.AndroidModelMismatch", androidModel, bound.Model));
        }

        ArmadaSupportedDevice supported = ArmadaDeviceCatalog.FindByAndroidModel(bound.Model)
            ?? throw new InvalidOperationException(Localization.T(
                "Device.EdlModelUnsupported", identity.FullHardwareId, bound.Model));
        if (!string.Equals(bound.Soc, supported.Soc, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Localization.T(
                "Device.EdlProfileSocMismatch",
                bound.ProfileId,
                bound.Soc,
                supported.DisplayName,
                supported.Soc));
        }

        report(Localization.M(
            "Device.IdentityRecognized",
            supported.DisplayName,
            bound.ProfileId,
            identity.FullHardwareId));

        using MemoryStream archive = BuildToolchainArchive(bound);
        EdlToolchain staged = await EdlToolchain.LoadAsync(
            archive, bound, Path.Combine(_work.RootPath, "tools"), cancellationToken);
        var session = new EdlSession(
            staged,
            new EdlSessionBinding(entryResult.BusSerialHex),
            new ProcessRunner(),
            _discovery);

        try
        {
            report(Localization.M("Device.SaharaProbe"));
            await session.ProbeAsync(bound.Storage.UserdataLun, initialLoader: true, cancellationToken);
        }
        catch
        {
            staged.Dispose();
            throw;
        }

        lock (_gate)
        {
            Profile = bound;
            Toolchain = staged;
            Session = session;
            Snapshot = null;
        }

        report(Localization.M("Device.SessionEstablished"));
        return session;
    }

    /// <summary>
    /// Build a manifest-first archive using the bundled client and libusb hashes and the
    /// profile's loader pins. <see cref="EdlToolchain"/> verifies the bytes again before upload.
    /// </summary>
    private static readonly (long Bytes, string Sha256) ReviewedClientPin =
        (12_016_689, "b70b21042f6f5105624cc6d2953a41418d1ca64906cb0c9cba8eddb96e44e0ac");

    private static readonly (long Bytes, string Sha256) ReviewedUsbLibraryPin =
        (157_696, "72b0021906a2569b0f8e0fbcdb17dbdb37b88324787d9548617ee58629ef18ae");

    private MemoryStream BuildToolchainArchive(DeviceProfile profile)
    {
        var entries = new List<object>();
        var files = new List<(string EntryPath, string SourcePath)>();

        void AddFile(string role, string entryPath, string sourcePath, long? pinnedBytes, string? pinnedSha)
        {
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException(Localization.T("Device.ToolchainFileMissing", entryPath), sourcePath);
            }

            (long bytes, string sha) = BundledAssets.DescribeFile(sourcePath);
            if (pinnedBytes is not null && bytes != pinnedBytes)
            {
                throw new InvalidDataException(Localization.T(
                    "Device.LoaderLengthMismatch", entryPath, bytes, pinnedBytes));
            }

            if (pinnedSha is not null && !string.Equals(sha, pinnedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Localization.T("Device.LoaderHashMismatch", entryPath));
            }

            entries.Add(new { role, path = entryPath, bytes, sha256 = sha });
            files.Add((entryPath, sourcePath));
        }

        AddFile("client", "tools/edl-ng.exe", Assets.ClientPath, ReviewedClientPin.Bytes, ReviewedClientPin.Sha256);
        AddFile("usbLibrary", "tools/libusb-1.0.dll", Assets.UsbLibraryPath, ReviewedUsbLibraryPin.Bytes, ReviewedUsbLibraryPin.Sha256);
        foreach (DeviceLoaderMaterial material in profile.Materials)
        {
            AddFile(
                material.Role,
                material.RelativePath,
                Path.Combine(
                    profile.LoaderSourceDirectory ?? Assets.Root,
                    material.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                material.Bytes,
                material.Sha256);
        }

        var manifest = new
        {
            schemaVersion = 1,
            platform = "windows-x64",
            profileId = profile.ProfileId,
            model = profile.Model,
            hardwareId = profile.FullHardwareId,
            entries,
        };

        var memory = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry manifestEntry = zip.CreateEntry("manifest.json");
            using (Stream manifestStream = manifestEntry.Open())
            using (var writer = new StreamWriter(manifestStream, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(System.Text.Json.JsonSerializer.Serialize(manifest));
            }

            foreach ((string entryPath, string sourcePath) in files)
            {
                ZipArchiveEntry entry = zip.CreateEntry(entryPath);
                using Stream target = entry.Open();
                using FileStream source = File.OpenRead(sourcePath);
                source.CopyTo(target);
            }
        }

        memory.Position = 0;
        return memory;
    }

    public EdlSession RequireSession()
    {
        EdlSession? session = Session;
        if (session is not { HasInitialSaharaProof: true } || Profile is null || Toolchain is null ||
            !ReferenceEquals(session.Toolchain, Toolchain) ||
            !ReferenceEquals(session.Toolchain.Profile, Profile))
        {
            throw new InvalidOperationException(Localization.T("Device.SessionRequired"));
        }

        return session;
    }

    public async Task<DeviceSnapshot> CaptureSnapshotAsync(
        Action<UiMessage> report,
        CancellationToken cancellationToken)
    {
        EdlSession session = RequireSession();
        string evidenceDirectory = _work.NewSessionDirectory("evidence");

        report(Localization.M("Device.SnapshotCapturing"));
        DeviceSnapshot snapshot = await DeviceSnapshotProbe.CaptureAsync(
            session, evidenceDirectory, null, cancellationToken);
        lock (_gate)
        {
            if (!ReferenceEquals(Session, session) || !ReferenceEquals(Profile, session.Toolchain.Profile))
            {
                throw new InvalidOperationException(Localization.T("Device.SessionRequired"));
            }

            Snapshot = snapshot;
        }

        report(Localization.M("Device.SnapshotCompleted", snapshot.Luns.Count, snapshot.SerialHex));
        return snapshot;
    }

    public DeviceSnapshot RequireSnapshot()
    {
        EdlSession session = RequireSession();
        DeviceSnapshot? snapshot = Snapshot;
        if (snapshot is null ||
            !ReferenceEquals(snapshot.Profile, session.Toolchain.Profile) ||
            !string.Equals(
                snapshot.SerialHex,
                session.Binding.BusSerialHex,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Localization.T("Device.SnapshotRequired"));
        }

        return snapshot;
    }
}
