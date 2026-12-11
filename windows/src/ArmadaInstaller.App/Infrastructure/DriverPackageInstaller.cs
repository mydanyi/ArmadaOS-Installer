using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// Driver repair adapted from ArmadaOS-Freedom (GPL-3.0-or-later). On pnputil exit code 3010,
/// keep the pending-reboot marker and leave the reboot to the user.
/// </summary>
public static class DriverPackageInstaller
{
    public static bool HasBundledPackages(string driversDir) =>
        Directory.Exists(driversDir) && FindInf(driversDir, "qualcomm") is not null;

    private static string? FindInf(string driversDir, string subdirectory)
    {
        string directory = Path.Combine(driversDir, subdirectory);
        if (!Directory.Exists(directory))
        {
            return null;
        }

        return Directory.EnumerateFiles(directory, "*.inf", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Installs the needed bundled packages. Returns the last pnputil exit code (0 success,
    /// 3010 reboot required). A cancelled UAC prompt surfaces as
    /// <see cref="System.ComponentModel.Win32Exception"/> 1223.
    /// </summary>
    public static async Task<int> InstallAsync(
        string pendingRebootMarker,
        string driversDir,
        bool needQualcomm,
        bool needAndroid,
        Action<UiMessage> report)
    {
        // If nothing is missing, reinstall all packages as a repair.
        if (!needQualcomm && !needAndroid)
        {
            needQualcomm = true;
            needAndroid = true;
        }

        var packages = new List<string>();
        if (needQualcomm && FindInf(driversDir, "qualcomm") is string qualcomm)
        {
            packages.Add(qualcomm);
        }

        if (needAndroid)
        {
            foreach (string vendor in new[] { "google", "oplus" })
            {
                string directory = Path.Combine(driversDir, "android", vendor);
                if (Directory.Exists(directory))
                {
                    packages.AddRange(Directory.EnumerateFiles(directory, "*.inf", SearchOption.TopDirectoryOnly)
                        .OrderBy(path => path, StringComparer.Ordinal));
                }
            }
        }

        if (packages.Count == 0)
        {
            throw new IOException(Localization.T("Drivers.PackagesMissing"));
        }

        // Marker first: if elevation or installation dies mid-way, the next check still knows
        // a reboot may be pending.
        Directory.CreateDirectory(Path.GetDirectoryName(pendingRebootMarker)!);
        await File.WriteAllTextAsync(pendingRebootMarker, DateTime.UtcNow.ToString("O"));

        int lastExit = 0;
        foreach (string inf in packages)
        {
            report(Localization.M("Dynamic.Raw", $"pnputil /add-driver \"{inf}\" /install"));
            var start = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = $"/add-driver \"{inf}\" /install",
                UseShellExecute = true,
                Verb = "runas",
            };

            using Process process = Process.Start(start)
                ?? throw new IOException(Localization.T("Drivers.PnputilStartFailed"));
            await process.WaitForExitAsync();
            lastExit = process.ExitCode;
            report(Localization.M("Drivers.ExitCode", lastExit, Path.GetFileName(inf)));
            if (lastExit != 0 && lastExit != 3010)
            {
                break;
            }
        }

        if (lastExit == 0)
        {
            TryDeleteMarker(pendingRebootMarker);
        }

        return lastExit;
    }

    public static void TryDeleteMarker(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Keep the marker; the next check will still gate on it.
        }
    }
}
