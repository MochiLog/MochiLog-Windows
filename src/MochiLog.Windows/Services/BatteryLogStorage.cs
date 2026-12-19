using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MochiLog_Windows.Services;

public sealed record StoredBatteryLog(
    string Id,
    string Path,
    Guid DeviceId,
    string DeviceName,
    string Kind,
    string? Source,
    long Size,
    DateTimeOffset StoredAt,
    bool Pending
)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string LogDay => Name.Length >= 20 ? Name.Substring(10, 10) : "";
}

public sealed class BatteryStorageSettings
{
    public bool KeepAfterDelivery { get; set; }
    public int LimitMB { get; set; } = 500;
    public int RetentionMonths { get; set; } = 1;
}

public static partial class BatteryLogStorage
{
    public sealed record VerifiedBatteryReceipt(string Kind, string? Source, string Day);

    private static readonly object Gate = new();
    private static string ArchiveRoot =>
        System.IO.Path.Combine(StateStore.Root, "BatteryLogArchive");
    private static string SettingsFile =>
        System.IO.Path.Combine(StateStore.Root, "battery-storage.json");

    private static string ReceiptsFile(PairedPhone phone) =>
        System.IO.Path.Combine(
            StateStore.Root,
            "verified-receipts-" + phone.PhysicalDeviceId.ToString("D").ToUpperInvariant() + ".json"
        );

    private static List<VerifiedBatteryReceipt> Receipts(PairedPhone phone)
    {
        try
        {
            return JsonSerializer.Deserialize<List<VerifiedBatteryReceipt>>(
                    File.ReadAllBytes(ReceiptsFile(phone))
                ) ?? [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void RecordReceipt(PairedPhone phone, VerifiedBatteryReceipt receipt)
    {
        var cutoff = DateOnly
            .FromDateTime(DateTime.Now.AddDays(-14))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var entries = Receipts(phone)
            .Where(item => string.CompareOrdinal(item.Day, cutoff) >= 0)
            .ToList();
        if (!entries.Contains(receipt))
            entries.Add(receipt);
        Directory.CreateDirectory(StateStore.Root);
        var file = ReceiptsFile(phone);
        var temporary = file + ".new";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entries));
        File.Move(temporary, file, true);
    }

    private static BatteryStorageSettings _settings = LoadSettings();

    public static BatteryStorageSettings Settings
    {
        get
        {
            lock (Gate)
                return new BatteryStorageSettings
                {
                    KeepAfterDelivery = _settings.KeepAfterDelivery,
                    LimitMB = _settings.LimitMB,
                    RetentionMonths = _settings.RetentionMonths,
                };
        }
    }

    public static void UpdateSettings(bool keep, int limitMB, int retentionMonths)
    {
        lock (Gate)
        {
            _settings = new BatteryStorageSettings
            {
                KeepAfterDelivery = keep,
                LimitMB = Math.Clamp(limitMB, 100, 100_000),
                RetentionMonths = Math.Clamp(retentionMonths, 1, 60),
            };
            Directory.CreateDirectory(StateStore.Root);
            var temporary = SettingsFile + ".new";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(_settings));
            File.Move(temporary, SettingsFile, true);
            PruneLocked();
        }
    }

    private static BatteryStorageSettings LoadSettings()
    {
        try
        {
            return JsonSerializer.Deserialize<BatteryStorageSettings>(
                    File.ReadAllBytes(SettingsFile)
                ) ?? new BatteryStorageSettings();
        }
        catch (IOException)
        {
            return new BatteryStorageSettings();
        }
        catch (JsonException)
        {
            return new BatteryStorageSettings();
        }
    }

    public static void ArchiveAcknowledged(string file, PairedPhone phone, Action<string>? audit = null)
    {
        lock (Gate)
        {
            var resendMarker = file + ".force-resend";
            var autoRepairMarker = file + ".auto-repair";
            var queue = System.IO.Path.GetFullPath(TransferServer.QueuePath(phone));
            var source = System.IO.Path.GetFullPath(file);
            if (
                !source.StartsWith(
                    queue + System.IO.Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new InvalidDataException("Invalid battery log queue path");
            var relative = System.IO.Path.GetRelativePath(queue, source);
            var parts = relative.Split(System.IO.Path.DirectorySeparatorChar);
            // Host/<file>, Host/<source>/<file>, Watch/<file>, Watch/<source>/<file>, および旧フラット配置 <file> をすべて受け入れる
            if (
                !(
                    parts.Length == 1
                    || (
                        (parts.Length == 2 || parts.Length == 3)
                        && parts[0] is ("Host" or "Watch")
                    )
                )
                || !parts[^1].StartsWith("Analytics-", StringComparison.Ordinal)
                || parts[^1].Length < 20
            )
                throw new InvalidDataException("Invalid battery log queue path");
            var kind = parts.Length == 1 ? "Host" : parts[0];
            var sourceName = parts.Length == 3 ? parts[1] : null;
            RecordReceipt(
                phone,
                new VerifiedBatteryReceipt(
                    kind,
                    sourceName,
                    parts[^1].Substring("Analytics-".Length, 10)
                )
            );
            if (!_settings.KeepAfterDelivery)
            {
                RetrySharingViolation(() => File.Delete(file));
                TryPruneFile(new FileInfo(resendMarker), audit);
                TryPruneFile(new FileInfo(autoRepairMarker), audit);
                return;
            }
            var destination = System.IO.Path.Combine(
                ArchiveRoot,
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant(),
                relative
            );
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
                RetrySharingViolation(() => File.Delete(source));
            else
            {
                RetrySharingViolation(() => File.Move(source, destination));
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
            }
            TryPruneFile(new FileInfo(resendMarker), audit);
            TryPruneFile(new FileInfo(autoRepairMarker), audit);
            PruneLocked(audit);
        }
    }

    public static IReadOnlyList<StoredBatteryLog> List(IReadOnlyList<PairedPhone> phones)
    {
        lock (Gate)
        {
            var rows = new List<StoredBatteryLog>();
            var names = phones
                .GroupBy(phone => phone.PhysicalDeviceId)
                .ToDictionary(group => group.Key, group => group.Last().Name);
            foreach (var phone in phones)
            {
                Scan(
                    TransferServer.QueuePath(phone),
                    phone.PhysicalDeviceId,
                    phone.Name,
                    true,
                    rows
                );
            }
            if (Directory.Exists(ArchiveRoot))
            {
                foreach (var folder in Directory.EnumerateDirectories(ArchiveRoot))
                {
                    if (!Guid.TryParse(System.IO.Path.GetFileName(folder), out var deviceId))
                        continue;
                    Scan(
                        folder,
                        deviceId,
                        names.GetValueOrDefault(deviceId)
                            ?? deviceId.ToString("D").ToUpperInvariant(),
                        false,
                        rows
                    );
                }
            }
            return rows.OrderByDescending(row => row.StoredAt).ToArray();
        }
    }

    /// <summary>単一端末分のキューとアーカイブのみを走査してログ一覧を返す。</summary>
    public static IReadOnlyList<StoredBatteryLog> List(PairedPhone phone)
    {
        lock (Gate)
        {
            var rows = new List<StoredBatteryLog>();
            Scan(
                TransferServer.QueuePath(phone),
                phone.PhysicalDeviceId,
                phone.Name,
                true,
                rows
            );
            var deviceArchive = System.IO.Path.Combine(
                ArchiveRoot,
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant()
            );
            Scan(deviceArchive, phone.PhysicalDeviceId, phone.Name, false, rows);
            return rows.OrderByDescending(row => row.StoredAt).ToArray();
        }
    }

    /// <summary>端末 ID とベーストークンからアーカイブ済みファイルのパスを O(1) で直接解決する。</summary>
    internal static string? FindArchived(Guid deviceId, string baseToken)
    {
        var deviceArchive = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(ArchiveRoot, deviceId.ToString("D").ToUpperInvariant())
        );
        var candidate = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(
                deviceArchive,
                baseToken.Replace("::", System.IO.Path.DirectorySeparatorChar.ToString())
            )
        );
        if (
            !candidate.StartsWith(
                deviceArchive + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return null;
        return File.Exists(candidate) ? candidate : null;
    }

    public static bool HasRequiredDailyLogs(PairedPhone phone, string day)
    {
        try
        {
            return HasRequiredDailyLogs(phone.Model, List(phone), day, Receipts(phone));
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static bool HasRequiredDailyLogs(
        string model,
        IReadOnlyList<StoredBatteryLog> rows,
        string day,
        IReadOnlyList<VerifiedBatteryReceipt>? receipts = null
    )
    {
        receipts ??= [];
        if (
            !rows.Any(row => row.Kind == "Host" && row.LogDay == day)
            && !receipts.Any(row => row.Kind == "Host" && row.Day == day)
        )
            return false;
        if (model.StartsWith("iPad", StringComparison.Ordinal))
            return true;
        if (
            !model.StartsWith("iPhone", StringComparison.Ordinal)
            || !DateOnly.TryParseExact(
                day,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
            return false;
        var oldestDay = date.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedWatches = rows.Where(row =>
                row.Kind == "Watch"
                && string.CompareOrdinal(row.LogDay, oldestDay) >= 0
                && string.CompareOrdinal(row.LogDay, day) <= 0
                && row.Source is not null
            )
            .Select(row => row.Source!)
            .Concat(
                receipts
                    .Where(row =>
                        row.Kind == "Watch"
                        && string.CompareOrdinal(row.Day, oldestDay) >= 0
                        && string.CompareOrdinal(row.Day, day) <= 0
                        && row.Source is not null
                    )
                    .Select(row => row.Source!)
            )
            .ToHashSet(StringComparer.Ordinal);
        if (expectedWatches.Count == 0)
            return false;
        var todayWatches = rows.Where(row =>
                row.Kind == "Watch" && row.LogDay == day && row.Source is not null
            )
            .Select(row => row.Source!)
            .Concat(
                receipts
                    .Where(row => row.Kind == "Watch" && row.Day == day && row.Source is not null)
                    .Select(row => row.Source!)
            )
            .ToHashSet(StringComparer.Ordinal);
        return expectedWatches.IsSubsetOf(todayWatches);
    }

    private static void Scan(
        string root,
        Guid deviceId,
        string deviceName,
        bool pending,
        List<StoredBatteryLog> rows
    )
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists)
            return;
        var idPrefix =
            (pending ? "pending/" : "archive/")
            + deviceId.ToString("D").ToUpperInvariant()
            + "/";
        foreach (
            var info in directory.EnumerateFiles(
                "Analytics-*.ips.ca.synced",
                SearchOption.AllDirectories
            )
        )
        {
            var parts = System
                .IO.Path.GetRelativePath(root, info.FullName)
                .Split(System.IO.Path.DirectorySeparatorChar);
            if (
                !(
                    parts.Length == 1
                    || (parts.Length is (2 or 3) && parts[0] is ("Host" or "Watch"))
                )
            )
                continue;
            var kind = parts.Length == 1 ? "Host" : parts[0];
            rows.Add(
                new StoredBatteryLog(
                    idPrefix + string.Join('/', parts),
                    info.FullName,
                    deviceId,
                    deviceName,
                    kind,
                    parts.Length == 3 ? parts[1] : null,
                    info.Length,
                    info.LastWriteTimeUtc,
                    pending
                )
            );
        }
    }

    public static void Delete(IReadOnlyList<StoredBatteryLog> rows)
    {
        lock (Gate)
            foreach (var row in rows.Where(row => !row.Pending))
                File.Delete(row.Path);
    }

    public static void Export(IReadOnlyList<StoredBatteryLog> rows, string directory)
    {
        // 再送待ちと保管済みが同時に選択された場合でも同一宛先への重複コピー衝突を防ぐ
        var exportedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var folder = System.IO.Path.Combine(
                directory,
                row.DeviceId.ToString("D").ToUpperInvariant(),
                row.Kind,
                row.Source ?? ""
            );
            Directory.CreateDirectory(folder);
            var destination = System.IO.Path.Combine(folder, row.Name);
            if (!exportedDestinations.Add(destination))
                continue;
            File.Copy(row.Path, destination, overwrite: false);
        }
    }

    public static int Requeue(
        IReadOnlyList<StoredBatteryLog> rows,
        IReadOnlyList<PairedPhone> phones
    )
    {
        lock (Gate)
        {
            var copied = 0;
            foreach (var row in rows.Where(row => !row.Pending))
            {
                var phone = phones.FirstOrDefault(phone => phone.PhysicalDeviceId == row.DeviceId);
                if (phone is null)
                    continue;
                var archived = System.IO.Path.Combine(
                    ArchiveRoot,
                    row.DeviceId.ToString("D").ToUpperInvariant()
                );
                var relative = System.IO.Path.GetRelativePath(archived, row.Path);
                var destination = System.IO.Path.Combine(TransferServer.QueuePath(phone), relative);
                if (File.Exists(destination))
                    continue;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                try
                {
                    File.Copy(row.Path, destination);
                    File.WriteAllBytes(destination + ".force-resend", []);
                }
                catch
                {
                    File.Delete(destination);
                    throw;
                }
                copied++;
            }
            return copied;
        }
    }

    /// <summary>
    /// 修復対応版モバイルアプリとの初回接続時に、保管庫の過去ログを1回だけ強制再送キューへ投入します。
    /// 完了マーカーが存在する場合は再投入せず、複数回接続されても安全に冪等動作します。
    /// </summary>
    public static int RequeueArchiveForRepairIfNeeded(PairedPhone phone, string version = "1") =>
        RequeueArchiveForRepairIfNeeded(phone, version, dualCellOnly: false);

    /// <summary>片方のセルだけを保存した過去の記録を修復するため、マルチセル端末だけを再送対象にします。</summary>
    public static int RequeueArchiveForDualCellRepairIfNeeded(PairedPhone phone, string version = "2") =>
        RequeueArchiveForRepairIfNeeded(phone, version, dualCellOnly: true);

    // 10 などをセル1と誤認しないよう、値の直後が区切り文字か行末の場合だけ一致させる。
    [GeneratedRegex("\"BatteryPackID\": ?1(?:[,}\\] \\t]|$)")]
    private static partial Regex SecondBatteryPackRegex();

    private static bool HasSecondBatteryPack(string archivedRoot)
    {
        var recentLogs = new DirectoryInfo(archivedRoot)
            .EnumerateFiles("Analytics-*.ips.ca.synced", SearchOption.AllDirectories)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .Take(3);
        foreach (var file in recentLogs)
        {
            try
            {
                foreach (var line in File.ReadLines(file.FullName))
                    if (SecondBatteryPackRegex().IsMatch(line))
                        return true;
            }
            catch (IOException)
            {
                // 読み取れないログは飛ばし、最新3件のうち残りのログで判定する。
                continue;
            }
        }
        return false;
    }

    private static int RequeueArchiveForRepairIfNeeded(
        PairedPhone phone,
        string version,
        bool dualCellOnly
    )
    {
        lock (Gate)
        {
            var deviceKey = phone.PhysicalDeviceId.ToString("D").ToUpperInvariant();
            var markerPath = System.IO.Path.Combine(
                StateStore.Root,
                $"archive-repair-v{version}-{deviceKey}.json"
            );
            if (File.Exists(markerPath))
                return 0;

            var archivedRoot = System.IO.Path.Combine(ArchiveRoot, deviceKey);
            var queueRoot = TransferServer.QueuePath(phone);
            var queued = 0;

            // 単セル端末にも0件の完了マーカーを保存し、次回以降は保管庫を走査しない。
            if (
                Directory.Exists(archivedRoot)
                && (
                    !dualCellOnly
                    || string.Equals(phone.Model, "iPhone19,4", StringComparison.Ordinal)
                    || HasSecondBatteryPack(archivedRoot)
                )
            )
            {
                foreach (
                    var file in Directory.EnumerateFiles(
                        archivedRoot,
                        "Analytics-*.ips.ca.synced",
                        SearchOption.AllDirectories
                    )
                )
                {
                    var relative = System.IO.Path.GetRelativePath(archivedRoot, file);
                    var destination = System.IO.Path.Combine(queueRoot, relative);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                    if (!File.Exists(destination))
                        File.Copy(file, destination);
                    var forceMarker = destination + ".force-resend";
                    if (!File.Exists(forceMarker))
                        File.WriteAllBytes(forceMarker, []);
                    // スマホ側で自動修復の進捗バナーを表示できるよう、自動修復由来マーカーを付与する
                    var autoRepairMarker = destination + ".auto-repair";
                    if (!File.Exists(autoRepairMarker))
                        File.WriteAllBytes(autoRepairMarker, []);
                    queued++;
                }
            }

            Directory.CreateDirectory(StateStore.Root);
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    version,
                    requeued = queued,
                    completedAt = DateTimeOffset.UtcNow.ToString("O"),
                }
            );
            var tempPath = markerPath + ".tmp";
            File.WriteAllBytes(tempPath, payload);
            File.Move(tempPath, markerPath, overwrite: true);
            return queued;
        }
    }

    public static void Prune()
    {
        lock (Gate)
            PruneLocked();
    }

    private static void RetrySharingViolation(Action operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (IOException error) when (attempt < 2 && (error.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(50 * (attempt + 1)));
            }
        }
    }

    private static bool TryPruneFile(FileInfo file, Action<string>? audit)
    {
        try
        {
            RetrySharingViolation(file.Delete);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var message = $"Archive cleanup deferred for {file.Name}: {error.Message}";
            if (audit is not null)
                audit(message);
            else
                System.Diagnostics.Trace.TraceWarning(message);
            return false;
        }
    }

    private static void PruneLocked(Action<string>? audit = null)
    {
        var archiveDirectory = new DirectoryInfo(ArchiveRoot);
        if (!archiveDirectory.Exists)
            return;
        var cutoff = DateTime.UtcNow.AddMonths(-Math.Clamp(_settings.RetentionMonths, 1, 60));
        var retained = new List<FileInfo>();
        long total = 0;
        foreach (
            var file in archiveDirectory.EnumerateFiles(
                "Analytics-*.ips.ca.synced",
                SearchOption.AllDirectories
            )
        )
        {
            if (file.LastWriteTimeUtc < cutoff)
                TryPruneFile(file, audit);
            else
            {
                retained.Add(file);
                total += file.Length;
            }
        }
        var limit = (long)Math.Clamp(_settings.LimitMB, 100, 100_000) * 1_000_000;
        if (total <= limit)
            return;
        foreach (var file in retained.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= limit)
                break;
            var length = file.Length;
            if (TryPruneFile(file, audit))
                total -= length;
        }
    }
}
