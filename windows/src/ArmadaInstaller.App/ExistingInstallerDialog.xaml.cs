using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;

namespace ArmadaInstaller.App;

internal enum ExistingInstallerDialogReason
{
    Running,
    Busy,
    Unavailable,
}

/// <summary>Branded single-instance choice and its busy/unavailable outcomes.</summary>
internal partial class ExistingInstallerDialog : Window
{
    private const int DwmUseImmersiveDarkMode = 20;

    internal ExistingInstallerDialog(
        bool dark,
        ExistingInstallerDialogReason reason = ExistingInstallerDialogReason.Running)
    {
        InitializeComponent();
        Resources.MergedDictionaries.Insert(0, new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative),
        });
        SourceInitialized += (_, _) => ApplyNativeTitleBar(dark);
        Language = XmlLanguage.GetLanguage(Localization.Language);

        string promptKey = reason switch
        {
            ExistingInstallerDialogReason.Running => "SingleInstance.Running",
            ExistingInstallerDialogReason.Busy => "SingleInstance.Busy",
            _ => "SingleInstance.Unavailable",
        };
        PromptText.Text = Localization.T(promptKey);
        KeepButton.Content = Localization.T(reason == ExistingInstallerDialogReason.Running
            ? "SingleInstance.Keep"
            : "SingleInstance.Acknowledge");
        ReplaceButton.Visibility = reason == ExistingInstallerDialogReason.Running
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ReplaceExisting(object sender, RoutedEventArgs e) => DialogResult = true;

    private void ApplyNativeTitleBar(bool dark)
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                int value = dark ? 1 : 0;
                _ = DwmSetWindowAttribute(
                    handle, DwmUseImmersiveDarkMode, ref value, sizeof(int));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older Windows builds keep their normal title bar.
        }
    }

    [DllImport("dwmapi.dll", SetLastError = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);
}
