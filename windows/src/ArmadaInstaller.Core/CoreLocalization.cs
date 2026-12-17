using System.Globalization;

namespace ArmadaInstaller.Core;

/// <summary>
/// Process-wide Simplified Chinese / English runtime text for Core-owned exceptions, progress and summaries.
/// The App selects the language with <see cref="SetLanguage"/>; startup and unrecognised values use Chinese.
/// </summary>
public static class CoreLocalization
{
    public const string ChineseLanguage = "zh-CN";
    public const string EnglishLanguage = "en";
    public const string DefaultLanguage = ChineseLanguage;

    private static string _current = DefaultLanguage;

    /// <summary>The active culture tag: either <c>zh-CN</c> or <c>en</c>.</summary>
    public static string Current => Volatile.Read(ref _current);

    public static bool IsChinese => Current == ChineseLanguage;

    public static bool IsEnglish => Current == EnglishLanguage;

    /// <summary>Maps English culture tags and names to English; every other value falls back to Chinese.</summary>
    public static string NormalizeLanguage(string? language)
    {
        string value = (language ?? string.Empty).Trim();
        return value.Equals(EnglishLanguage, StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith(EnglishLanguage + "-", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("English", StringComparison.OrdinalIgnoreCase) ||
               value == "0"
            ? EnglishLanguage
            : DefaultLanguage;
    }

    /// <summary>Selects the language used by subsequently generated Core runtime text.</summary>
    public static void SetLanguage(string? language) =>
        Volatile.Write(ref _current, NormalizeLanguage(language));

    /// <summary>
    /// Resolves a stable message key and formats its arguments with invariant culture. An unknown key is
    /// returned unchanged; a missing active-language entry falls back to Chinese. A malformed format is
    /// returned verbatim rather than hiding the underlying operation's result.
    /// </summary>
    public static string T(string key, params object?[] args)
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

        try
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    /// <summary>Use the same binary units in both languages without truncating small writes to zero.</summary>
    public static string FormatByteCount(long bytes) => bytes switch
    {
        < 1024 => FormattableString.Invariant($"{bytes} B"),
        < 1024 * 1024 => FormattableString.Invariant($"{bytes / 1024m:0.##} KiB"),
        _ => FormattableString.Invariant($"{bytes / (1024m * 1024):0.##} MiB"),
    };

    private static string ResolveFormat(string key)
    {
        IReadOnlyDictionary<string, string> active = IsEnglish
            ? CoreLocalizationCatalog.English
            : CoreLocalizationCatalog.Chinese;
        if (active.TryGetValue(key, out string? value))
        {
            return value;
        }

        return CoreLocalizationCatalog.Chinese.TryGetValue(key, out value) ? value : key;
    }
}
