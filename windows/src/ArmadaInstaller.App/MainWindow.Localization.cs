using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using ArmadaInstaller.Core;

namespace ArmadaInstaller.App;

/// <summary>
/// Language switching for the shell. Only text resources and App-owned renderings are replaced;
/// navigation, selected files, device state, sliders, checkboxes and active operations are retained.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<(object Target, string Property), LocalizedProperty> _localizedProperties = new();
    private readonly List<LocalizedLogEntry> _localizedLogEntries = new();

    private void InitializeLocalization()
    {
        Localization.Initialize(_preferences.Language);
        CoreLocalization.SetLanguage(Localization.Language);
        Localization.ApplyResources(Application.Current.Resources);
        ApplyWindowLanguage();
    }

    private string T(string key, params object?[] args) => Localization.T(key, args);

    private UiMessage M(string key, params object?[] args) => Localization.M(key, args);

    private void SetText(TextBlock target, string key, params object?[] args) =>
        SetText(target, M(key, args));

    private void SetText(TextBlock target, UiMessage message) =>
        Register(target, "Text", value => target.Text = value, message);

    private void SetText(TextBox target, string key, params object?[] args) =>
        SetText(target, M(key, args));

    private void SetText(TextBox target, UiMessage message) =>
        Register(target, "Text", value => target.Text = value, message);

    private void SetRawText(TextBlock target, string? value) =>
        SetText(target, "Dynamic.Raw", value ?? string.Empty);

    private void SetRawText(TextBox target, string? value) =>
        SetText(target, "Dynamic.Raw", value ?? string.Empty);

    private void SetContent(ContentControl target, string key, params object?[] args) =>
        Register(target, "Content", value => target.Content = value, M(key, args));

    private void Register(object target, string property, Action<string> apply, UiMessage message)
    {
        var slot = (target, property);
        if (_localizedProperties.TryGetValue(slot, out LocalizedProperty? existing))
        {
            existing.Update(message);
        }
        else
        {
            _localizedProperties[slot] = new LocalizedProperty(apply, message);
        }

        apply(Localization.Format(message));
    }

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        bool invalidateInstallPlan = _installPlan is not null;
        InstallerLanguage language = Localization.IsChinese
            ? InstallerLanguage.English
            : InstallerLanguage.ChineseSimplified;
        Localization.SetLanguage(language);
        CoreLocalization.SetLanguage(Localization.Language);
        if (invalidateInstallPlan)
        {
            _installPlan = null;
            BtnExecuteInstall.IsEnabled = false;
        }

        _preferences.Language = Localization.Language;
        _preferences.Save();

        Localization.ApplyResources(Application.Current.Resources);
        ApplyWindowLanguage();
        RerenderLocalizedMessages();
        RefreshLanguageDependentText();
        if (invalidateInstallPlan)
        {
            SetText(PlanText, "Install.PlanLanguageChanged");
            Log("Install.PlanLanguageChangedLog");
        }
    }

    private void RerenderLocalizedMessages()
    {
        foreach (LocalizedProperty property in _localizedProperties.Values)
        {
            property.Render();
        }

        RerenderLocalizedLogs();
    }

    private void RefreshLanguageDependentText()
    {
        RenderThemeToggle();
        RefreshWizardText();
        RenderEnvironment(preserveScroll: true);
        if (_view == "wizard" && _step == 0)
        {
            RenderGuide();
        }

        RenderInstallPlanText();
    }

    private void RefreshWizardText()
    {
        string functionKey = FunctionTitleKey(_function);
        if (functionKey == "Dynamic.Raw")
        {
            SetRawText(SidebarFunctionName, _function);
        }
        else
        {
            SetText(SidebarFunctionName, functionKey);
        }

        string[] keys = StepLabelKeys(_function);
        SetText(StepLabel0, keys[0]);
        SetText(StepLabel1, keys[1]);
        SetText(StepLabel2, keys[2]);
    }

    private void ApplyWindowLanguage()
    {
        try
        {
            Language = XmlLanguage.GetLanguage(Localization.Language);
        }
        catch (ArgumentException)
        {
            // Keep the system layout language if a platform rejects a valid-looking culture tag.
        }
    }

    private void Log(string key, params object?[] args) => Log(M(key, args));

    private void LogRaw(string message) => Log(M("Dynamic.Raw", message));

    private void Log(UiMessage message)
    {
        Dispatcher.Invoke(() =>
        {
            TextBox box = _view switch
            {
                "environment" => EnvLogBox,
                "wizard" => _function switch
                {
                    "backup" => BackupLogBox,
                    "restore" => RestoreLogBox,
                    _ => InstallLogBox,
                },
                _ => InstallLogBox,
            };

            var entry = new LocalizedLogEntry(
                box,
                DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                message);
            _localizedLogEntries.Add(entry);
            box.AppendText(entry.Render());
            box.ScrollToEnd();
        });
    }

    private void RerenderLocalizedLogs()
    {
        foreach (TextBox box in new[] { EnvLogBox, InstallLogBox, BackupLogBox, RestoreLogBox })
        {
            box.Clear();
        }

        foreach (LocalizedLogEntry entry in _localizedLogEntries)
        {
            entry.Box.AppendText(entry.Render());
        }

        TextBox active = _view switch
        {
            "environment" => EnvLogBox,
            "wizard" => _function switch
            {
                "backup" => BackupLogBox,
                "restore" => RestoreLogBox,
                _ => InstallLogBox,
            },
            _ => InstallLogBox,
        };
        active.ScrollToEnd();
    }

    private sealed class LocalizedProperty
    {
        private readonly Action<string> _apply;

        internal LocalizedProperty(Action<string> apply, UiMessage message)
        {
            _apply = apply;
            Message = message;
        }

        private UiMessage Message { get; set; }

        internal void Update(UiMessage message) => Message = message;

        internal void Render() => _apply(Localization.Format(Message));
    }

    private sealed class LocalizedLogEntry
    {
        internal LocalizedLogEntry(TextBox box, string timestamp, UiMessage message)
        {
            Box = box;
            Timestamp = timestamp;
            Message = message;
        }

        internal TextBox Box { get; }
        private string Timestamp { get; }
        private UiMessage Message { get; }

        internal string Render() =>
            $"[{Timestamp}] {Localization.Format(Message)}\n";
    }
}
