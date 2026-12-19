using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public static class UiText
{
    private static readonly JsonDocument? Windows = Load("WindowsStrings.json");
    private static readonly JsonDocument? Shared = Load("Shared.xcstrings");
    private static readonly ConcurrentDictionary<(string Language, string Key), string> Cache = new();

    private static JsonDocument? Load(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "resources", name);
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        return JsonDocument.Parse(stream);
    }

    private static string Language => ResolveLanguage(CultureInfo.CurrentUICulture);

    internal static string ResolveLanguage(CultureInfo culture)
    {
        var language = culture.TwoLetterISOLanguageName;
        if (language == "zh")
        {
            var traditional =
                culture.Name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                || culture.Name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase)
                || culture.Name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase)
                || culture.Name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase);
            return traditional ? "zh-Hant" : "zh-Hans";
        }
        return language switch
        {
            "pt" => "pt-BR",
            "ja" or "de" or "es" or "fr" or "ko" or "vi" or "th" or "tr" => language,
            _ => "en",
        };
    }

    public static string Get(string key) => Cache.GetOrAdd((Language, key), static pair => Resolve(pair.Language, pair.Key));

    private static string Resolve(string language, string key)
    {
        if (
            Windows is not null
            && Windows.RootElement.TryGetProperty(language, out var group)
            && group.TryGetProperty(key, out var value)
        )
            return value.GetString() ?? key;
        if (
            Shared is not null
            && Shared.RootElement.GetProperty("strings").TryGetProperty(key, out var item)
            && item.TryGetProperty("localizations", out var localizations)
        )
        {
            if (!localizations.TryGetProperty(language, out var localized))
                localizations.TryGetProperty("en", out localized);
            if (
                localized.ValueKind == JsonValueKind.Object
                && localized.TryGetProperty("stringUnit", out var unit)
                && unit.TryGetProperty("value", out var text)
            )
                return text.GetString() ?? key;
        }
        if (
            Windows is not null
            && Windows.RootElement.TryGetProperty("en", out var english)
            && english.TryGetProperty(key, out var fallback)
        )
            return fallback.GetString() ?? key;
        return key;
    }

    public static string Format(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentUICulture, Get(key), values);
}
