using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.App;

/// <summary>WPF application entry point: single-instance gate, then device profiles.</summary>
public partial class App : Application
{
    /// <summary>Per-user single-instance mutex; a second launch detects it and lets the user decide.</summary>
    private const string SingleInstanceMutexName = @"Local\ArmadaInstaller-SingleInstance";

    /// <summary>Signals the running instance to close gracefully (per-user, same naming scheme).</summary>
    private const string CloseRequestEventName = @"Local\ArmadaInstaller-SingleInstance-Close";

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _closeRequest;
    private static RegisteredWaitHandle? _closeWatch;

    public static string BaseDirectory { get; } = AppContext.BaseDirectory;

    /// <summary>Stable install-flow language values: English 0, Simplified Chinese 1.</summary>
    public static bool IsChinese => Localization.IsChinese;
    public static int OpenAblLanguageId => Localization.OpenAblLanguageId;

    public static string ProfilesDirectory { get; } =
        Path.Combine(AppContext.BaseDirectory, "profiles");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var preferences = Infrastructure.UserPreferences.Load();
        Localization.Initialize(preferences.Language);
        Localization.ApplyResources(Resources);

        if (!TryAcquireSingleInstance())
        {
            // A second launch that the user chose not to open: exit before any window exists.
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
            WriteCrashLog(args.Exception);
        LoadProfiles();

        // Construct installer services and the main window only after this process owns the gate.
        // Explicit shutdown keeps the temporary single-instance dialog from ending the application.
        var window = new MainWindow();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _closeWatch?.Unregister(null);
        }
        catch (Exception)
        {
            // Best effort on teardown.
        }

        _closeRequest?.Dispose();
        _closeRequest = null;

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned (race with an acquiring second instance) — nothing to release.
        }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    // ------------------------------------------------------------------ single instance

    /// <summary>
    /// Acquires the single-instance mutex. A second launch detects the running instance and asks
    /// the user: exit, or close the previous instance and continue. A released/abandoned mutex
    /// (previous instance crashed or already exited) is acquired directly without a prompt.
    /// </summary>
    private static bool TryAcquireSingleInstance()
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);

        if (!createdNew && TryAcquireOrAbandoned(_singleInstanceMutex, TimeSpan.FromMilliseconds(300)))
        {
            // The mutex existed but nobody actually owned it any more: stale from a crash.
            StartCloseRequestWatch();
            return true;
        }

        if (createdNew)
        {
            StartCloseRequestWatch();
            return true;
        }

        // The running instance is alive: use the same branded dialog and safe default as Freedom.
        // Closing the dialog, pressing Esc/Enter, or choosing Keep all leave the old window alone.
        bool dark = Infrastructure.UserPreferences.Load().Theme != "light";
        bool replace = new ExistingInstallerDialog(dark).ShowDialog() == true;
        if (!replace)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }

        // Ask the running instance to close, then wait for the mutex to be released.
        try
        {
            using EventWaitHandle closeRequest = EventWaitHandle.OpenExisting(CloseRequestEventName);
            closeRequest.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            new ExistingInstallerDialog(dark, ExistingInstallerDialogReason.Unavailable).ShowDialog();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }

        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (TryAcquireOrAbandoned(_singleInstanceMutex, TimeSpan.FromMilliseconds(250)))
            {
                StartCloseRequestWatch();
                return true;
            }
        }

        new ExistingInstallerDialog(dark, ExistingInstallerDialogReason.Busy).ShowDialog();
        _singleInstanceMutex.Dispose();
        _singleInstanceMutex = null;
        return false;
    }

    /// <summary>Waits on the mutex; an abandoned mutex is owned but reports an exception, so it counts as acquired.</summary>
    private static bool TryAcquireOrAbandoned(Mutex mutex, TimeSpan timeout)
    {
        try
        {
            return mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>
    /// Owner-side watcher: a second instance can set the close-request event, which makes this
    /// instance close its window unless a device operation is in progress.
    /// </summary>
    private static void StartCloseRequestWatch()
    {
        if (_closeWatch is not null)
        {
            return;
        }

        _closeRequest = new EventWaitHandle(false, EventResetMode.AutoReset, CloseRequestEventName);
        _closeWatch = ThreadPool.RegisterWaitForSingleObject(
            _closeRequest,
            (_, timedOut) =>
            {
                if (!timedOut && Current is App app)
                {
                    app.Dispatcher.BeginInvoke(app.OnCloseRequested);
                }
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    private void OnCloseRequested()
    {
        if (Current.MainWindow is MainWindow window)
        {
            if (window.IsFlowBusy)
            {
                var dialog = new ExistingInstallerDialog(
                    window.IsDarkTheme, ExistingInstallerDialogReason.Busy)
                {
                    Owner = window,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                dialog.ShowDialog();
                return;
            }

            window.Close();
            return;
        }

        Shutdown();
    }

    /// <summary>
    /// Last-resort crash evidence next to the preferences file; the exception is never swallowed
    /// (the process still terminates), but the user and the diagnostics package gain a trace.
    /// </summary>
    private static void WriteCrashLog(Exception? exception)
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ArmadaInstaller", "crash.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(
                path,
                $"[{DateTime.UtcNow:O}] {exception?.GetType().FullName}: {exception?.Message}\n{exception?.StackTrace}\n\n");
        }
        catch (Exception)
        {
            // Crash logging must never mask the original failure.
        }
    }

    /// <summary>
    /// Loads only profiles whose model belongs to Armada's official handheld catalog. Broken and
    /// non-Armada documents are reported and skipped; complete profiles still undergo live hardware
    /// checks before device work. Disk and embedded profiles are merged by ProfileId; a disk profile
    /// overrides only the same embedded id rather than hiding every other model.
    /// </summary>
    public static string LoadProfiles()
    {
        var profiles = new List<DeviceProfile>();
        var failures = new List<string>();

        if (Directory.Exists(ProfilesDirectory))
        {
            foreach (string path in Directory.EnumerateFiles(ProfilesDirectory, "*.json"))
            {
                try
                {
                    DeviceProfile profile = DeviceProfile.FromFile(path);
                    if (ArmadaDeviceCatalog.FindByAndroidModel(profile.Model) is null)
                    {
                        failures.Add(Localization.T("Profiles.UnsupportedFile", Path.GetFileName(path)));
                        continue;
                    }
                    profiles.Add(profile);
                }
                catch (Exception exception)
                {
                    failures.Add(Path.GetFileName(path) + ": " + exception.Message);
                }
            }
        }

        // Merge by ProfileId: one disk document must not hide every other embedded model, and an
        // exact disk copy of a bundled template must not make that model ambiguous. A disk document
        // with the same id is the explicit local override; unrelated ids remain independently usable.
        var profileIds = new HashSet<string>(
            profiles.Select(profile => profile.ProfileId), StringComparer.Ordinal);
        foreach (string json in Infrastructure.BundledAssets.EmbeddedProfileJson())
        {
            try
            {
                DeviceProfile profile = DeviceProfile.FromJson(json);
                if (ArmadaDeviceCatalog.FindByAndroidModel(profile.Model) is null)
                {
                    failures.Add(Localization.T("Profiles.UnsupportedEmbedded"));
                    continue;
                }
                if (profileIds.Add(profile.ProfileId))
                {
                    profiles.Add(profile);
                }
            }
            catch (Exception exception)
            {
                failures.Add(Localization.T("Profiles.EmbeddedError", exception.Message));
            }
        }

        DeviceProfileCatalog.ReplaceAll(profiles);

        string summary = Localization.T(
            "Profiles.Loaded", profiles.Count, profiles.Count(p => p.IsComplete));
        if (failures.Count > 0)
        {
            summary += " " + Localization.T(
                "Profiles.InvalidFiles", string.Join(Localization.T("Profiles.ListSeparator"), failures));
        }

        return summary;
    }
}
