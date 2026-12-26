using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace AetherFlow.Core.Localization;

public sealed record LocalizationBundle(
    string Lang,
    string ResolvedLang,
    IReadOnlyDictionary<string, string> Strings);

/// <summary>
/// Pure zero-CDN localization catalog shared by both ImGui and the Web Studio.
/// Loads embedded flat JSON dictionaries once and enforces strict fallback to English
/// (never mixing Simplified and Traditional Chinese) and finally to the key itself.
/// </summary>
public sealed class LocalizationCatalog
{
    public const string AutoLanguage = "auto";
    public const string DefaultLanguage = "en";

    public static readonly IReadOnlyList<string> SupportedLanguages = ["en", "zh-TW", "zh-CN", "ja"];
    public static readonly IReadOnlyList<string> ValidLanguageSettings = ["auto", "en", "zh-TW", "zh-CN", "ja"];

    private static readonly Lazy<LocalizationCatalog> LazyDefault = new(LoadEmbedded, LazyThreadSafetyMode.ExecutionAndPublication);

    public static LocalizationCatalog Default => LazyDefault.Value;

    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _dictionaries;

    public LocalizationCatalog(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> dictionaries)
    {
        ArgumentNullException.ThrowIfNull(dictionaries);
        _dictionaries = dictionaries;
    }

    public IReadOnlyDictionary<string, string> GetRawDictionary(string lang)
    {
        var normalized = NormalizeResolvedLanguage(lang);
        return _dictionaries.TryGetValue(normalized, out var dict) ? dict : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Normalizes a user language setting into one of: "auto", "en", "zh-TW", "zh-CN", "ja".
    /// </summary>
    public static string NormalizeSetting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return AutoLanguage;

        var trimmed = raw.Trim().Replace('_', '-');
        return trimmed.ToLowerInvariant() switch
        {
            "auto" => AutoLanguage,
            "en" or "en-us" or "en-gb" => "en",
            "zh-tw" or "zh-hant" or "zh-hk" or "zh-mo" => "zh-TW",
            "zh-cn" or "zh-hans" or "zh-sg" => "zh-CN",
            "ja" or "ja-jp" or "japanese" => "ja",
            _ => AutoLanguage
        };
    }

    /// <summary>
    /// Normalizes a concrete locale identifier into one of the 4 supported locales, defaulting to "en".
    /// </summary>
    public static string NormalizeResolvedLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultLanguage;

        var trimmed = raw.Trim().Replace('_', '-').ToLowerInvariant();
        if (trimmed is "zh-tw" or "zh-hant" or "chinesetraditional" ||
            trimmed.StartsWith("zh-hant-", StringComparison.Ordinal) ||
            trimmed.StartsWith("zh-tw-", StringComparison.Ordinal) ||
            trimmed.StartsWith("zh-hk", StringComparison.Ordinal) ||
            trimmed.StartsWith("zh-mo", StringComparison.Ordinal))
        {
            return "zh-TW";
        }

        if (trimmed is "zh-cn" or "zh-hans" or "chinesesimplified" ||
            trimmed.StartsWith("zh-hans-", StringComparison.Ordinal) ||
            trimmed.StartsWith("zh-cn-", StringComparison.Ordinal) ||
            trimmed.StartsWith("zh-sg", StringComparison.Ordinal))
        {
            return "zh-CN";
        }

        if (trimmed is "ja" or "japanese" || trimmed.StartsWith("ja-", StringComparison.Ordinal))
            return "ja";

        return DefaultLanguage;
    }

    /// <summary>
    /// Resolves a language setting ("auto" or explicit locale) using the FFXIV client language first
    /// and OS UI culture second, defaulting to English.
    /// </summary>
    public static string ResolveLanguage(string? setting, string? clientLanguage = null, string? uiCultureName = null)
    {
        var normSetting = NormalizeSetting(setting);
        if (!string.Equals(normSetting, AutoLanguage, StringComparison.Ordinal))
            return normSetting;

        if (!string.IsNullOrWhiteSpace(clientLanguage))
        {
            var fromClient = TryResolveLocaleHint(clientLanguage);
            if (fromClient is not null)
                return fromClient;
        }

        var cultureHint = !string.IsNullOrWhiteSpace(uiCultureName)
            ? uiCultureName
            : CultureInfo.CurrentUICulture.Name;
        var fromOs = TryResolveLocaleHint(cultureHint);
        return fromOs ?? DefaultLanguage;
    }

    public static bool IsCjk(string? resolvedLang) =>
        resolvedLang is "zh-TW" or "zh-CN" or "ja";

    /// <summary>
    /// Looks up a translation key with strict fallback: resolved locale -> en -> key itself.
    /// Never falls back across zh-TW and zh-CN.
    /// </summary>
    public string T(string? lang, string key, params object?[] args)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var resolved = NormalizeResolvedLanguage(lang);
        string? template = null;

        if (_dictionaries.TryGetValue(resolved, out var localeDict) &&
            localeDict.TryGetValue(key, out var localized) &&
            !string.IsNullOrEmpty(localized))
        {
            template = localized;
        }
        else if (!string.Equals(resolved, DefaultLanguage, StringComparison.Ordinal) &&
                 _dictionaries.TryGetValue(DefaultLanguage, out var enDict) &&
                 enDict.TryGetValue(key, out var fallback) &&
                 !string.IsNullOrEmpty(fallback))
        {
            template = fallback;
        }
        else
        {
            template = key;
        }

        if (args is null || args.Length == 0)
            return template;

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// Resolves a localized display label for a node type (<c>node.&lt;typeId&gt;.name</c>),
    /// falling back cleanly to the node schema's own English <paramref name="fallbackDisplayName"/>
    /// when untranslated (for example third-party Tier 1 <c>pack.*</c> or Tier 3 <c>ext.*</c> nodes).
    /// </summary>
    public string TranslateNodeLabel(string? lang, string? typeId, string? fallbackDisplayName)
    {
        var fallback = !string.IsNullOrWhiteSpace(fallbackDisplayName)
            ? fallbackDisplayName
            : (typeId ?? string.Empty);

        if (string.IsNullOrWhiteSpace(typeId))
            return fallback;

        var key = $"node.{typeId}.name";
        var resolved = NormalizeResolvedLanguage(lang);

        if (_dictionaries.TryGetValue(resolved, out var localeDict) &&
            localeDict.TryGetValue(key, out var localized) &&
            !string.IsNullOrEmpty(localized))
        {
            return localized;
        }

        if (!string.Equals(resolved, DefaultLanguage, StringComparison.Ordinal) &&
            _dictionaries.TryGetValue(DefaultLanguage, out var enDict) &&
            enDict.TryGetValue(key, out var enLabel) &&
            !string.IsNullOrEmpty(enLabel))
        {
            return enLabel;
        }

        return fallback;
    }

    /// <summary>
    /// Builds a complete dictionary bundle for Web Studio RPC (`i18n.getBundle`),
    /// overlaying the resolved locale onto the English base dictionary.
    /// </summary>
    public LocalizationBundle GetBundle(string? requestedLang, string? clientLanguage = null, string? uiCultureName = null)
    {
        var setting = NormalizeSetting(requestedLang);
        var resolved = ResolveLanguage(setting, clientLanguage, uiCultureName);

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_dictionaries.TryGetValue(DefaultLanguage, out var enDict))
        {
            foreach (var kv in enDict)
                merged[kv.Key] = kv.Value;
        }

        if (!string.Equals(resolved, DefaultLanguage, StringComparison.Ordinal) &&
            _dictionaries.TryGetValue(resolved, out var targetDict))
        {
            foreach (var kv in targetDict)
            {
                if (!string.IsNullOrEmpty(kv.Value))
                    merged[kv.Key] = kv.Value;
            }
        }

        return new LocalizationBundle(setting, resolved, merged);
    }

    private static string? TryResolveLocaleHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
            return null;

        var lower = hint.Trim().Replace('_', '-').ToLowerInvariant();
        if (lower is "ja" or "japanese" || lower.StartsWith("ja-", StringComparison.Ordinal))
            return "ja";

        if (lower is "zh-tw" or "zh-hant" or "zh-hk" or "zh-mo" or "chinesetraditional" ||
            lower.StartsWith("zh-hant-", StringComparison.Ordinal) ||
            lower.StartsWith("zh-tw-", StringComparison.Ordinal) ||
            lower.StartsWith("zh-hk-", StringComparison.Ordinal) ||
            lower.StartsWith("zh-mo-", StringComparison.Ordinal))
        {
            return "zh-TW";
        }

        if (lower is "zh-cn" or "zh-hans" or "zh-sg" or "chinesesimplified" ||
            lower.StartsWith("zh-hans-", StringComparison.Ordinal) ||
            lower.StartsWith("zh-cn-", StringComparison.Ordinal) ||
            lower.StartsWith("zh-sg-", StringComparison.Ordinal))
        {
            return "zh-CN";
        }

        if (lower is "en" or "english" || lower.StartsWith("en-", StringComparison.Ordinal))
            return "en";

        return null;
    }

    private static LocalizationCatalog LoadEmbedded()
    {
        var asm = typeof(LocalizationCatalog).Assembly;
        var map = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);

        foreach (var lang in SupportedLanguages)
        {
            var resourceName = $"AetherFlow.Core.Localization.{lang}.json";
            using var stream = asm.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing embedded localization resource '{resourceName}'.");
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            map[lang] = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
        }

        return new LocalizationCatalog(map);
    }
}
