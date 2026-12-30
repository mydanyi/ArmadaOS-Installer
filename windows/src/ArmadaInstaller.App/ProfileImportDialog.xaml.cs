using System.Windows;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.App;

public partial class ProfileImportDialog : Window
{
    public ProfileImportDialog(ArmadaSupportedDevice? fixedDevice, string hardwareId)
    {
        InitializeComponent();
        ModelCombo.ItemsSource = ArmadaDeviceCatalog.Devices;
        ModelCombo.SelectedItem = fixedDevice;
        ModelCombo.IsEnabled = fixedDevice is null;
        if (fixedDevice is not null)
        {
            LeadText.Text = Localization.T("ProfileImport.MissingTemplate", fixedDevice.DisplayName);
        }
        HardwareText.Text = string.IsNullOrWhiteSpace(hardwareId)
            ? Localization.T("ProfileImport.HardwarePending")
            : Localization.T("ProfileImport.HardwareId", hardwareId);
    }

    public DeviceProfile? Profile { get; private set; }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Localization.T("ProfileImport.BrowseTitle"),
        };
        if (dialog.ShowDialog(this) == true)
        {
            FolderText.Text = dialog.FolderName;
            ErrorText.Text = string.Empty;
        }
    }

    private void OnAccept(object sender, RoutedEventArgs e)
    {
        if (ModelCombo.SelectedItem is not ArmadaSupportedDevice device)
        {
            ErrorText.Text = Localization.T("ProfileImport.SelectionRequired");
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(FolderText.Text))
            {
                Profile = ArmadaDeviceCatalog.FindProfileTemplate(
                    device, DeviceProfileCatalog.GetProfiles());
                if (Profile is null)
                {
                    ErrorText.Text = Localization.T("ProfileImport.SelectionRequired");
                    return;
                }
            }
            else
            {
                // An explicit folder is an independent import request, not a reason to re-query and
                // potentially fail on an unrelated duplicate bundled template.
                Profile = RecoveryProfileFactory.CreateFromFolder(device, FolderText.Text);
            }

            DialogResult = true;
        }
        catch (Exception exception)
        {
            Profile = null;
            ErrorText.Text = exception.Message;
        }
    }
}
