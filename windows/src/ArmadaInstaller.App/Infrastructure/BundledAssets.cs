using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace ArmadaInstaller.App.Infrastructure;

/// <summary>
/// The reviewed connection toolchain shipped inside the executable: edl-ng client (MIT, built from
/// ArmadaOS-Freedom's vendored tools/edl-ng), libusb-1.0.dll (LGPL, pinned nupkg extract), Android
/// platform-tools 37.0.1 (pinned Google zip), the Qualcomm/Android WinUSB driver packages and the
/// per-model loader payloads (pins restated from Freedom's reviewed registry). Everything is an
/// embedded resource; extraction mirrors Freedom's InitializeBundledTools discipline: unpack only,
/// never execute device commands here.
/// </summary>
public sealed class BundledAssets
{
    private const string AssetPrefix = "assets/";
    private const string ProfilePrefix = "profiles/";

    public string Root { get; private set; } = string.Empty;
    public bool IsReady { get; private set; }

    public string ToolsDir => Path.Combine(Root, "tools");
    public string DriversDir => Path.Combine(Root, "drivers");
    public string LoadersDir => Path.Combine(Root, "loaders");

    public string ClientPath => Path.Combine(ToolsDir, "edl-ng.exe");
    public string UsbLibraryPath => Path.Combine(ToolsDir, "libusb-1.0.dll");

    /// <summary>Unpacks every embedded asset under <c>&lt;workRoot&gt;\bundled</c>.</summary>
    public async Task ExtractAsync(string workRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workRoot);
        string root = Path.Combine(workRoot, "bundled");
        Assembly assembly = Assembly.GetExecutingAssembly();

        foreach (string name in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(AssetPrefix, StringComparison.Ordinal))
                     .OrderBy(name => name, StringComparer.Ordinal))
        {
            string relative = name.Substring(AssetPrefix.Length).Replace('/', Path.DirectorySeparatorChar);
            string destination = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            await using Stream source = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException(Localization.T("Assets.EmbeddedAssetMissing", name));
            byte[] sourceBytes = await ReadAllAsync(source);
            string sourceSha = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));

            // An existing file is reused only when BOTH length and SHA-256 match the embedded
            // bytes; a stale, truncated or tampered extraction is repaired automatically.
            if (File.Exists(destination) &&
                new FileInfo(destination).Length == sourceBytes.LongLength &&
                await FileHashEqualsAsync(destination, sourceSha))
            {
                continue;
            }

            await File.WriteAllBytesAsync(destination, sourceBytes);
        }

        Root = root;
        IsReady = File.Exists(ClientPath) && File.Exists(UsbLibraryPath) &&
                  File.Exists(Path.Combine(ToolsDir, "adb.exe")) &&
                  Directory.Exists(DriversDir) && Directory.Exists(LoadersDir);
        if (!IsReady)
        {
            throw new InvalidDataException(Localization.T("Assets.ExtractionIncomplete"));
        }
    }

    /// <summary>The reviewed device profiles shipped inside the executable (disk profiles win).</summary>
    public static IReadOnlyList<string> EmbeddedProfileJson()
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        var documents = new List<string>();
        foreach (string name in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(ProfilePrefix, StringComparison.Ordinal))
                     .OrderBy(name => name, StringComparer.Ordinal))
        {
            using Stream stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            documents.Add(reader.ReadToEnd());
        }

        return documents;
    }

    public static (long Bytes, string Sha256) DescribeFile(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return (bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static async Task<byte[]> ReadAllAsync(Stream source)
    {
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static async Task<bool> FileHashEqualsAsync(string path, string expectedSha256)
    {
        try
        {
            byte[] onDisk = await Task.Run(() => File.ReadAllBytes(path));
            return string.Equals(
                Convert.ToHexStringLower(SHA256.HashData(onDisk)),
                expectedSha256,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
