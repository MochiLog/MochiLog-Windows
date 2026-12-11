using System.Globalization;
using System.Text.Json;

namespace MochiLog_Windows.Services;

// The archive fields travel inside the existing nonce-bound AES-GCM diagnostics
// payload. A chunk is appended only at its expected byte offset, so retries
// cannot duplicate or skip earlier log data.
public static class DebugArchiveSync
{
    private const int MaximumDayBytes = 64_000_000;
    private static readonly object SnapshotLock = new();
    private static readonly Dictionary<
        Guid,
        (DateTimeOffset Captured, Dictionary<string, int> Manifest)
    > Snapshots = [];
    private static string LocalRoot => Path.Combine(StateStore.Root, "DebugLogs");
    public static int RetentionDays
    {
        get
        {
            var file = Path.Combine(StateStore.Root, "debug-retention-days.txt");
            try
            {
                return int.TryParse(File.ReadAllText(file), out var days)
                    ? Math.Clamp(days, 7, 365)
                    : 30;
            }
            catch (IOException)
            {
                return 30;
            }
            catch (UnauthorizedAccessException)
            {
                return 30;
            }
        }
    }

    private static string RemoteRoot(Guid deviceId) =>
        Path.Combine(StateStore.Root, "PhoneDebugLogs", deviceId.ToString("D").ToUpperInvariant());

    private static string? Expand(string compact) =>
        compact.Length == 8
        && compact.All(char.IsAsciiDigit)
        && DateOnly.TryParseExact(
            compact,
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static string Compact(string day) => day.Replace("-", "", StringComparison.Ordinal);

    private static string[] Days(string directory) =>
        Directory.Exists(directory)
            ? Directory
                .EnumerateFiles(directory, "*.log")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(day =>
                    day is not null
                    && DateOnly.TryParseExact(
                        day,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out _
                    )
                )
                .Select(day => day!)
                .OrderByDescending(day => day, StringComparer.Ordinal)
                .ToArray()
            : [];

    public static IReadOnlyList<string> PhoneDays(Guid deviceId) => Days(RemoteRoot(deviceId));

    public static string PhoneText(Guid deviceId, string day)
    {
        if (
            !DateOnly.TryParseExact(
                day,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _
            )
        )
            return "";
        try
        {
            // 同期追記・削除処理と共有違反を起こさないよう FileShare.ReadWrite | FileShare.Delete を指定して開く
            var path = Path.Combine(RemoteRoot(deviceId), day + ".log");
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static void PruneAllRemote(int retentionDays)
    {
        var root = Path.Combine(StateStore.Root, "PhoneDebugLogs");
        if (!Directory.Exists(root))
            return;
        var cutoff = DateOnly
            .FromDateTime(DateTime.Today)
            .AddDays(1 - Math.Clamp(retentionDays, 7, 365))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var folder in Directory.EnumerateDirectories(root))
        foreach (var old in Days(folder).Where(day => string.CompareOrdinal(day, cutoff) < 0))
        {
            try
            {
                File.Delete(Path.Combine(folder, old + ".log"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static Dictionary<string, int> LocalManifest()
    {
        var result = new Dictionary<string, int>();
        foreach (var day in Days(LocalRoot))
        {
            var size = new FileInfo(Path.Combine(LocalRoot, day + ".log")).Length;
            if (size is >= 0 and <= MaximumDayBytes)
                result[Compact(day)] = (int)size;
        }
        return result;
    }

    public static Dictionary<string, int> LocalManifest(Guid deviceId)
    {
        lock (SnapshotLock)
        {
            if (
                Snapshots.TryGetValue(deviceId, out var snapshot)
                && DateTimeOffset.Now - snapshot.Captured < TimeSpan.FromMinutes(10)
            )
                return snapshot.Manifest;
            var manifest = LocalManifest();
            Snapshots[deviceId] = (DateTimeOffset.Now, manifest);
            return manifest;
        }
    }

    public static void RefreshSnapshot(Guid deviceId)
    {
        lock (SnapshotLock)
            Snapshots.Remove(deviceId);
    }

    public static void RefreshAllSnapshots()
    {
        lock (SnapshotLock)
            Snapshots.Clear();
    }

    public static Dictionary<string, object>? RequestPhoneChunk(byte[]? phoneReport, Guid deviceId)
    {
        if (phoneReport is null)
            return null;
        using var parsed = JsonDocument.Parse(phoneReport);
        if (
            !parsed.RootElement.TryGetProperty("archiveManifest", out var manifest)
            || manifest.ValueKind != JsonValueKind.Object
        )
            return null;
        var cutoff = DateOnly
            .FromDateTime(DateTime.Today)
            .AddDays(1 - RetentionDays)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (
            var entry in manifest
                .EnumerateObject()
                .OrderByDescending(item => item.Name, StringComparer.Ordinal)
        )
        {
            var day = Expand(entry.Name);
            if (
                day is null
                || entry.Value.ValueKind != JsonValueKind.Number
                || !entry.Value.TryGetInt32(out var size)
                || size is < 0 or > MaximumDayBytes
                || string.CompareOrdinal(day, cutoff) < 0
            )
                continue;
            var file = Path.Combine(RemoteRoot(deviceId), day + ".log");
            var current = File.Exists(file) ? new FileInfo(file).Length : 0;
            if (current < size)
                return new Dictionary<string, object>
                {
                    ["day"] = entry.Name,
                    ["offset"] = current,
                    ["end"] = size,
                };
        }
        return null;
    }

    public static Dictionary<string, object>? ComputerChunk(
        byte[]? phoneReport,
        int maximum = 8_192
    )
    {
        if (phoneReport is null)
            return null;
        using var parsed = JsonDocument.Parse(phoneReport);
        if (
            !parsed.RootElement.TryGetProperty("archiveRequest", out var request)
            || request.ValueKind != JsonValueKind.Object
            || !request.TryGetProperty("day", out var compactElement)
            || compactElement.ValueKind != JsonValueKind.String
            || compactElement.GetString() is not { } compact
            || Expand(compact) is not { } day
            || !request.TryGetProperty("offset", out var offsetElement)
            || offsetElement.ValueKind != JsonValueKind.Number
            || !offsetElement.TryGetInt64(out var offset)
            || offset is < 0 or > MaximumDayBytes
        )
            return null;
        var file = Path.Combine(LocalRoot, day + ".log");
        if (!File.Exists(file))
            return null;
        try
        {
            // ログ追記やユーザーによるデバッグログ削除と競合しないよう共有モードを指定する
            using var stream = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            if (offset >= stream.Length)
                return null;
            var end = stream.Length;
            if (request.TryGetProperty("end", out var endElement))
            {
                if (
                    endElement.ValueKind != JsonValueKind.Number
                    || !endElement.TryGetInt64(out var requestedEnd)
                    || requestedEnd <= offset
                    || requestedEnd > MaximumDayBytes
                )
                    return null;
                end = Math.Min(end, requestedEnd);
            }
            stream.Seek(offset, SeekOrigin.Begin);
            var data = new byte[Math.Min(maximum, (int)(end - offset))];
            var count = stream.Read(data);
            if (count == 0)
                return null;
            return new Dictionary<string, object>
            {
                ["day"] = compact,
                ["offset"] = offset,
                ["data"] = Convert.ToBase64String(data.AsSpan(0, count)),
            };
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void ReceivePhoneChunk(
        byte[] report,
        Guid deviceId,
        int retentionDays,
        Action<string>? trace = null
    )
    {
        using var parsed = JsonDocument.Parse(report);
        if (
            parsed.RootElement.TryGetProperty("archiveRefresh", out var refresh)
            && refresh.ValueKind == JsonValueKind.True
        )
            RefreshSnapshot(deviceId);
        if (
            !parsed.RootElement.TryGetProperty("archiveChunk", out var chunk)
            || chunk.ValueKind != JsonValueKind.Object
            || !chunk.TryGetProperty("day", out var compactElement)
            || compactElement.ValueKind != JsonValueKind.String
            || compactElement.GetString() is not { } compact
            || Expand(compact) is not { } day
            || !chunk.TryGetProperty("offset", out var offsetElement)
            || offsetElement.ValueKind != JsonValueKind.Number
            || !offsetElement.TryGetInt64(out var offset)
            || offset is < 0 or > MaximumDayBytes
            || !chunk.TryGetProperty("data", out var encodedElement)
            || encodedElement.ValueKind != JsonValueKind.String
            || encodedElement.GetString() is not { } encoded
        )
            return;
        byte[] data;
        try
        {
            data = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return;
        }
        if (data.Length is < 1 or > 8_192 || offset + data.Length > MaximumDayBytes)
            return;
        var directory = RemoteRoot(deviceId);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, day + ".log");
        var appended = DiagnosticArchiveChunk.Append(file, offset, data);
        if (appended <= 0)
        {
            if (appended < 0)
                trace?.Invoke(
                    $"Debug archive sync: phone chunk rejected; device={deviceId:D}, day={day}, offset={offset}; conflicting bytes or missing earlier data"
                );
            return;
        }
        var total = offset + data.Length;
        long? expected =
            parsed.RootElement.TryGetProperty("archiveManifest", out var manifest)
            && manifest.ValueKind == JsonValueKind.Object
            && manifest.TryGetProperty(compact, out var advertised)
            && advertised.ValueKind == JsonValueKind.Number
            && advertised.TryGetInt64(out var size)
            && size is >= 0 and <= MaximumDayBytes
                ? size
                : null;
        var caughtUp = expected is { } end && offset < end && total >= end;
        if (offset == 0 || offset / 65_536 != total / 65_536 || caughtUp)
            trace?.Invoke(
                $"Debug archive sync: phone chunk stored; device={deviceId:D}, day={day}, offset={offset}, bytes={data.Length}, total={total}, snapshotEnd={expected?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, snapshotCaughtUp={caughtUp}"
            );
        var cutoff = DateOnly
            .FromDateTime(DateTime.Today)
            .AddDays(1 - retentionDays)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var old in Days(directory).Where(item => string.CompareOrdinal(item, cutoff) < 0))
            File.Delete(Path.Combine(directory, old + ".log"));
    }
}
