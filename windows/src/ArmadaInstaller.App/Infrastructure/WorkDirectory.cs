using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// Work root selection follows ArmadaOS-Freedom's InstallerWorkDirectory (GPL-3.0-or-later,
/// 8742b1b). The first session locks the root for the lifetime of the process.
/// </summary>
public sealed class WorkDirectoryManager
{
    private const long MinimumWorkingReserveBytes = 1024L * 1024 * 1024;
    private static readonly HashSet<string> AllowedFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "NTFS", "ReFS", "exFAT",
    };

    public string RootPath { get; private set; } = string.Empty;
    public long AvailableFreeBytes { get; private set; }
    public bool IsReady { get; private set; }
    public bool IsLocked { get; private set; }

    public static string DefaultRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ArmadaInstaller", "Work");

    /// <summary>
    /// Resolves the work root. <paramref name="manualParent"/> null means auto-select; otherwise the
    /// root becomes <c>&lt;manualParent&gt;\ArmadaInstaller\Work</c>. Both paths re-check free space
    /// and writability before being accepted.
    /// </summary>
    public async Task ResolveAsync(string? manualParent)
    {
        if (IsLocked)
        {
            throw new IOException(Localization.T("Work.DirectoryLocked"));
        }

        if (manualParent is not null)
        {
            string root = Path.Combine(manualParent, "ArmadaInstaller", "Work");
            long free = await PrepareAndProbeAsync(root);
            RootPath = root;
            AvailableFreeBytes = free;
            IsReady = true;
            return;
        }

        var candidates = new List<(string Root, long Free)>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? localAppDataRoot = Path.GetPathRoot(localAppData);

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
                !AllowedFileSystems.Contains(drive.DriveFormat))
            {
                continue;
            }

            string root = string.Equals(drive.RootDirectory.FullName, localAppDataRoot, StringComparison.OrdinalIgnoreCase)
                ? DefaultRoot
                : Path.Combine(drive.RootDirectory.FullName, "ArmadaInstaller", "Work");

            long free = FreeBytesAtDeepestExistingAncestor(root);
            if (free >= MinimumWorkingReserveBytes)
            {
                candidates.Add((root, free));
            }
        }

        foreach (var candidate in candidates.OrderByDescending(entry => entry.Free).ThenBy(entry => entry.Root, StringComparer.Ordinal))
        {
            try
            {
                long free = await PrepareAndProbeAsync(candidate.Root);
                RootPath = candidate.Root;
                AvailableFreeBytes = free;
                IsReady = true;
                return;
            }
            catch (IOException)
            {
                // Try the next candidate volume.
            }
            catch (UnauthorizedAccessException)
            {
                // Try the next candidate volume.
            }
        }

        IsReady = false;
        throw new IOException(Localization.T("Work.NoWritableDisk"));
    }

    public string NewSessionDirectory(string prefix)
    {
        if (!IsReady)
        {
            throw new IOException(Localization.T("Work.NotReady"));
        }

        string directory = Path.Combine(RootPath, "sessions", prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        IsLocked = true;
        return directory;
    }

    public void RequireInstallSpace(long additionalBytes)
    {
        if (!IsReady || !Directory.Exists(RootPath))
        {
            throw new IOException(Localization.T("Work.NotReady"));
        }

        AvailableFreeBytes = FreeBytesAtDeepestExistingAncestor(RootPath);
        long required = checked(additionalBytes + MinimumWorkingReserveBytes);
        if (AvailableFreeBytes < required)
        {
            const double gib = 1024.0 * 1024 * 1024;
            throw new IOException(Localization.T(
                "Install.InsufficientWorkSpace", AvailableFreeBytes / gib, required / gib));
        }
    }

    private static long FreeBytesAtDeepestExistingAncestor(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        if (current is null)
        {
            return 0;
        }

        var drive = new DriveInfo(Path.GetPathRoot(current)!);
        return drive.IsReady ? drive.AvailableFreeSpace : 0;
    }

    private static async Task<long> PrepareAndProbeAsync(string root)
    {
        Directory.CreateDirectory(root);
        string probe = Path.Combine(root, ".armada-work-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(probe, new byte[4096]);
        }
        finally
        {
            try
            {
                File.Delete(probe);
            }
            catch (IOException)
            {
                // A leftover probe is harmless; the next sweep removes it.
            }
        }

        long free = FreeBytesAtDeepestExistingAncestor(root);
        if (free < MinimumWorkingReserveBytes)
        {
            throw new IOException(Localization.T("Work.InsufficientSpace", free / 1024 / 1024));
        }

        return free;
    }
}
