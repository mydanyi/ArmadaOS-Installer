using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ArmadaInstaller.App.Infrastructure;
using ArmadaInstaller.Core;

namespace ArmadaInstaller.App;

/// <summary>
/// Environment &amp; driver preparation page. Check semantics (read-only SetupAPI probes,
/// IsReady-only readiness, INF DriverVer display) follow the ported Core driver inspectors;
/// the page layout and gating mirror ArmadaOS-Freedom's environment view (GPL-3.0-or-later).
/// </summary>
public partial class MainWindow
{
    private WindowsDriverCheckResult? _qualcomm;
    private WindowsDriverCheckResult? _adb;
    private WindowsDriverCheckResult? _fastboot;
    private bool _platformReady;
    private bool _toolchainReady;
    private bool _envChecking;

    private bool EnvironmentIsReady =>
        _platformReady && _toolchainReady &&
        _qualcomm is { IsReady: true } && _adb is { IsReady: true } && _fastboot is { IsReady: true } &&
        _work.IsReady;

    private async Task RunEnvironmentChecksAsync()
    {
        if (_envChecking || _busy)
        {
            return;
        }

        _envChecking = true;
        BtnEnvRecheck.IsEnabled = false;
        BtnEnvNext.IsEnabled = false;
        BtnEnvInstallDriver.IsEnabled = false;
        try
        {
            _platformReady =
                RuntimeInformation.OSArchitecture == Architecture.X64 &&
                (Environment.OSVersion.Version.Major >= 10 ||
                 RuntimeInformation.OSDescription.Contains("Windows 10", StringComparison.Ordinal) ||
                 RuntimeInformation.OSDescription.Contains("Windows 11", StringComparison.Ordinal));

            // Read-only SetupAPI/PnP probes; keep them off the UI thread.
            var qualcommTask = Task.Run(() => new WindowsQualcommDriver().Inspect());
            var adbTask = Task.Run(() => new WindowsAndroidDriver().Inspect(AndroidUsbMode.Adb));
            var fastbootTask = Task.Run(() => new WindowsAndroidDriver().Inspect(AndroidUsbMode.Fastboot));
            _qualcomm = await qualcommTask;
            _adb = await adbTask;
            _fastboot = await fastbootTask;

            if (!_work.IsLocked)
            {
                try
                {
                    await _work.ResolveAsync(null);
                }
                catch (Exception exception)
                {
                    Log("Environment.WorkUnavailableLog", exception.Message);
                }
            }

            if (_work.IsReady)
            {
                try
                {
                    await _device.Assets.ExtractAsync(_work.RootPath);
                }
                catch (Exception exception)
                {
                    Log("Environment.AssetExtractFailedLog", exception.Message);
                }
            }

            _toolchainReady = _device.BundledToolsReady;

            RenderEnvironment();
        }
        finally
        {
            _envChecking = false;
            BtnEnvRecheck.IsEnabled = !_busy;
            RenderEnvironmentGates();
        }
    }

    private void RenderEnvironment(bool preserveScroll = false)
    {
        double scrollOffset = EnvironmentView.VerticalOffset;
        CheckRows.Children.Clear();
        AddCheckRow(T("Environment.Windows"),
            _platformReady,
            T(_platformReady ? "Environment.WindowsReady" : "Environment.WindowsUnsupported"),
            null);
        AddCheckRow(T("Environment.Runtime"), true, T("Environment.RuntimeIncluded"), null);
        AddCheckRow(T("Environment.Tools"), _toolchainReady,
            T(_toolchainReady ? "Environment.ToolsReady" : "Environment.ToolsFailed"),
            null);
        AddDriverRow(T("Environment.QualcommDriver"), _qualcomm);
        AddDriverRow(T("Environment.AdbDriver"), _adb);
        AddDriverRow(T("Environment.FastbootDriver"), _fastboot);

        if (_work.IsReady)
        {
            SetRawText(WorkPathText, _work.RootPath);
            SetText(
                WorkFreeText,
                _work.IsLocked ? "Environment.WorkFreeLocked" : "Environment.WorkFree",
                _work.AvailableFreeBytes / 1024.0 / 1024 / 1024);
        }
        else
        {
            SetText(WorkPathText, "Environment.WorkPathUnknown");
            SetText(WorkFreeText, "Environment.WorkUnavailable");
        }

        BtnWorkManual.IsEnabled = !_work.IsLocked && !_busy;
        BtnWorkAuto.IsEnabled = !_work.IsLocked && !_busy;

        SetRawText(EnvSummary, SummaryText());
        EnvSummary.SetResourceReference(ForegroundProperty, EnvironmentIsReady ? "InkBrush" : "WarnBrush");
        RenderEnvironmentGates();
        if (preserveScroll)
        {
            EnvironmentView.ScrollToVerticalOffset(scrollOffset);
        }
        else
        {
            EnvironmentView.ScrollToHome();
        }
    }

    private string SummaryText()
    {
        if (!_platformReady)
        {
            return T("Environment.SummaryWindowsUnsupported");
        }

        if (_qualcomm is null || _adb is null || _fastboot is null)
        {
            return T("Environment.SummaryDriversIncomplete");
        }

        if (!_qualcomm.IsReady || !_adb.IsReady || !_fastboot.IsReady)
        {
            return T("Environment.SummaryDriversMissing");
        }

        if (!_toolchainReady)
        {
            return T("Environment.SummaryToolsNotReady");
        }

        if (!_work.IsReady)
        {
            return T("Environment.SummaryWorkUnavailable");
        }

        return T("Environment.SummaryReady");
    }

    private void RenderEnvironmentGates()
    {
        BtnEnvNext.IsEnabled = !_busy && !_envChecking && EnvironmentIsReady;
        // Freedom semantics: the repair entry is available whenever the platform is ready and the
        // bundled driver packages are unpacked — regardless of whether a driver is currently missing.
        BtnEnvInstallDriver.IsEnabled =
            !_busy && !_envChecking && _platformReady && _device.BundledToolsReady;
        BtnEnvInstallDriver.ToolTip = T(_device.BundledToolsReady
            ? "Environment.InstallDriverTooltip"
            : "Environment.InstallDriverUnavailable");
    }

    private void AddCheckRow(string title, bool ready, string status, string? version)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        var symbol = new TextBlock
        {
            Text = ready ? "✓" : "✗",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Width = 26,
            VerticalAlignment = VerticalAlignment.Top,
        };
        symbol.SetResourceReference(ForegroundProperty, ready ? "AccentBrush" : "DangerBrush");
        row.Children.Add(symbol);

        var column = new StackPanel();
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        };
        titleBlock.SetResourceReference(ForegroundProperty, "InkBrush");
        column.Children.Add(titleBlock);

        var statusBlock = new TextBlock
        {
            Text = status,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        };
        statusBlock.SetResourceReference(ForegroundProperty, "MutedBrush");
        column.Children.Add(statusBlock);

        if (version is not null)
        {
            var versionBlock = new TextBlock
            {
                Text = version,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
            };
            versionBlock.SetResourceReference(ForegroundProperty, "MutedBrush");
            column.Children.Add(versionBlock);
        }

        row.Children.Add(column);
        CheckRows.Children.Add(row);
    }

    private void AddDriverRow(string title, WindowsDriverCheckResult? result)
    {
        if (result is null)
        {
            AddCheckRow(title, false, T("Environment.DriverCheckIncomplete"), null);
            return;
        }

        string status = result.State switch
        {
            WindowsDriverCheckState.Missing => T("Environment.DriverMissing"),
            WindowsDriverCheckState.Prepared => T("Environment.DriverPrepared"),
            WindowsDriverCheckState.Connected => T("Environment.DriverConnected"),
            WindowsDriverCheckState.Problem => T(
                "Environment.DriverProblem", result.Detail ?? T("Environment.UnknownReason")),
            WindowsDriverCheckState.Unknown => T(
                "Environment.DriverUnknown", result.Detail ?? T("Environment.QueryFailed")),
            _ => T("Environment.DriverUnsupported"),
        };
        string version = result.DriverVersion is null
            ? T("Environment.DriverVersionUnknown")
            : T("Environment.DriverVersion", result.DriverVersion);
        AddCheckRow(title, result.IsReady, status, version);
    }

    private async void OnEnvRecheck(object sender, RoutedEventArgs e) => await RunEnvironmentChecksAsync();

    private async void OnWorkManual(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("Environment.WorkDialogTitle") };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await _work.ResolveAsync(dialog.FolderName);
            Log("Environment.WorkChangedLog", _work.RootPath);
            await ReextractAssetsAsync();
        }
        catch (Exception exception)
        {
            Log("Environment.WorkChangeFailedLog", exception.Message);
            MessageBox.Show(this, exception.Message, T("Environment.WorkChangeFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        RenderEnvironment();
    }

    private async void OnWorkAuto(object sender, RoutedEventArgs e)
    {
        try
        {
            await _work.ResolveAsync(null);
            Log("Environment.WorkAutoSelectedLog", _work.RootPath);
            await ReextractAssetsAsync();
        }
        catch (Exception exception)
        {
            Log("Environment.WorkAutoFailedLog", exception.Message);
        }

        RenderEnvironment();
    }

    /// <summary>
    /// Re-packs the bundled tools under the freshly resolved work root so the asset directory
    /// always tracks the active work location; extraction re-verifies length + SHA-256.
    /// </summary>
    private async Task ReextractAssetsAsync()
    {
        try
        {
            await _device.Assets.ExtractAsync(_work.RootPath);
            _toolchainReady = _device.BundledToolsReady;
        }
        catch (Exception exception)
        {
            _toolchainReady = _device.BundledToolsReady;
            Log("Environment.AssetExtractFailedLog", exception.Message);
        }
    }

    private async void OnEnvInstallDriver(object sender, RoutedEventArgs e)
    {
        if (_busy || _envChecking)
        {
            return;
        }

        SetBusy(true);
        try
        {
            Log("Environment.DriverInstallStarted");
            int exit = await DriverPackageInstaller.InstallAsync(
                Path.Combine(_work.RootPath, "qualcomm-driver-pending-reboot.txt"),
                _device.BundledDriversDir,
                needQualcomm: _qualcomm is { IsReady: false },
                needAndroid: _adb is { IsReady: false } || _fastboot is { IsReady: false },
                report: Log);

            if (exit == 3010)
            {
                Log("Environment.DriverRebootPendingLog");
                MessageBox.Show(this,
                    T("Environment.DriverRebootPending"),
                    T("Environment.RebootRequired"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (exit == 0)
            {
                Log("Environment.DriverInstallCompleted");
            }
            else
            {
                Log("Environment.DriverInstallExit", exit);
            }
        }
        catch (Exception exception)
        {
            Log("Environment.DriverInstallFailedLog", exception.Message);
            MessageBox.Show(this, exception.Message, T("Environment.DriverInstallFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
            await RunEnvironmentChecksAsync();
        }
    }
}
