using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

/// <summary>
/// Source-only App localization audits. These tests deliberately do not reference the WPF App
/// project, so the cross-platform Core test project keeps its existing dependency surface.
/// </summary>
public sealed class AppLocalizationSourceTests
{
    private static readonly string AppRoot = FindAppRoot();
    private static readonly Regex Han = new("[\\u3400-\\u4dbf\\u4e00-\\u9fff\\uf900-\\ufaff]", RegexOptions.Compiled);
    private static readonly Regex Placeholder = new("\\{(\\d+)(?::[^}]*)?\\}", RegexOptions.Compiled);
    private static readonly Regex ResourceKey = new("\\{DynamicResource\\s+([^},]+)\\}", RegexOptions.Compiled);
    private static readonly Regex StringLiteral = new("\\\"([A-Za-z][A-Za-z0-9]*(?:\\.[A-Za-z0-9]+)+)\\\"", RegexOptions.Compiled);

    private static readonly string[] LocalizedPrefixes =
    {
        "Shell.", "Footer.", "Common.", "Environment.", "Home.", "Function.", "Wizard.",
        "Guide.", "Flow.", "Install.", "Backup.", "Restore.", "Logs.", "About.", "Steps.",
        "Navigation.", "Log.", "Links.", "Diagnostics.", "Operations.", "StepRefusal.",
        "Profiles.", "ProfileImport.", "SingleInstance.", "Device.", "Assets.", "Work.", "Drivers.", "Dynamic.",
    };

    [Fact]
    public void Catalogs_have_identical_keys_and_format_placeholders()
    {
        Dictionary<string, string> chinese = ReadCatalog("zh-CN");
        Dictionary<string, string> english = ReadCatalog("en");

        Assert.NotEmpty(chinese);
        Assert.Equal(chinese.Keys.OrderBy(key => key, StringComparer.Ordinal),
            english.Keys.OrderBy(key => key, StringComparer.Ordinal));

        foreach (string key in chinese.Keys)
        {
            Assert.Equal(
                Placeholder.Matches(chinese[key]).Select(match => match.Groups[1].Value).ToArray(),
                Placeholder.Matches(english[key]).Select(match => match.Groups[1].Value).ToArray());
            if (key != "Shell.LanguageToggle")
            {
                Assert.False(Han.IsMatch(english[key]), $"English catalog entry {key} still contains Han text.");
            }
        }
    }

    [Fact]
    public void Every_referenced_localization_key_exists_without_unused_entries()
    {
        Dictionary<string, string> chinese = ReadCatalog("zh-CN");
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (string path in SourceFiles())
        {
            string text = File.ReadAllText(path);
            MatchCollection matches = Path.GetExtension(path).Equals(".xaml", StringComparison.OrdinalIgnoreCase)
                ? ResourceKey.Matches(text)
                : StringLiteral.Matches(text);
            foreach (Match match in matches)
            {
                string key = match.Groups[1].Value;
                if (LocalizedPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    used.Add(key);
                }
            }
        }

        string[] missing = used.Except(chinese.Keys, StringComparer.Ordinal).OrderBy(key => key).ToArray();
        string[] unused = chinese.Keys.Except(used, StringComparer.Ordinal).OrderBy(key => key).ToArray();
        Assert.True(missing.Length == 0, "Missing catalog keys: " + string.Join(", ", missing));
        Assert.True(unused.Length == 0, "Unused catalog keys: " + string.Join(", ", unused));
    }

    [Fact]
    public void App_xaml_is_well_formed_and_ui_sources_have_no_hardcoded_han_text()
    {
        foreach (string path in SourceFiles())
        {
            string text = File.ReadAllText(path);
            bool xaml = Path.GetExtension(path).Equals(".xaml", StringComparison.OrdinalIgnoreCase);
            if (xaml)
            {
                XDocument.Parse(text);
                text = Regex.Replace(text, "<!--.*?-->", string.Empty, RegexOptions.Singleline);
            }

            string[] lines = text.Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                if (!xaml)
                {
                    int comment = line.IndexOf("//", StringComparison.Ordinal);
                    if (comment >= 0)
                    {
                        line = line.Substring(0, comment);
                    }
                }

                Assert.False(
                    Han.IsMatch(line),
                    $"Hard-coded Han UI text in {Path.GetFileName(path)}:{index + 1}: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void Language_contract_switch_persistence_and_embedding_are_present()
    {
        string localization = ReadAppFile("Localization.cs");
        Assert.Contains("English = 0", localization, StringComparison.Ordinal);
        Assert.Contains("ChineseSimplified = 1", localization, StringComparison.Ordinal);
        Assert.Contains("DefaultLanguage = ChineseLanguage", localization, StringComparison.Ordinal);
        Assert.Contains("public static bool IsChinese", localization, StringComparison.Ordinal);
        Assert.Contains("public static int OpenAblLanguageId", localization, StringComparison.Ordinal);

        string mainWindow = ReadAppFile("MainWindow.xaml");
        Assert.Contains("x:Name=\"LanguageToggle\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnToggleLanguage\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("DynamicResource Shell.LanguageToggle", mainWindow, StringComparison.Ordinal);

        string preferences = ReadAppFile("Infrastructure/UserPreferences.cs");
        Assert.Contains("public string Language { get; set; }", preferences, StringComparison.Ordinal);
        Assert.Contains("Localization.NormalizeLanguage", preferences, StringComparison.Ordinal);

        string project = ReadAppFile("ArmadaInstaller.App.csproj");
        Assert.Contains("ArmadaInstaller.App.Resources.Strings.zh-CN.json", project, StringComparison.Ordinal);
        Assert.Contains("ArmadaInstaller.App.Resources.Strings.en.json", project, StringComparison.Ordinal);

        string flows = ReadAppFile("MainWindow.Flows.cs");
        Assert.DoesNotContain("new Progress<string>(message => Log(message))", flows, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KiB")]
    [InlineData(4096, "4 KiB")]
    [InlineData(12288, "12 KiB")]
    [InlineData(532480, "520 KiB")]
    [InlineData(1048576, "1 MiB")]
    [InlineData(1572864, "1.5 MiB")]
    [InlineData(28841066496L, "27504.98 MiB")]
    public void Install_writes_and_backup_chunks_show_one_size_with_units_in_both_languages(long bytes, string expected)
    {
        string size = CoreLocalization.FormatByteCount(bytes);
        Assert.Equal(expected, size);
        foreach (string language in new[] { "zh-CN", "en" })
        {
            var catalog = ReadCatalog(language);
            string write = string.Format(catalog["Install.WriteEntry"], "settings", 0, 123, size);
            string backup = string.Format(catalog["Backup.ChunkCapturedLog"], "settings", 0, size);
            Assert.Contains(language == "en" ? $"({expected})" : $"（{expected}）", write);
            Assert.Contains(language == "en" ? $"({expected};" : $"（{expected}，", backup);
        }
    }

    [Fact]
    public void About_and_restore_copy_match_the_license_and_actual_data_behavior()
    {
        Dictionary<string, string> chinese = ReadCatalog("zh-CN");
        Dictionary<string, string> english = ReadCatalog("en");

        Assert.Contains("GPL-3.0-or-later", chinese["About.LicenseBody"], StringComparison.Ordinal);
        Assert.Contains("GPL-3.0-or-later", english["About.LicenseBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("GPL-3.0-only", chinese["About.LicenseBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("GPL-3.0-only", english["About.LicenseBody"], StringComparison.Ordinal);

        Assert.Contains("清除 Android 用户数据", chinese["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.Contains("erases Android user data", english["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("不修改 Android 槽位内容", chinese["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("does not modify Android slot contents", english["About.DescriptionBody"], StringComparison.Ordinal);

        Assert.Contains("是否初始化 Android", chinese["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.Contains("whether Android is initialized", english["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("以一次 wipe-data 收尾", chinese["About.DescriptionBody"], StringComparison.Ordinal);
        Assert.DoesNotContain("finishes with one wipe-data operation", english["About.DescriptionBody"], StringComparison.Ordinal);

        Assert.Contains("只有机型档案要求时", chinese["Restore.ConfirmLead"], StringComparison.Ordinal);
        Assert.Contains("only when required by the device profile", english["Restore.ConfirmLead"], StringComparison.Ordinal);
    }

    private static Dictionary<string, string> ReadCatalog(string language) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(
            ReadAppFile("Resources/Strings." + language + ".json"))
        ?? throw new InvalidDataException("Empty localization catalog: " + language);

    private static string ReadAppFile(string relative) =>
        File.ReadAllText(Path.Combine(AppRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(AppRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                           !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static string FindAppRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }.Distinct())
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                string candidate = Path.Combine(directory.FullName, "src", "ArmadaInstaller.App");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate src/ArmadaInstaller.App from the test working directories.");
    }
}
