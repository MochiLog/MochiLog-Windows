using System.Text;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public static class DiagnosticLogViewer
{
    private const string LegacyHeader =
        "# {\"type\":\"mochilog-diagnostic-log\",\"formatVersion\":1,\"appVersion\":\"unknown\",\"build\":\"unknown\"}";

    /// <summary>1 パスでカテゴリ一覧・フィルタ済み全文・仮想化表示用の行配列を同時に構築する。</summary>
    public static (string[] Categories, string FilteredText, string[] Lines) Inspect(
        string text,
        string? category
    )
    {
        var active =
            category is not null && DiagnosticLogArchive.CategorySet.Contains(category)
                ? category
                : null;
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (active is null)
        {
            var allLines = new List<string>();
            using var reader = new StringReader(text);
            var header = LegacyHeader;
            string? fixedCategory = null;
            var supported = true;
            while (reader.ReadLine() is { } line)
            {
                allLines.Add(line);
                if (line.Length == 0)
                    continue;
                if (TryParseHeader(line, ref header, ref supported, ref fixedCategory))
                    continue;
                found.Add(
                    supported ? fixedCategory ?? DiagnosticLogArchive.Category(line) : "general"
                );
            }
            var categories = DiagnosticLogArchive.Categories.Where(found.Contains).ToArray();
            return (categories, text, allLines.ToArray());
        }
        else
        {
            var output = new StringBuilder();
            var filteredLines = new List<string>();
            string? previous = null;
            Visit(
                text,
                (actual, header, line) =>
                {
                    found.Add(actual);
                    if (actual != active)
                        return;
                    if (previous != header)
                    {
                        output.AppendLine(header);
                        filteredLines.Add(header);
                        previous = header;
                    }
                    output.AppendLine(line);
                    filteredLines.Add(line);
                }
            );
            var categories = DiagnosticLogArchive.Categories.Where(found.Contains).ToArray();
            return (categories, output.ToString().TrimEnd('\r', '\n'), filteredLines.ToArray());
        }
    }

    public static string[] Categories(string text)
    {
        var categories = new HashSet<string>(StringComparer.Ordinal);
        Visit(text, (category, _, _) => categories.Add(category));
        return DiagnosticLogArchive.Categories.Where(categories.Contains).ToArray();
    }

    public static string Text(string text, string? category)
    {
        if (category is null || !DiagnosticLogArchive.CategorySet.Contains(category))
            return text;
        var output = new StringBuilder();
        string? previous = null;
        Visit(
            text,
            (actual, header, line) =>
            {
                if (actual != category)
                    return;
                if (previous != header)
                {
                    output.AppendLine(header);
                    previous = header;
                }
                output.AppendLine(line);
            }
        );
        return output.ToString().TrimEnd('\r', '\n');
    }

    private static bool TryParseHeader(
        string line,
        ref string header,
        ref bool supported,
        ref string? fixedCategory
    )
    {
        if (!line.StartsWith("# ", StringComparison.Ordinal))
            return false;
        try
        {
            using var parsed = JsonDocument.Parse(line.AsMemory(2));
            var value = parsed.RootElement;
            if (
                value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "mochilog-diagnostic-log"
                && value.TryGetProperty("formatVersion", out var version)
                && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var number)
            )
            {
                header = line;
                supported = number is 1 or 2;
                fixedCategory =
                    value.TryGetProperty("category", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && name.GetString() is { } candidate
                    && DiagnosticLogArchive.CategorySet.Contains(candidate)
                        ? candidate
                        : null;
                return true;
            }
        }
        catch (JsonException)
        { /* 不明なヘッダーは通常行として保持する */
        }
        return false;
    }

    private static void Visit(string text, Action<string, string, string> consume)
    {
        var header = LegacyHeader;
        string? fixedCategory = null;
        var supported = true;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
                continue;
            if (TryParseHeader(line, ref header, ref supported, ref fixedCategory))
                continue;
            consume(
                supported ? fixedCategory ?? DiagnosticLogArchive.Category(line) : "general",
                header,
                line
            );
        }
    }
}
