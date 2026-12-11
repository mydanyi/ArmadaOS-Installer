using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\ArmadaInstaller-SingleInstance";

    private const string CloseRequestEventName = @"Local\ArmadaInstaller-SingleInstance-Close";

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _closeRequest;
    private static RegisteredWaitHandle? _closeWatch;

    public static string BaseDirectory { get; } = AppContext.BaseDirectory;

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
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
            WriteCrashLog(args.Exception);
        LoadProfiles();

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

    private static bool TryAcquireSingleInstance()
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);

        if (!createdNew && TryAcquireOrAbandoned(_singleInstanceMutex, TimeSpan.FromMilliseconds(300)))
        {
            StartCloseRequestWatch();
            return true;
        }

        if (createdNew)
        {
            StartCloseRequestWatch();
            return true;
        }

        // Dismissing the dialog must leave the running instance alone.
        bool dark = Infrastructure.UserPreferences.Load().Theme != "light";
        bool replace = new ExistingInstallerDialog(dark).ShowDialog() == true;
        if (!replace)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return false;
        }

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
    /// Record the exception for diagnostics without intercepting process termination.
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
    /// Catalog membership does not replace live hardware checks before device work.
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

        // A disk profile overrides only the embedded profile with the same ID.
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
