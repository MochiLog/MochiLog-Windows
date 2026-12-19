using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MochiLog_Windows.Services;

static partial class Program
{
    private static void CheckUiText()
    {
        (string Culture, string Expected)[] cases =
        [
            ("en-US", "en"),
            ("ja-JP", "ja"),
            ("de-DE", "de"),
            ("es-ES", "es"),
            ("fr-FR", "fr"),
            ("ko-KR", "ko"),
            ("zh-CN", "zh-Hans"),
            ("zh-Hans", "zh-Hans"),
            ("zh-TW", "zh-Hant"),
            ("zh-HK", "zh-Hant"),
            ("zh-MO", "zh-Hant"),
            ("zh-Hant", "zh-Hant"),
            ("pt", "pt-BR"),
            ("pt-BR", "pt-BR"),
            ("pt-PT", "pt-BR"),
            ("vi-VN", "vi"),
            ("th-TH", "th"),
            ("tr-TR", "tr"),
            ("it-IT", "en"),
        ];
        foreach (var (culture, expected) in cases)
        {
            var actual = UiText.ResolveLanguage(CultureInfo.GetCultureInfo(culture));
            Check(actual == expected, $"{culture} の解決結果は {actual}（期待値 {expected}）");
        }

        var path = Path.Combine(AppContext.BaseDirectory, "resources", "WindowsStrings.json");
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(
            stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }
        );
        var root = document.RootElement;
        var languages = cases.Select(c => c.Expected).ToHashSet();
        Check(
            languages.Count == 12 && languages.SetEquals(root.EnumerateObject().Select(p => p.Name)),
            "WindowsStrings.json の言語一覧が対応する12言語と一致しません"
        );
        var english = root.GetProperty("en")
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => Placeholders(p.Value.GetString()!));
        Check(english.Count == 200, "英語のキー数が200件ではありません");
        foreach (var language in languages)
        {
            var group = root.GetProperty(language);
            Check(group.GetPropertyCount() == english.Count, $"{language} のキー数が異なります");
            foreach (var (key, expected) in english)
            {
                Check(group.TryGetProperty(key, out var item), $"{language}/{key} がありません");
                var value = item.GetString();
                Check(!string.IsNullOrWhiteSpace(value), $"{language}/{key} が空です");
                Check(
                    Placeholders(value!).SequenceEqual(expected),
                    $"{language}/{key} のプレースホルダが英語と一致しません"
                );
            }
        }
        Console.WriteLine("PASS: UI 言語の解決と12言語各200件のキー・書式を確認しました");
        CheckSharedCatalog(languages);
    }

    private static void CheckSharedCatalog(
        HashSet<string> languages,
        [CallerFilePath] string sourceFile = ""
    )
    {
        // Shared.xcstrings はテストの出力先にコピーされないため、ソースからの相対パスで読む。
        var path = Path.Combine(
            Path.GetDirectoryName(sourceFile)!, "..", "..", "resources", "Shared.xcstrings"
        );
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(
            stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }
        );
        var strings = document.RootElement.GetProperty("strings");
        Check(strings.GetPropertyCount() == 268, "Shared.xcstrings のキー数が268件ではありません");
        foreach (var entry in strings.EnumerateObject())
        {
            var translations = entry.Value.GetProperty("localizations");
            Check(
                languages.SetEquals(translations.EnumerateObject().Select(p => p.Name)),
                $"Shared.xcstrings/{entry.Name} の言語一覧が対応する12言語と一致しません"
            );
            var english = translations.GetProperty("en").GetProperty("stringUnit");
            var expected = CatalogPlaceholders(english.GetProperty("value").GetString()!);
            foreach (var translation in translations.EnumerateObject())
            {
                var label = $"Shared.xcstrings/{translation.Name}/{entry.Name}";
                var unit = translation.Value.GetProperty("stringUnit");
                Check(unit.GetProperty("state").GetString() == "translated", $"{label} が未翻訳です");
                var value = unit.GetProperty("value").GetString();
                Check(!string.IsNullOrWhiteSpace(value), $"{label} が空です");
                Check(
                    CatalogPlaceholders(value!).SequenceEqual(expected),
                    $"{label} のプレースホルダまたは順序が英語と一致しません"
                );
            }
        }
        Console.WriteLine("PASS: Shared.xcstrings の12言語各268件の翻訳状態・書式を確認しました");
    }

    private static string[] CatalogPlaceholders(string value)
    {
        // 位置指定のない printf 形式も含むため、出現順のまま比較する。
        return Regex.Matches(
            value,
            @"%(?:\d+\$)?[-+ #0']*(?:\d+|\*)?(?:\.(?:\d+|\*))?(?:hh|ll|[hljztLq])?[@diuoxXfFeEgGaAcCsSpn%]|\{\d+(?:,[^}:]+)?(?::[^}]+)?\}"
        ).Select(m => m.Value).ToArray();
    }

    private static string[] Placeholders(string value)
    {
        // 書式の構文を検証し、語順の違いを許容しながら重複も含めて比較する。
        CompositeFormat.Parse(value);
        return Regex.Matches(value.Replace("{{", ""), @"\{[^{}]+\}")
            .Select(m => m.Value)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
