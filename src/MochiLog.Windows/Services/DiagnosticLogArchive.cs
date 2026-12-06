using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace MochiLog_Windows.Services;

// Same header and paths as the Swift archive. The compatibility stream is
// append-only: older peers' byte offsets must never be invalidated by sorting.
public static class DiagnosticLogArchive
{
    public const int FormatVersion = 2;
    private static readonly object Gate = new();
    private static readonly string DefaultAppVersion =
        Assembly
            .GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "unknown";
    private static readonly string DefaultBuild =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

    public static readonly string[] Categories =
    [
        "background",
        "local-collection",
        "pc-transfer",
        "live-battery",
        "cloud-sync",
        "pairing",
        "general",
    ];
    public static readonly HashSet<string> CategorySet = new(Categories, StringComparer.Ordinal);

    public static string Category(string message)
    {
        if (
            message.Contains("local scheduler:", StringComparison.OrdinalIgnoreCase)
            || message.Contains("background", StringComparison.OrdinalIgnoreCase)
            || message.Contains("os wake", StringComparison.OrdinalIgnoreCase)
        )
            return "background";
        if (
            message.Contains("live battery", StringComparison.OrdinalIgnoreCase)
            || message.Contains("current battery", StringComparison.OrdinalIgnoreCase)
            || message.Contains("battery snapshot", StringComparison.OrdinalIgnoreCase)
        )
            return "live-battery";
        if (
            message.Contains("pairing", StringComparison.OrdinalIgnoreCase)
            || message.Contains("usb trust", StringComparison.OrdinalIgnoreCase)
            || message.Contains("ペアリング", StringComparison.Ordinal)
        )
            return "pairing";
        if (
            message.Contains("cloud sharing", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cloudkit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("icloud", StringComparison.OrdinalIgnoreCase)
        )
            return "cloud-sync";
        if (
            message.Contains("local diagnostics", StringComparison.OrdinalIgnoreCase)
            || message.Contains("local collection", StringComparison.OrdinalIgnoreCase)
        )
            return "local-collection";
        if (
            message.Contains("connection:", StringComparison.OrdinalIgnoreCase)
            || message.Contains("transfer", StringComparison.OrdinalIgnoreCase)
            || message.Contains("preflight:", StringComparison.OrdinalIgnoreCase)
            || message.Contains("bonjour", StringComparison.OrdinalIgnoreCase)
            || message.Contains("collection", StringComparison.OrdinalIgnoreCase)
            || message.Contains("受信", StringComparison.Ordinal)
        )
            return "pc-transfer";
        return "general";
    }

    private static string Safe(string value)
    {
        Span<char> buffer = stackalloc char[64];
        var length = 0;
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-')
            {
                buffer[length++] = c;
                if (length == buffer.Length)
                    break;
            }
        }
        return length == 0 ? "unknown" : new string(buffer[..length]);
    }

    private static bool ValidDay(string day) =>
        DateOnly.TryParseExact(
            day,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _
        );

    private static string FormatHeader(
        int version,
        string category,
        string appVersion,
        string build,
        string createdAt
    ) =>
        "# "
        + JsonSerializer.Serialize(
            new
            {
                type = "mochilog-diagnostic-log",
                formatVersion = version,
                category,
                appVersion,
                build,
                recordLayout = "timestamp | message",
                createdAt,
                timeZone = TimeZoneInfo.Local.Id,
            }
        )
        + "\n";

    public static void Append(
        string eventText,
        string root,
        string? appVersion = null,
        string? build = null,
        bool legacy = false
    )
    {
        var day = eventText.Length >= 10 ? eventText[..10] : "";
        if (!ValidDay(day))
            return;
        appVersion ??= DefaultAppVersion;
        build ??= DefaultBuild;
        lock (Gate)
        {
            var category = Category(eventText);
            var version = legacy ? 1 : FormatVersion;
            var identity = legacy ? "legacy" : Safe(appVersion) + "-" + Safe(build);
            var folder = Path.Combine(root, day);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"{category}-v{version}-{identity}.log");
            var aggregate = Path.Combine(root, day + ".log");
            var marker = Path.Combine(folder, $".compat-v{version}-{identity}");
            var needsFileHeader = !File.Exists(file);
            var needsCompatHeader = !File.Exists(marker);
            var headerAppVersion = legacy ? "unknown" : appVersion;
            var headerBuild = legacy ? "unknown" : build;
            var spaceIndex = eventText.IndexOf(' ');
            var createdAt = spaceIndex >= 0 ? eventText[..spaceIndex] : eventText;
            var line = eventText + "\n";

            if (needsFileHeader)
            {
                var header = FormatHeader(
                    version,
                    category,
                    headerAppVersion,
                    headerBuild,
                    createdAt
                );
                File.WriteAllText(file, header + line);
            }
            else
            {
                File.AppendAllText(file, line);
            }
            if (needsCompatHeader)
            {
                var combinedHeader = FormatHeader(
                    version,
                    "combined",
                    headerAppVersion,
                    headerBuild,
                    createdAt
                );
                File.AppendAllText(aggregate, combinedHeader + line);
                File.WriteAllText(marker, combinedHeader);
            }
            else
            {
                File.AppendAllText(aggregate, line);
            }
        }
    }

    public static void RemoveDay(string day, string root)
    {
        if (!ValidDay(day))
            return;
        lock (Gate)
        {
            File.Delete(Path.Combine(root, day + ".log"));
            var folder = Path.Combine(root, day);
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }
}
