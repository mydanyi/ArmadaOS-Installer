using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.App;

public partial class MainWindow
{
    private DeviceProfile? ResolveProfileTemplate(ArmadaSupportedDevice? device, string hardwareId)
    {
        var dialog = new ProfileImportDialog(device, hardwareId) { Owner = this };
        return dialog.ShowDialog() == true ? dialog.Profile : null;
    }
}
