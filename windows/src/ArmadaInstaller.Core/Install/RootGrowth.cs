using System.Text;
using ArmadaInstaller.Core.Images;

namespace ArmadaInstaller.Core.Install;

/// <summary>
/// The GPT already occupies the intended range. bootc-generic-growpart exits on NOCHANGE before
/// growing Btrfs. On Armada, / is composefs and /sysroot is read-only; var.mount is a writable
/// bind mount on the same Btrfs. Request the image's growfs unit independently of growpart.
/// </summary>
internal static class RootGrowth
{
    internal const string Unit = "systemd-growfs@var.service";
    internal const string Option = "systemd.wants=" + Unit;
    private const string Directory = "loader/entries/";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] RebuildEsp(
        Fat16Volume source, string? rootUuidHex, long targetBytes, int sectorSize,
        out IReadOnlyList<string> entryPaths)
    {
        // UUID bytes in the Btrfs superblock are in display order, not Windows GUID byte order.
        if (!Guid.TryParseExact(rootUuidHex, "N", out Guid root) || root == Guid.Empty)
        {
            throw new InvalidDataException(CoreLocalization.T("Install.InvalidRootVolume"));
        }

        static string Name(Fat16Entry entry) => entry.LongName.Length > 0 ? entry.LongName : entry.ShortName;
        static IReadOnlyList<Fat16Entry> Children(IReadOnlyList<Fat16Entry> parent, string name) =>
            parent.SingleOrDefault(e => e.IsDirectory && Name(e).Equals(name, StringComparison.OrdinalIgnoreCase))
                ?.Children ?? Array.Empty<Fat16Entry>();

        var replacements = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (Fat16Entry entry in Children(Children(source.ListRoot(), "loader"), "entries"))
        {
            string name = Name(entry);
            if (entry.IsDirectory || !name.StartsWith("armada-", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string path = Directory + name;
            replacements.Add(path, ConfigureEntry(source.ReadFile(path), root, path));
        }

        if (replacements.Count == 0)
        {
            throw new InvalidDataException(CoreLocalization.T("Install.GrowthEntryMissing"));
        }

        byte[] target = Fat16Volume.CopyPreservingVolumeId(source, targetBytes, sectorSize, replacements);
        Fat16Volume rebuilt = Fat16Volume.Parse(target, enforceEspProfile: false);
        foreach (var (path, expected) in replacements)
        {
            if (!rebuilt.ReadFile(path).AsSpan().SequenceEqual(expected))
            {
                throw new InvalidDataException(CoreLocalization.T("Install.GrowthEntryInvalid", path));
            }
        }

        entryPaths = Array.AsReadOnly(replacements.Keys.ToArray());
        return target;
    }

    internal static byte[] ConfigureEntry(byte[] bytes, Guid root, string path)
    {
        // OpenABL v1.2 joins all Type #1 'options' lines. Preserve the image's command line,
        // including the OSTree deployment, and never append an option past the kernel's '--'.
        string text = Utf8.GetString(bytes);
        string[] lines = text.Split('\n');
        var args = new List<string>();
        bool linux = false;
        bool initrd = false;
        int lastOptions = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string[] fields = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            switch (fields[0])
            {
                case "linux": linux = true; break;
                case "initrd": initrd = true; break;
                case "options":
                    args.AddRange(fields.Skip(1));
                    lastOptions = i;
                    break;
            }
        }

        string[] roots = args.Where(a => a.StartsWith("root=", StringComparison.Ordinal)).ToArray();
        int requests = args.Count(a => a == Option);
        if (!linux || !initrd || lastOptions < 0 || text.Contains('\0') || args.Contains("--") ||
            roots.Length != 1 || !roots[0].Equals($"root=UUID={root:D}", StringComparison.OrdinalIgnoreCase) ||
            !args.Any(a => a.StartsWith("ostree=/ostree/", StringComparison.Ordinal)) ||
            args.Contains("systemd.mask=" + Unit) || requests > 1)
        {
            throw new InvalidDataException(CoreLocalization.T("Install.GrowthEntryInvalid", path));
        }

        if (requests == 1) return bytes;
        string line = lines[lastOptions];
        lines[lastOptions] = line.Insert(line.TrimEnd().Length, " " + Option);
        return Utf8.GetBytes(string.Join('\n', lines));
    }
}
