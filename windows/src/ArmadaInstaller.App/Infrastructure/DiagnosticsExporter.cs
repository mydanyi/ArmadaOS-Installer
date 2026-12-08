using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// Writes a diagnostics zip (version, environment summary, profile status, work root, toolchain
/// presence and the session log). No device serials or personal data are added beyond what the
/// log already contains.
/// </summary>
public static class DiagnosticsExporter
{
    public static void Export(
        string zipPath,
        string environmentText,
        string profileText,
        string workText,
        string toolchainText,
        string logText)
    {
        string? parent = Path.GetDirectoryName(Path.GetFullPath(zipPath));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        using var archive = new ZipArchive(File.Create(zipPath), ZipArchiveMode.Create);
        AddEntry(archive, "version.txt",
            $"ArmadaInstaller {Assembly.GetExecutingAssembly().GetName().Version}\n" +
            $"runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n" +
            $"os={System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n" +
            $"exported={DateTime.UtcNow:O}\n");
        AddEntry(archive, "environment.txt", environmentText);
        AddEntry(archive, "profiles.txt", profileText);
        AddEntry(archive, "work.txt", workText);
        AddEntry(archive, "toolchain.txt", toolchainText);
        AddEntry(archive, "log.txt", logText);
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
