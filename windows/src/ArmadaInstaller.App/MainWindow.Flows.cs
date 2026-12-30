using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ArmadaInstaller.Core;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Images;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.Recovery;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.App;

/// <summary>
/// Render confirmations from the frozen Core plan; do not recalculate partition sizes in the UI.
/// </summary>
public partial class MainWindow
{
    private UpstreamImageInfo? _image;
    private CapacityRange? _range;
    private InstallPlan? _installPlan;
    private VerifiedBackup? _restoreBackup;
    private RestorePlan? _restorePlan;
    private string _backupRoot = string.Empty;
    private string _restoreRoot = string.Empty;
    private string _restoreScratch = string.Empty;
    private string? _restorePackageDirectory;

    private void ResetFlowState()
    {
        CleanupRestorePackage();
        _image = null;
        _range = null;
        _installPlan = null;
        _restoreBackup = null;
        _restorePlan = null;
        _backupRoot = string.Empty;
        _restoreRoot = string.Empty;
        _restoreScratch = string.Empty;
        _guidePage = 0;
        SetRawText(ImageInfoText, string.Empty);
        SetRawText(InstallDeviceInfoText, string.Empty);
        SetRawText(BackupDeviceInfoText, string.Empty);
        SetRawText(RestoreDeviceInfoText, string.Empty);
        SetRawText(BackupDirText, string.Empty);
        SetRawText(BackupCoverageText, string.Empty);
        SetRawText(BackupSummaryText, string.Empty);
        SetRawText(RestoreDirText, string.Empty);
        SetRawText(RestorePlanText, string.Empty);
        SetRawText(RestoreConfirmText, string.Empty);
        SetRawText(PlanText, string.Empty);
        CapacitySlider.IsEnabled = false;
        SetText(CapacityText, "Install.CapacityInitial");
        ChkInstallRisk.IsChecked = false;
        ChkRestoreRisk.IsChecked = false;
        BtnExecuteInstall.IsEnabled = false;
        BtnStartBackup.IsEnabled = false;
        BtnExecuteRestore.IsEnabled = false;
        BtnVerifyRestore.IsEnabled = false;
    }

    private void CleanupRestorePackage()
    {
        if (_restorePackageDirectory is null)
        {
            return;
        }

        string directory = _restorePackageDirectory;
        _restorePackageDirectory = null;
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log("Restore.CleanupFailedLog", directory, exception.Message);
        }
    }

    private bool CanEnterStep(int step)
    {
        if (_busy)
        {
            return false;
        }

        return (_function, step) switch
        {
            ("install", 1) => _device.Snapshot is not null && _range is { IsInstallable: true },
            ("install", 2) => _image is not null && _range is { IsInstallable: true },
            ("backup", 1) => _device.Snapshot is not null,
            ("backup", 2) => _device.Snapshot is not null && _backupRoot.Length > 0,
            ("restore", 1) => _device.Session is not null,
            ("restore", 2) => _restorePlan is not null,
            _ => false,
        };
    }

    private string StepRefusal(int step) => T((_function, step) switch
    {
        ("install", 1) => "StepRefusal.InstallDevice",
        ("install", 2) => "StepRefusal.InstallImage",
        ("backup", 1) => "StepRefusal.BackupDevice",
        ("backup", 2) => "StepRefusal.BackupDirectory",
        ("restore", 1) => "StepRefusal.RestoreDevice",
        ("restore", 2) => "StepRefusal.RestoreBackup",
        _ => "StepRefusal.Generic",
    });

    private async void BtnPickImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = T("Install.ImageFilter"),
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var token = BeginFlow();
            Log("Install.ImageValidatingLog", dialog.FileName);
            long lastReportedMiB = -256;
            _image = await UpstreamImage.InspectAsync(
                dialog.FileName, null, ChkFullValidate.IsChecked == true,
                new Progress<long>(bytes =>
                {
                    long mib = bytes / 1024 / 1024;
                    if (mib >= lastReportedMiB + 256)
                    {
                        lastReportedMiB = mib;
                        Log("Install.ImageProgressLog", mib);
                    }
                }), token);

            SetText(
                ImageInfoText,
                "Install.ImageInfo",
                _image.Version is null ? (object)M("Common.Unknown") : _image.Version,
                _image.GzLength / 1024 / 1024,
                _image.GzSha256,
                _image.Esp.LengthBytes / 1024 / 1024,
                _image.EspVolumeLabel,
                _image.EspVolumeId.ToString("X8"),
                _image.Boot.LengthBytes / 1024 / 1024,
                _image.Boot.FsUuidHex,
                _image.RootFsTotalBytes / (double)InstallConstants.Gibibyte,
                _image.Root.FsUuidHex,
                string.Join(", ", _image.EspTopLevelEntries),
                _image.DecompressedBytes is null
                    ? M("Dynamic.Empty")
                    : M("Install.Decompressed", _image.DecompressedBytes / 1024 / 1024 / 1024));
            Log("Install.ImageValidatedLog");
            if (_range is not null && _device.Snapshot is not null)
            {
                UpdateCapacityText();
            }
        }
        catch (Exception exception)
        {
            _image = null;
            FlowFailure(exception, "Operations.ImageValidation");
        }
        finally
        {
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private async void BtnInstallDetect_Click(object sender, RoutedEventArgs e) => await DetectInstallAsync(true);

    private async void BtnInstallDetectManual_Click(object sender, RoutedEventArgs e) => await DetectInstallAsync(false);

    private async Task DetectInstallAsync(bool viaAndroid)
    {
        _range = null;
        _installPlan = null;
        CapacitySlider.IsEnabled = false;
        BtnExecuteInstall.IsEnabled = false;
        SetRawText(InstallDeviceInfoText, string.Empty);
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            await (viaAndroid ? _device.EnsureSessionFromAndroidAsync(Log, token) : _device.EnsureSessionAsync(Log, token));
            DeviceSnapshot snapshot = await _device.CaptureSnapshotAsync(Log, token);

            _range = InstallPlanner.AssessLayout(snapshot);
            if (!_range.IsInstallable)
            {
                SetRawText(InstallDeviceInfoText, _range.RefusalReason);
                CapacitySlider.IsEnabled = false;
                MessageBox.Show(this, _range.RefusalReason, T("Install.LayoutUnsupported"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetText(
                InstallDeviceInfoText,
                "Install.DeviceInfo",
                _device.Profile!.Model,
                snapshot.SerialHex,
                _range.CurrentAndroidGiB,
                _range.MinimumGiB,
                _range.MaximumGiB);
            CapacitySlider.Minimum = _range.MinimumGiB;
            CapacitySlider.Maximum = _range.MaximumGiB;
            CapacitySlider.Value = _range.RecommendedGiB;
            CapacitySlider.IsEnabled = true;
            SetText(
                CapacityText,
                "Install.CapacityWithoutImage",
                _range.RecommendedGiB,
                _range.CurrentAndroidGiB);
            Log("Install.DeviceValidatedLog");
        }
        catch (Exception exception)
        {
            FlowFailure(exception, "Operations.DeviceDetection");
        }
        finally
        {
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private void CapacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_range is null || _device.Snapshot is null || _image is null || !IsLoaded)
        {
            return;
        }

        try
        {
            UpdateCapacityText();
        }
        catch (Exception)
        {
            // The slider fires before the page is fully bound; ignore early events.
        }
    }

    private void UpdateCapacityText()
    {
        SliderReading reading = InstallPlanner.ReadSlider(
            _range!, _device.Snapshot!, _image!, (int)CapacitySlider.Value);
        SetText(
            CapacityText,
            "Install.CapacityWithImage",
            reading.AndroidGiB,
            _range!.CurrentAndroidGiB,
            reading.LinuxTotalBytes / (double)InstallConstants.Gibibyte,
            reading.RootPartitionBytes / (double)InstallConstants.Gibibyte,
            _image!.RootFsTotalBytes / (double)InstallConstants.Gibibyte);
    }

    private async Task<bool> PrepareInstallPlanAsync()
    {
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            string work = _work.NewSessionDirectory("install");

            _work.RequireInstallSpace(InstallPlanner.EstimateWorkBytes(_image!, _range!.SectorSize));

            Log("Install.PreparingPlanLog");
            _installPlan = await InstallPlanner.PrepareInstallAsync(
                _device.RequireSnapshot(), _image!, (int)CapacitySlider.Value, work,
                cancellationToken: token, openAblSession: _device.RequireSession(),
                openAblLanguage: (byte)OpenAblLanguageId);

            RenderInstallPlanText();
            BtnExecuteInstall.IsEnabled = true;
            Log("Install.PlanFrozenLog");
            return true;
        }
        catch (Exception exception)
        {
            _installPlan = null;
            FlowFailure(exception, "Operations.InstallPlan");
            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderInstallPlanText()
    {
        if (_installPlan is null)
        {
            return;
        }

        InstallPlan plan = _installPlan;
        string writes = string.Join(T("Install.WriteSeparator"), plan.EnumerateWrites()
            .Select(item => T(
                "Install.WriteEntry",
                item.Id,
                item.Lun,
                item.StartSector,
                Core.CoreLocalization.FormatByteCount(item.LengthBytes))));
        SetText(PlanText, "Install.PlanSummary", plan.ConfirmationSummary, writes);
    }

    private async void BtnExecuteInstall_Click(object sender, RoutedEventArgs e)
    {
        if (ChkInstallRisk.IsChecked != true)
        {
            MessageBox.Show(this, T("Flow.RiskConfirmationRequired"), T("Install.ConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        InstallPlan plan = _installPlan!;
        var choice = MessageBox.Show(
            this,
            T("Install.ConfirmationPrompt", plan.ConfirmationSummary),
            T("Install.ConfirmationTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (choice != MessageBoxResult.Yes)
        {
            Log("Flow.CancelledNoWrites");
            return;
        }

        var lastUpdate = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            int seconds = (int)lastUpdate.Elapsed.TotalSeconds;
            InstallLastUpdateText.Text = seconds >= 5 ? T("Install.LastUpdate", seconds) : string.Empty;
        };
        bool showingProgress = true;
        void HideProgress()
        {
            showingProgress = false;
            timer.Stop();
            InstallProgressPanel.Visibility = Visibility.Collapsed;
        }
        void ShowStage(string message)
        {
            if (!showingProgress) return;
            InstallStageText.Text = message;
            InstallTransferText.Text = string.Empty;
            InstallTransferBar.IsIndeterminate = true;
            InstallLastUpdateText.Text = string.Empty;
            lastUpdate.Restart();
        }
        var progress = new Progress<EdlTransferProgress>(update =>
        {
            if (!showingProgress) return;
            lastUpdate.Restart();
            InstallLastUpdateText.Text = string.Empty;
            bool transferring = update.Phase == EdlTransferPhase.Transferring;
            InstallTransferBar.IsIndeterminate = !transferring || update.CompletedBytes == 0;
            if (!transferring)
            {
                InstallTransferText.Text = T(update.Phase == EdlTransferPhase.CheckingInput
                    ? "Install.CheckInput" : "Install.CheckReadback");
                return;
            }

            double percent = 100.0 * update.CompletedBytes / update.TotalBytes;
            InstallTransferBar.Value = percent;
            string direction = T(update.Direction == EdlTransferDirection.Write
                ? "Install.WritePhase" : "Install.ReadPhase");
            InstallTransferText.Text = T("Install.ByteProgress", direction, percent,
                CoreLocalization.FormatByteCount(update.CompletedBytes),
                CoreLocalization.FormatByteCount(update.TotalBytes));
        });

        SetBusy(true);
        try
        {
            var token = BeginFlow();
            // The payloads are staged now. Check the actual remaining space before the first write.
            _work.RequireInstallSpace(plan.ReadbackBytes);
            BtnExecuteInstall.IsEnabled = false;
            BtnCancelInstall.IsEnabled = true;
            Log("Install.WriteStartedLog");
            ShowStage(T("Install.CheckPayloads"));
            InstallProgressPanel.Visibility = Visibility.Visible;
            timer.Start();

            string executionScratch = Path.Combine(plan.WorkDirectory, "scratch");
            Directory.CreateDirectory(executionScratch);
            var result = await Core.Execution.InstallExecutor.ExecuteAsync(
                plan, _device.RequireSession(), executionScratch,
                confirmed: true, report: new Progress<string>(message =>
                {
                    LogRaw(message);
                    ShowStage(message);
                }), cancellationToken: token, resetAfterVerified: true, transferProgress: progress);

            HideProgress();

            if (result.ResetAccepted)
            {
                Log("Install.SuccessLog");
                MessageBox.Show(this,
                    T("Install.Success", result.Items.Count),
                    T("Install.SuccessTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Log("Install.ResetUnknownLog", result.ResetFailure);
                MessageBox.Show(this,
                    T("Install.ResetUnknown", result.Items.Count, result.ResetFailure),
                    T("Install.ResetUnknownTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception exception)
        {
            HideProgress();
            FlowFailure(exception, "Operations.InstallExecution");
        }
        finally
        {
            BtnCancelInstall.IsEnabled = false;
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private async void BtnBackupDetect_Click(object sender, RoutedEventArgs e) => await DetectBackupAsync(true);

    private async void BtnBackupDetectManual_Click(object sender, RoutedEventArgs e) => await DetectBackupAsync(false);

    private async Task DetectBackupAsync(bool viaAndroid)
    {
        BtnStartBackup.IsEnabled = false;
        SetRawText(BackupDeviceInfoText, string.Empty);
        SetRawText(BackupCoverageText, string.Empty);
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            await (viaAndroid ? _device.EnsureSessionFromAndroidAsync(Log, token) : _device.EnsureSessionAsync(Log, token));
            DeviceSnapshot snapshot = await _device.CaptureSnapshotAsync(Log, token);
            object?[] deviceInfo =
            {
                _device.Profile!.Model,
                snapshot.SerialHex,
                snapshot.Luns.Count,
            };
            SetText(BackupDeviceInfoText, "Backup.DeviceInfo", deviceInfo);
            SetText(BackupCoverageText, "Backup.DeviceInfo", deviceInfo);
            BtnStartBackup.IsEnabled = _backupRoot.Length > 0;
            Log("Backup.DeviceConnectedLog");
        }
        catch (Exception exception)
        {
            FlowFailure(exception, "Operations.DeviceDetection");
        }
        finally
        {
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private void BtnPickBackupDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("Backup.DirectoryDialogTitle"),
        };
        if (dialog.ShowDialog(this) == true)
        {
            _backupRoot = dialog.FolderName;
            SetRawText(BackupDirText, _backupRoot);
            BtnStartBackup.IsEnabled = _device.Snapshot is not null;
            ShowStep(_step);
        }
    }

    private async void BtnStartBackup_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            BtnStartBackup.IsEnabled = false;
            BtnCancelBackup.IsEnabled = true;

            string baseName = "armada-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string backupDirectory = Path.Combine(_backupRoot, baseName);
            Log("Backup.StartedLog", baseName);

            BackupManifest manifest;
            try
            {
                manifest = await BackupCapturer.CaptureAsync(
                    _device.RequireSession(), _device.RequireSnapshot(), backupDirectory,
                    BackupCapturer.DefaultChunkBytes,
                    progress: new Progress<BackupChunkProgress>(piece =>
                        Log(
                            "Backup.ChunkCapturedLog",
                            piece.RegionId,
                            piece.ChunkIndex,
                            Core.CoreLocalization.FormatByteCount(piece.RawBytes))),
                    cancellationToken: token);
            }
            catch
            {
                Log("Backup.CaptureFailedLog");
                throw;
            }

            BackupPackageInfo package;
            try
            {
                Log("Backup.PackagingLog");
                package = await BackupPackage.CreateAsync(backupDirectory, cancellationToken: token);
            }
            catch (Exception exception)
            {
                Log("Backup.PackageFailedLog", backupDirectory, exception.Message);
                MessageBox.Show(this,
                    T("Backup.PackageFailed", backupDirectory, exception.Message),
                    T("Backup.DirectoryRetainedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool stagingRemoved = true;
            try
            {
                Directory.Delete(backupDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                stagingRemoved = false;
                Log("Backup.StagingCleanupFailedLog", exception.Message);
            }

            Log(
                "Backup.SuccessLog",
                package.Path,
                package.Bytes / 1024.0 / 1024 / 1024,
                package.Sha256);
            MessageBox.Show(this,
                T(
                    "Backup.Success",
                    package.Path,
                    package.Bytes / 1024.0 / 1024 / 1024,
                    manifest.Regions.Count,
                    manifest.Chunks.Count,
                    stagingRemoved ? M("Dynamic.Empty") : M("Backup.StagingRemaining", backupDirectory)),
                T("Backup.SuccessTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            FlowFailure(exception, "Operations.Backup");
        }
        finally
        {
            BtnCancelBackup.IsEnabled = false;
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private async void BtnRestoreDetect_Click(object sender, RoutedEventArgs e) => await DetectRestoreAsync(false);

    private async void BtnRestoreFromAndroid_Click(object sender, RoutedEventArgs e) => await DetectRestoreAsync(true);

    private async Task DetectRestoreAsync(bool viaAndroid)
    {
        SetRawText(RestoreDeviceInfoText, string.Empty);
        BtnVerifyRestore.IsEnabled = false;
        CleanupRestorePackage();
        _restoreBackup = null;
        _restorePlan = null;
        BtnExecuteRestore.IsEnabled = false;
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            await (viaAndroid ? _device.EnsureSessionFromAndroidAsync(Log, token) : _device.EnsureSessionAsync(Log, token));
            SetText(RestoreDeviceInfoText, "Restore.DeviceInfo", _device.Profile!.Model);
            BtnVerifyRestore.IsEnabled = _restoreRoot.Length > 0;
            Log("Restore.SessionEstablishedLog");
        }
        catch (Exception exception)
        {
            FlowFailure(exception, "Operations.DeviceDetection");
        }
        finally
        {
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private void BtnPickRestoreDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = T("Restore.PickerTitle"),
            Filter = T("Restore.PickerFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            _restoreRoot = string.Equals(Path.GetFileName(dialog.FileName), "manifest.json", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(dialog.FileName)!
                : dialog.FileName;
            SetRawText(RestoreDirText, _restoreRoot);
            BtnVerifyRestore.IsEnabled = _device.Session is not null;
        }
    }

    private async void BtnVerifyRestore_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            var token = BeginFlow();
            CleanupRestorePackage();
            _restoreBackup = null;
            _restorePlan = null;
            _restoreScratch = _work.NewSessionDirectory("restore");

            string source = _restoreRoot;
            if (File.Exists(source) && Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Log("Restore.ExtractingLog");
                _restorePackageDirectory = Path.Combine(_restoreScratch, "backup-package");
                source = await BackupPackage.ExtractAsync(source, _restorePackageDirectory, token);
            }

            _restoreBackup = RestoreFlow.OpenBackup(source);
            Log("Restore.BackupOpenedLog", _restoreRoot, _restoreBackup.Manifest.Regions.Count);

            _restorePlan = await RestoreFlow.PrepareRestoreAsync(
                _restoreBackup, _device.RequireSession(),
                _restoreScratch,
                report: new Progress<string>(message => LogRaw(message)), cancellationToken: token);

            SetRawText(RestorePlanText, _restorePlan.ConfirmationSummary);
            BtnExecuteRestore.IsEnabled = true;
            Log("Restore.VerifiedLog");
        }
        catch (Exception exception)
        {
            _restorePlan = null;
            FlowFailure(exception, "Operations.RestoreValidation");
        }
        finally
        {
            SetBusy(false);
            ShowStep(_step);
        }
    }

    private async void BtnExecuteRestore_Click(object sender, RoutedEventArgs e)
    {
        if (ChkRestoreRisk.IsChecked != true)
        {
            MessageBox.Show(this, T("Flow.RiskConfirmationRequired"), T("Restore.ConfirmTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RestorePlan plan = _restorePlan!;
        var choice = MessageBox.Show(
            this,
            T("Restore.ConfirmationPrompt", plan.ConfirmationSummary),
            T("Restore.ConfirmationTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (choice != MessageBoxResult.Yes)
        {
            Log("Flow.CancelledNoWrites");
            return;
        }

        SetBusy(true);
        try
        {
            var token = BeginFlow();
            BtnExecuteRestore.IsEnabled = false;
            BtnCancelRestore.IsEnabled = true;

            RestoreResult result = await RestoreFlow.ExecuteRestoreAsync(
                plan, _device.RequireSession(), _restoreScratch,
                report: new Progress<string>(message => LogRaw(message)), cancellationToken: token);

            Log("Restore.SuccessLog", result.Items.Count);
            MessageBox.Show(this,
                T("Restore.Success"),
                T("Restore.SuccessTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            CleanupRestorePackage();
            _restorePlan = null;
            _restoreBackup = null;
            BtnExecuteRestore.IsEnabled = false;
        }
        catch (Exception exception)
        {
            FlowFailure(exception, "Operations.RestoreExecution");
        }
        finally
        {
            BtnCancelRestore.IsEnabled = false;
            SetBusy(false);
            ShowStep(_step);
        }
    }
}
