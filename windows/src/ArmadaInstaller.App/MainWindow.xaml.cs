using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ArmadaInstaller.App.Infrastructure;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.App;

/// <summary>
/// Shell of the prototype: environment preparation → function cards → per-function step wizard.
/// View structure, palette and step-navigation discipline follow ArmadaOS-Freedom's installer
/// (GPL-3.0-or-later, pinned 8742b1b); all device work still goes through the shared
/// <see cref="AppDeviceContext"/> and frozen Core plans.
/// </summary>
public partial class MainWindow : Window
{
    private const string BilibiliUrl = "https://space.bilibili.com/258786";
    private const string GithubUrl = "https://github.com/mydanyi";

    private readonly WorkDirectoryManager _work = new();
    private readonly AppDeviceContext _device;
    private readonly UserPreferences _preferences = UserPreferences.Load();

    private string _view = "environment";
    private string _function = "install";
    private int _step;
    private bool _busy;
    private bool _dark;
    private int _guidePage;
    private string _viewBeforeAbout = "home";
    private bool _guideCollapsed;

    /// <summary>Current palette choice, shared with owned dialogs for native title-bar tinting.</summary>
    public bool IsDarkTheme => _dark;

    /// <summary>Stable install-flow language values: English 0, Simplified Chinese 1.</summary>
    public InstallerLanguage CurrentLanguage => Localization.CurrentLanguage;
    public bool IsChinese => Localization.IsChinese;
    public int OpenAblLanguageId => Localization.OpenAblLanguageId;

    /// <summary>True while a device flow is running; the single-instance gate refuses to close during one.</summary>
    internal bool IsFlowBusy => _busy;

    public MainWindow()
    {
        InitializeComponent();
        _device = new AppDeviceContext(_work);
        _device.ProfileTemplateResolver = ResolveProfileTemplate;
        _dark = _preferences.Theme != "light";
        InitializeLocalization();
        ApplyTheme();
        // The native title bar can only be tinted once the HWND exists; re-apply after the first
        // render as well, because some Windows builds ignore the attribute before first present.
        SourceInitialized += (_, _) => ApplyDwmDark();
        Loaded += (_, _) => ApplyDwmDark();
        ContentRendered += (_, _) => ApplyDwmDark();
        ShowEnvironment();
        Loaded += async (_, _) => await RunEnvironmentChecksAsync();
    }

    // ------------------------------------------------------------------ theme

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void ApplyTheme()
    {
        var dictionary = new ResourceDictionary
        {
            Source = new Uri(
                _dark ? "Themes/Dark.xaml" : "Themes/Light.xaml",
                UriKind.Relative),
        };

        // The palette lives in APPLICATION resources so every window (main, about, dialogs)
        // resolves the same brushes; slot 0 is always the active theme, styles follow.
        var merged = Application.Current.Resources.MergedDictionaries;
        for (int index = merged.Count - 1; index >= 0; index--)
        {
            Uri source = merged[index].Source;
            if (source is not null &&
                (source.OriginalString.EndsWith("Dark.xaml", StringComparison.Ordinal) ||
                 source.OriginalString.EndsWith("Light.xaml", StringComparison.Ordinal)))
            {
                merged.RemoveAt(index);
            }
        }

        merged.Insert(0, dictionary);

        RenderThemeToggle();
        ApplyDwmDark();
    }

    private void RenderThemeToggle()
    {
        SetText(ThemeToggleLabel, _dark ? "Shell.ThemeLight" : "Shell.ThemeDark");
        ThemeToggle.ToolTip = T(_dark ? "Shell.ThemeLightTooltip" : "Shell.ThemeDarkTooltip");
    }

    private void ApplyDwmDark()
    {
        try
        {
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                int useDark = _dark ? 1 : 0;
                _ = DwmSetWindowAttribute(handle, 20, ref useDark, sizeof(int));
            }
        }
        catch (DllNotFoundException)
        {
            // Older Windows without immersive dark mode: the client area still follows the theme.
        }
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        _dark = !_dark;
        _preferences.Theme = _dark ? "dark" : "light";
        _preferences.Save();
        ApplyTheme();
        RefreshStepVisuals();
    }

    // ------------------------------------------------------------------ views

    private void ShowEnvironment()
    {
        _view = "environment";
        EnvironmentView.Visibility = Visibility.Visible;
        HomeView.Visibility = Visibility.Collapsed;
        WizardView.Visibility = Visibility.Collapsed;
        AboutView.Visibility = Visibility.Collapsed;
        FooterHint.Visibility = Visibility.Visible;
        SetText(FooterHint, "Footer.EnvironmentHint");
        FooterPrev.Visibility = Visibility.Collapsed;
        FooterNext.Visibility = Visibility.Collapsed;
    }

    private void ShowHome()
    {
        _view = "home";
        EnvironmentView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Visible;
        WizardView.Visibility = Visibility.Collapsed;
        AboutView.Visibility = Visibility.Collapsed;
        FooterHint.Visibility = Visibility.Visible;
        SetText(FooterHint, "Footer.HomeHint");
        FooterPrev.Visibility = Visibility.Collapsed;
        FooterNext.Visibility = Visibility.Collapsed;
    }

    private void ShowWizard()
    {
        _view = "wizard";
        EnvironmentView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Collapsed;
        WizardView.Visibility = Visibility.Visible;
        AboutView.Visibility = Visibility.Collapsed;
        FooterHint.Visibility = Visibility.Collapsed;
        FooterPrev.Visibility = Visibility.Visible;
        FooterNext.Visibility = Visibility.Visible;
        RefreshWizardText();
        ShowStep(_step);
    }

    private static string FunctionTitleKey(string function) => function switch
    {
        "install" => "Function.Install.Title",
        "backup" => "Function.Backup.Title",
        "restore" => "Function.Restore.Title",
        _ => "Dynamic.Raw",
    };

    private static string[] StepLabelKeys(string function) => function switch
    {
        "install" => new[] { "Steps.Install.Device", "Steps.Install.Capacity", "Steps.Install.Confirm" },
        "backup" => new[] { "Steps.Backup.Device", "Steps.Backup.Location", "Steps.Backup.Confirm" },
        "restore" => new[] { "Steps.Restore.Device", "Steps.Restore.Select", "Steps.Restore.Confirm" },
        _ => new[] { "Steps.Number1", "Steps.Number2", "Steps.Number3" },
    };

    private void OnSelectFunction(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_busy || sender is not Border { Tag: string tag })
        {
            return;
        }

        _function = tag;
        _step = 0;
        ResetFlowState();
        ShowWizard();
        Log("Log.EnterFunction", M(FunctionTitleKey(_function)));
    }

    private void OnBackToHome(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            MessageBox.Show(this, T("Navigation.Busy"), T("Navigation.PleaseWait"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShowHome();
    }

    private void OnBackToEnvironment(object sender, RoutedEventArgs e) => ShowEnvironment();

    private void OnEnvNext(object sender, RoutedEventArgs e) => ShowHome();

    // ------------------------------------------------------------------ wizard navigation

    private void ShowStep(int step)
    {
        _step = step;
        // Collapse every function's panels first: switching functions must not leave the
        // previous wizard's step content visible underneath the new one.
        foreach (string prefix in new[] { "I", "B", "R" })
        {
            for (int index = 0; index < 3; index++)
            {
                var panel = (StackPanel)FindName(prefix + "Step" + index);
                panel.Visibility = Visibility.Collapsed;
            }
        }

        string activePrefix = _function switch { "install" => "I", "backup" => "B", _ => "R" };
        var active = (StackPanel)FindName(activePrefix + "Step" + step);
        active.Visibility = Visibility.Visible;
        InstallLogCard.Visibility = _function == "install" ? Visibility.Visible : Visibility.Collapsed;
        BackupLogCard.Visibility = _function == "backup" ? Visibility.Visible : Visibility.Collapsed;
        RestoreLogCard.Visibility = _function == "restore" ? Visibility.Visible : Visibility.Collapsed;
        WizardScroll.ScrollToHome();

        GuidanceCard.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (step == 0)
        {
            RenderGuide();
        }

        RefreshStepVisuals();
        FooterPrev.IsEnabled = !_busy && step > 0;
        FooterNext.IsEnabled = !_busy && step < 2 && CanEnterStep(step + 1);
        FooterNext.Visibility = step < 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshStepVisuals()
    {
        for (int index = 0; index < 3; index++)
        {
            var item = (Border)FindName("StepItem" + index);
            var bar = (Border)FindName("StepBar" + index);
            var number = (TextBlock)FindName("StepNum" + index);
            var label = (TextBlock)FindName("StepLabel" + index);
            bool selected = index == _step;
            if (selected)
            {
                item.SetResourceReference(BackgroundProperty, "SelectedBrush");
            }
            else
            {
                item.Background = Brushes.Transparent;
            }

            bar.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            number.SetResourceReference(ForegroundProperty, selected ? "InkBrush" : "MutedBrush");
            label.SetResourceReference(ForegroundProperty, selected ? "InkBrush" : "MutedBrush");
            item.IsEnabled = !_busy;
        }
    }

    private void OnStepClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_busy || sender is not Border { Tag: string tag } || !int.TryParse(tag, out int target))
        {
            return;
        }

        if (target == _step)
        {
            return;
        }

        if (target < _step)
        {
            ShowStep(target);
            return;
        }

        _ = AdvanceToAsync(target);
    }

    private void OnWizardPrev(object sender, RoutedEventArgs e)
    {
        if (!_busy && _step > 0)
        {
            ShowStep(_step - 1);
        }
    }

    private async void OnWizardNext(object sender, RoutedEventArgs e)
    {
        if (!_busy && _step < 2)
        {
            await AdvanceToAsync(_step + 1);
        }
    }

    private async Task AdvanceToAsync(int target)
    {
        while (_step < target)
        {
            int next = _step + 1;
            if (!CanEnterStep(next))
            {
                MessageBox.Show(this, StepRefusal(next), T("Navigation.StepRefusalTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (_function == "install" && next == 2)
            {
                bool prepared = await PrepareInstallPlanAsync();
                if (!prepared)
                {
                    return;
                }
            }

            if (_function == "backup" && next == 2)
            {
                SetText(
                    BackupSummaryText,
                    "Backup.Summary",
                    _device.Profile?.Model,
                    _device.Snapshot?.SerialHex,
                    BackupDirText.Text,
                    _device.Snapshot?.Luns.Count);
            }

            if (_function == "restore" && next == 2)
            {
                SetRawText(RestoreConfirmText, _restorePlan?.ConfirmationSummary);
            }

            ShowStep(next);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        LanguageToggle.IsEnabled = !busy;
        HomeCards.IsEnabled = !busy;
        HomeCards.Opacity = busy ? 0.55 : 1.0;
        BtnEnvRecheck.IsEnabled = !busy;
        BtnEnvNext.IsEnabled = !busy && EnvironmentIsReady;
        RefreshStepVisuals();
        if (_view == "wizard")
        {
            FooterPrev.IsEnabled = !busy && _step > 0;
            FooterNext.IsEnabled = !busy && _step < 2 && CanEnterStep(_step + 1);
        }
    }

    // ------------------------------------------------------------------ guidance card

    private string[] GuideSceneKeys() => _function switch
    {
        "restore" => new[] { "Guide.RestoreScene1", "Guide.RestoreScene2", "Guide.RestoreScene3" },
        _ => new[] { "Guide.AndroidScene1", "Guide.AndroidScene2", "Guide.AndroidScene3" },
    };

    private void RenderGuide()
    {
        string[] sceneKeys = GuideSceneKeys();
        _guidePage = Math.Clamp(_guidePage, 0, sceneKeys.Length - 1);
        string[] chipKeys = _function == "restore"
            ? new[] { "Guide.RestoreChip1", "Guide.RestoreChip2", "Guide.RestoreChip3" }
            : new[] { "Guide.AndroidChip1", "Guide.AndroidChip2", "Guide.AndroidChip3" };
        SetText(GuideChipText0, chipKeys[0]);
        SetText(GuideChipText1, chipKeys[1]);
        SetText(GuideChipText2, chipKeys[2]);
        SetText(GuideSceneText, sceneKeys[_guidePage]);
        // Show the matching vector illustration: A1-A3 for the Android-first install/backup
        // path, R1-R3 for the dual-path restore flow.
        string activeScene = (_function == "restore" ? "SceneR" : "SceneA") + (_guidePage + 1);
        foreach (string name in new[] { "SceneA1", "SceneA2", "SceneA3", "SceneR1", "SceneR2", "SceneR3" })
        {
            ((Canvas)FindName(name)).Visibility = name == activeScene ? Visibility.Visible : Visibility.Collapsed;
        }
        GuideCount.Text = $"{_guidePage + 1} / {sceneKeys.Length}";
        BtnGuidePrev.IsEnabled = _guidePage > 0;
        BtnGuideNext.IsEnabled = _guidePage < sceneKeys.Length - 1;
        for (int index = 0; index < 3; index++)
        {
            var chip = (Border)FindName("GuideChip" + index);
            var text = (TextBlock)FindName("GuideChipText" + index);
            bool selected = index == _guidePage;
            if (selected)
            {
                chip.SetResourceReference(BackgroundProperty, "AccentSoftBrush");
                chip.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            }
            else
            {
                chip.Background = Brushes.Transparent;
                chip.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            }

            text.SetResourceReference(ForegroundProperty, "InkBrush");
            text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }

        GuideBody.Visibility = _guideCollapsed ? Visibility.Collapsed : Visibility.Visible;
        GuidePager.Visibility = _guideCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SetContent(BtnGuideCollapse, _guideCollapsed ? "Guide.Expand" : "Guide.Collapse");
    }

    private void OnGuideChip(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: string tag } && int.TryParse(tag, out int page))
        {
            _guidePage = page;
            RenderGuide();
        }
    }

    private void OnGuidePrev(object sender, RoutedEventArgs e)
    {
        _guidePage = Math.Max(0, _guidePage - 1);
        RenderGuide();
    }

    private void OnGuideNext(object sender, RoutedEventArgs e)
    {
        _guidePage = Math.Min(GuideSceneKeys().Length - 1, _guidePage + 1);
        RenderGuide();
    }

    private void OnGuideReplay(object sender, RoutedEventArgs e) => RenderGuide();

    private void OnGuideCollapse(object sender, RoutedEventArgs e)
    {
        _guideCollapsed = !_guideCollapsed;
        RenderGuide();
    }

    // ------------------------------------------------------------------ shell services

    private void OnOpenBilibili(object sender, RoutedEventArgs e) => OpenUrl(BilibiliUrl);

    private void OnOpenGithub(object sender, RoutedEventArgs e) => OpenUrl(GithubUrl);

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Localization.T("Links.OpenFailed", exception.Message, url),
                Localization.T("Links.OpenFailedTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnShowAbout(object sender, RoutedEventArgs e)
    {
        _viewBeforeAbout = _view;
        _view = "about";
        EnvironmentView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Collapsed;
        WizardView.Visibility = Visibility.Collapsed;
        AboutView.Visibility = Visibility.Visible;
        AboutView.ScrollToHome();
        AboutVersionText.Text = "v" + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0");
        FooterHint.Visibility = Visibility.Visible;
        SetText(FooterHint, "Footer.AboutHint");
        FooterPrev.Visibility = Visibility.Collapsed;
        FooterNext.Visibility = Visibility.Collapsed;
    }

    private void BtnAboutBack_Click(object sender, RoutedEventArgs e)
    {
        switch (_viewBeforeAbout)
        {
            case "environment": ShowEnvironment(); break;
            case "wizard": ShowWizard(); break;
            default: ShowHome(); break;
        }
    }

    private void OnExportDiagnostics(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"armada-diagnostics-{Guid.NewGuid():N}.zip",
            Filter = T("Diagnostics.Filter"),
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            DiagnosticsExporter.Export(
                dialog.FileName,
                environmentText: EnvSummary.Text + "\n" + WorkPathText.Text + "\n" + WorkFreeText.Text,
                profileText: _device.PrepareProfile(),
                workText: T(
                    "Diagnostics.WorkText", _work.RootPath, _work.AvailableFreeBytes, _work.IsLocked),
                toolchainText: T(_device.BundledToolsReady
                    ? "Diagnostics.ToolchainReady"
                    : "Diagnostics.ToolchainNotReady"),
                logText:
                    T("Diagnostics.EnvironmentHeading") + EnvLogBox.Text +
                    T("Diagnostics.InstallHeading") + InstallLogBox.Text +
                    T("Diagnostics.BackupHeading") + BackupLogBox.Text +
                    T("Diagnostics.RestoreHeading") + RestoreLogBox.Text);
            Log("Diagnostics.ExportedLog", dialog.FileName);
            MessageBox.Show(this, T("Diagnostics.Exported", dialog.FileName), T("Shell.ExportDiagnostics"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, T("Diagnostics.ExportFailed", exception.Message), T("Diagnostics.ExportFailedTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ flow plumbing shared with partials

    private CancellationTokenSource? _flowCancellation;

    private CancellationToken BeginFlow()
    {
        _flowCancellation?.Cancel();
        _flowCancellation = new CancellationTokenSource();
        return _flowCancellation.Token;
    }

    private void BtnCancelFlow_Click(object sender, RoutedEventArgs e)
    {
        _flowCancellation?.Cancel();
        Log("Flow.CancelRequested");
    }

    private void FlowFailure(Exception exception, string operationKey)
    {
        Log("Flow.FailedLog", M(operationKey), exception.Message);
        MessageBox.Show(
            this,
            exception.Message,
            T("Flow.FailedTitle", T(operationKey)),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }
}
