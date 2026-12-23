using System.Text.RegularExpressions;
using ArmadaInstaller.Core;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class CoreLocalizationTests
{
    private static readonly Regex Han = new("[\\u3400-\\u4dbf\\u4e00-\\u9fff\\uf900-\\ufaff]", RegexOptions.Compiled);
    private static readonly Regex Placeholder = new("\\{(\\d+)(?::[^}]*)?\\}", RegexOptions.Compiled);
    private static readonly Regex MessageKey = new(
        "\\\"((?:Process|Fat16|Backup|Restore|OpenAbl|Install|Execute|RecoveryProfile|Edl)\\.[A-Za-z0-9]+)\\\"", RegexOptions.Compiled);

    private static readonly string[] ConvertedFiles =
    {
        "Edl/ProcessTransport.cs",
        "Edl/RecoveryProfileFactory.cs",
        "Install/InstallPlanner.cs",
        "OpenAbl/OpenAblInstallPreparation.cs",
        "OpenAbl/UefiVarStore.cs",
        "OpenAbl/UefiVarStoreFormat.cs",
        "Execution/InstallExecutor.cs",
        "Images/Fat16Format.cs",
        "Images/Fat16Volume.cs",
        "Recovery/BackupCapturer.cs",
        "Recovery/BackupManifest.cs",
        "Recovery/BackupPackage.cs",
        "Recovery/RestoreFlow.cs",
    };

    [Fact]
    public void Chinese_is_the_default_and_formats_process_parameters()
    {
        try
        {
            CoreLocalization.SetLanguage(null);

            Assert.Equal(CoreLocalization.ChineseLanguage, CoreLocalization.Current);
            Assert.Equal(CoreLocalization.DefaultLanguage, CoreLocalization.Current);
            Assert.True(CoreLocalization.IsChinese);
            Assert.False(CoreLocalization.IsEnglish);
            Assert.Equal(
                "命令 edl.exe 在 1.25 秒内没有结束，已终止本次启动的进程。",
                CoreLocalization.T("Process.TimedOut", "edl.exe", 1.25));
        }
        finally
        {
            CoreLocalization.SetLanguage(null);
        }
    }

    [Fact]
    public void English_formats_process_parameters_with_invariant_culture()
    {
        try
        {
            CoreLocalization.SetLanguage("en-US");

            Assert.Equal(CoreLocalization.EnglishLanguage, CoreLocalization.Current);
            Assert.False(CoreLocalization.IsChinese);
            Assert.True(CoreLocalization.IsEnglish);
            Assert.Equal(
                "Command edl.exe did not finish within 1.25 seconds; the process started for this run has been terminated.",
                CoreLocalization.T("Process.TimedOut", "edl.exe", 1.25));
        }
        finally
        {
            CoreLocalization.SetLanguage(null);
        }
    }

    [Fact]
    public void Restore_confirmation_summary_switches_language_and_keeps_every_value()
    {
        const string directory = @"C:\backup";
        try
        {
            CoreLocalization.SetLanguage(null);
            string chineseImpact = CoreLocalization.T("Restore.AndroidInitWipeData");
            Assert.Equal(
                $"备份 {directory}\n" +
                "机型 handheld（Armada），绑定序列 AB12。\n" +
                $"恢复 3 个分区与 6 个 LUN 的原厂 GPT。\n{chineseImpact}",
                CoreLocalization.T(
                    "Restore.ConfirmationSummary", directory, "handheld", "Armada", "AB12", 3, 6, chineseImpact));

            CoreLocalization.SetLanguage("en");
            string englishImpact = CoreLocalization.T("Restore.AndroidInitWipeData");
            Assert.Equal(
                $"Backup: {directory}\n" +
                "Model: handheld (Armada), bound serial: AB12.\n" +
                $"Restore 3 partitions and the factory GPT for 6 LUNs.\n{englishImpact}",
                CoreLocalization.T(
                    "Restore.ConfirmationSummary", directory, "handheld", "Armada", "AB12", 3, 6, englishImpact));
        }
        finally
        {
            CoreLocalization.SetLanguage(null);
        }
    }

    [Fact]
    public void Unknown_languages_keys_and_malformed_formats_fall_back_safely()
    {
        try
        {
            CoreLocalization.SetLanguage("fr-FR");
            Assert.Equal(CoreLocalization.DefaultLanguage, CoreLocalization.Current);
            Assert.Equal("Missing.Core.Key", CoreLocalization.T("Missing.Core.Key", "ignored"));

            CoreLocalization.SetLanguage("en");
            Assert.Equal("Missing.Core.Key", CoreLocalization.T("Missing.Core.Key", "ignored"));
            Assert.Equal(string.Empty, CoreLocalization.T(string.Empty));

            CoreLocalization.SetLanguage(null);
            Assert.Equal(
                CoreLocalizationCatalog.Chinese["Process.TimedOut"],
                CoreLocalization.T("Process.TimedOut", "edl.exe"));
        }
        finally
        {
            CoreLocalization.SetLanguage(null);
        }
    }

    [Fact]
    public void Catalogs_have_identical_keys_and_format_placeholders()
    {
        IReadOnlyDictionary<string, string> chinese = CoreLocalizationCatalog.Chinese;
        IReadOnlyDictionary<string, string> english = CoreLocalizationCatalog.English;

        Assert.NotEmpty(chinese);
        Assert.Equal(
            chinese.Keys.OrderBy(key => key, StringComparer.Ordinal),
            english.Keys.OrderBy(key => key, StringComparer.Ordinal));

        foreach (string key in chinese.Keys)
        {
            Assert.Equal(SortedPlaceholders(chinese[key]), SortedPlaceholders(english[key]));
            Assert.False(Han.IsMatch(english[key]), $"English catalog entry {key} still contains Han text.");
        }
    }

    [Fact]
    public void Every_converted_key_exists_and_every_catalog_entry_is_used()
    {
        string coreRoot = FindCoreRoot();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(coreRoot, "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                                    !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                                    !path.EndsWith("CoreLocalizationCatalog.cs", StringComparison.Ordinal)))
        {
            string text = File.ReadAllText(path);
            foreach (Match match in MessageKey.Matches(text))
            {
                used.Add(match.Groups[1].Value);
            }
        }

        string[] missing = used.Except(CoreLocalizationCatalog.Chinese.Keys, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
        string[] unused = CoreLocalizationCatalog.Chinese.Keys.Except(used, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "Missing Core catalog keys: " + string.Join(", ", missing));
        Assert.True(unused.Length == 0, "Unused Core catalog keys: " + string.Join(", ", unused));
    }

    [Fact]
    public void Converted_sources_have_no_hardcoded_Han_runtime_text()
    {
        string coreRoot = FindCoreRoot();
        foreach (string relative in ConvertedFiles)
        {
            string[] lines = File.ReadAllLines(CorePath(coreRoot, relative));
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                int comment = line.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0)
                {
                    line = line[..comment];
                }

                if (relative.EndsWith("RestoreFlow.cs", StringComparison.Ordinal))
                {
                    // These two values are persisted journal labels, not UI text; keep them stable.
                    line = line.Replace("\"备份表\"", string.Empty, StringComparison.Ordinal)
                        .Replace("\"主表\"", string.Empty, StringComparison.Ordinal);
                }

                Assert.False(
                    Han.IsMatch(line),
                    $"Hard-coded Han runtime text in {relative}:{index + 1}: {lines[index].Trim()}");
            }
        }
    }

    private static string[] SortedPlaceholders(string format) =>
        Placeholder.Matches(format).Select(match => match.Groups[1].Value)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();

    private static string CorePath(string coreRoot, string relative) =>
        Path.Combine(coreRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string FindCoreRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }.Distinct())
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                string candidate = Path.Combine(directory.FullName, "src", "ArmadaInstaller.Core");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate src/ArmadaInstaller.Core from the test working directories.");
    }
}
