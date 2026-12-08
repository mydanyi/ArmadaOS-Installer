using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace ArmadaInstaller.App;

/// <summary>
/// Stable UI language contract. The numeric values intentionally match OpenABL's language field:
/// English = 0 and Simplified Chinese = 1.
/// </summary>
public enum InstallerLanguage
{
    English = 0,
    ChineseSimplified = 1,
}

/// <summary>A localizable message key plus an immutable snapshot of its formatting arguments.</summary>
public sealed record UiMessage(string Key, params object?[] Arguments);

/// <summary>
/// Application-wide Simplified Chinese / English catalogs. Runtime messages retain their keys so
/// visible App-owned text can be rendered again when the language changes without restarting.
/// </summary>
public static class Localization
{
    public const string ChineseLanguage = "zh-CN";
    public const string EnglishLanguage = "en";
    public const string DefaultLanguage = ChineseLanguage;

    private const string ResourcePrefix = "ArmadaInstaller.App.Resources.Strings.";
    private const int MaxFormatDepth = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = false,
    };

    private static readonly Dictionary<string, string> ChineseStrings = LoadCatalog(ChineseLanguage);
    private static readonly Dictionary<string, string> EnglishStrings = LoadCatalog(EnglishLanguage);

    /// <summary>The currently selected language; startup always falls back to Simplified Chinese.</summary>
    public static InstallerLanguage CurrentLanguage { get; private set; } = InstallerLanguage.ChineseSimplified;

    public static bool IsChinese => CurrentLanguage == InstallerLanguage.ChineseSimplified;

    public static bool IsEnglish => CurrentLanguage == InstallerLanguage.English;

    /// <summary>Stable value for the subsequent OpenABL integration: English 0, Chinese 1.</summary>
    public static int OpenAblLanguageId => (int)CurrentLanguage;

    /// <summary>The persisted culture tag, either zh-CN or en.</summary>
    public static string Language => IsChinese ? ChineseLanguage : EnglishLanguage;

    public static string NormalizeLanguage(string? language)
    {
        string value = (language ?? string.Empty).Trim();
        return value.Equals(EnglishLanguage, StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith(EnglishLanguage + "-", StringComparison.OrdinalIgnoreCase) ||
               value.Equals(nameof(InstallerLanguage.English), StringComparison.OrdinalIgnoreCase) ||
               value == "0"
            ? EnglishLanguage
            : DefaultLanguage;
    }

    public static void Initialize(string? language) => SetLanguage(NormalizeLanguage(language));

    public static void SetLanguage(string? language) => SetLanguage(
        NormalizeLanguage(language) == EnglishLanguage
            ? InstallerLanguage.English
            : InstallerLanguage.ChineseSimplified);

    public static void SetLanguage(InstallerLanguage language) =>
        CurrentLanguage = language == InstallerLanguage.English
            ? InstallerLanguage.English
            : InstallerLanguage.ChineseSimplified;

    public static UiMessage M(string key, params object?[] args) =>
        new(key, args ?? Array.Empty<object?>());

    public static string T(string key, params object?[] args) => Format(M(key, args));

    public static string Format(UiMessage message) =>
        message is null ? string.Empty : FormatKey(message.Key, message.Arguments, 0);

    /// <summary>
    /// Replaces the string resources in the supplied dictionary. XAML uses DynamicResource, so this
    /// updates static pages, buttons, illustrations, about text and dialog titles immediately.
    /// </summary>
    public static void ApplyResources(ResourceDictionary resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        foreach (string key in AllKeys())
        {
            resources[key] = ResolveFormat(key);
        }

        string version = typeof(Localization).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        resources["Shell.TitleWithVersion"] = T("Shell.TitleWithVersion", version);
    }

    private static string FormatKey(string key, object?[]? args, int depth)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        string format = ResolveFormat(key);
        if (args is null || args.Length == 0)
        {
            return format;
        }

        var resolved = new object?[args.Length];
        for (int index = 0; index < args.Length; index++)
        {
            object? argument = args[index];
            if (argument is UiMessage nested)
            {
                argument = depth < MaxFormatDepth
                    ? FormatKey(nested.Key, nested.Arguments, depth + 1)
                    : nested.Key;
            }
            else if (argument is Exception exception)
            {
                argument = exception.Message;
            }

            resolved[index] = argument;
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, format, resolved);
        }
        catch (FormatException)
        {
            // A malformed catalog placeholder must not prevent the UI from starting or switching.
            return format;
        }
    }

    private static string ResolveFormat(string key)
    {
        Dictionary<string, string> active = IsChinese ? ChineseStrings : EnglishStrings;
        if (active.TryGetValue(key, out string? value))
        {
            return value;
        }

        return ChineseStrings.TryGetValue(key, out value) ? value : key;
    }

    private static IEnumerable<string> AllKeys()
    {
        var keys = new SortedSet<string>(ChineseStrings.Keys, StringComparer.Ordinal);
        keys.UnionWith(EnglishStrings.Keys);
        return keys;
    }

    private static Dictionary<string, string> LoadCatalog(string language)
    {
        try
        {
            Assembly assembly = typeof(Localization).Assembly;
            string resourceName = ResourcePrefix + language + ".json";
            using Stream stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException("Missing embedded UI catalog: " + resourceName);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream, JsonOptions)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or NotSupportedException
            or InvalidDataException)
        {
            // A damaged resource falls back to the other catalog/key rather than blocking startup.
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }
}
