using System.Globalization;
using System.IO.Compression;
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
    public long RawSize { get; init; } = Size;
    public bool IsCompressed { get; init; }
    public string RelativePath { get; init; } = System.IO.Path.GetFileName(Path);
    public string? PackFileName { get; init; }
    internal string? RawDigest { get; init; }
    public string Name => System.IO.Path.GetFileName(RelativePath);
    public string LogDay => Name.Length >= 20 ? Name.Substring(10, 10) : "";
}

public sealed class BatteryStorageSettings
{
    public bool KeepAfterDelivery { get; set; } = true;
    public bool CompressionEnabled { get; set; } = true;
    public int LimitMB { get; set; }
    public int RetentionMonths { get; set; }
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
                    CompressionEnabled = _settings.CompressionEnabled,
                    LimitMB = _settings.LimitMB,
                    RetentionMonths = _settings.RetentionMonths,
                };
        }
    }

    public static void UpdateSettings(
        bool keep,
        int limitMB,
        int retentionMonths,
        bool? compressionEnabled = null
    )
    {
        lock (Gate)
        {
            var settings = new BatteryStorageSettings
            {
                KeepAfterDelivery = keep,
                CompressionEnabled = compressionEnabled ?? _settings.CompressionEnabled,
                LimitMB = limitMB <= 0 ? 0 : Math.Clamp(limitMB, 100, 100_000),
                RetentionMonths = retentionMonths <= 0 ? 0 : Math.Clamp(retentionMonths, 1, 60),
            };
            WriteAtomic(SettingsFile, output => JsonSerializer.Serialize(output, settings));
            _settings = settings;
            PruneLocked();
        }
    }

    internal static BatteryStorageSettings LoadSettings()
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

    private static bool _pruneScheduled;

    public static void ArchiveAcknowledged(
        string file,
        PairedPhone phone,
        Action<string>? audit = null
    )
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
            var relative = Path.GetRelativePath(queue, source)
                .Replace(Path.DirectorySeparatorChar, '/');
            var parts = LogParts(relative);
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
            var root = DeviceRoot(phone.PhysicalDeviceId);
            var destination = Path.Combine(root, relative);
            var compressed = destination + BrotliSuffix;
            // 再送の ACK では同じ原本を重複保管せず、既存の保存日時を維持する。
            var archived = FindArchived(phone.PhysicalDeviceId, relative);
            if (archived is not null)
            {
                var existing = archived.RawDigest ?? FileDigest(archived.Path);
                if (existing != FileDigest(source))
                    throw new IOException("Archived log content differs from the queue.");
                RetrySharingViolation(() => File.Delete(source));
            }
            else if (_settings.CompressionEnabled)
            {
                WriteAtomic(
                    compressed,
                    output =>
                    {
                        using var input = File.OpenRead(source);
                        using var encoder = new BrotliStream(
                            output,
                            CompressionLevel.SmallestSize,
                            leaveOpen: true
                        );
                        input.CopyTo(encoder);
                    }
                );
                RetrySharingViolation(() => File.Delete(source));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                RetrySharingViolation(() => File.Move(source, destination));
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
            }
            TryPruneFile(new FileInfo(resendMarker), audit);
            TryPruneFile(new FileInfo(autoRepairMarker), audit);
            // 月別パックの再圧縮が必要な剪定は転送応答から切り離す。
            if ((_settings.LimitMB > 0 || _settings.RetentionMonths > 0) && !_pruneScheduled)
            {
                _pruneScheduled = true;
                _ = Task.Run(() =>
                {
                    lock (Gate)
                    {
                        try
                        {
                            PruneLocked();
                        }
                        catch (Exception error)
                        {
                            System.Diagnostics.Trace.TraceWarning(error.Message);
                        }
                        finally
                        {
                            _pruneScheduled = false;
                        }
                    }
                });
            }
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
            Scan(TransferServer.QueuePath(phone), phone.PhysicalDeviceId, phone.Name, true, rows);
            var deviceArchive = System.IO.Path.Combine(
                ArchiveRoot,
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant()
            );
            Scan(deviceArchive, phone.PhysicalDeviceId, phone.Name, false, rows);
            return rows.OrderByDescending(row => row.StoredAt).ToArray();
        }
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
        if (!Directory.Exists(root))
            return;
        if (pending)
            rows.AddRange(LooseRows(root, deviceId, deviceName, true));
        else
            rows.AddRange(ArchiveRows(root, deviceId, deviceName));
    }

    private static IEnumerable<StoredBatteryLog> ArchiveRows(
        string root,
        Guid deviceId,
        string name
    ) =>
        PackedRows(root, deviceId, name)
            .Concat(LooseRows(root, deviceId, name, false))
            .DistinctBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);

    public static void Delete(IReadOnlyList<StoredBatteryLog> rows)
    {
        lock (Gate)
        {
            foreach (var device in rows.Where(row => !row.Pending).GroupBy(row => row.DeviceId))
            {
                var paths = device
                    .Select(row => row.RelativePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var root = DeviceRoot(device.Key);
                var packed = PackedRows(root, device.Key, "").GroupBy(row => row.Path).ToArray();
                foreach (var relative in paths)
                {
                    LogParts(relative);
                    var path = Path.GetFullPath(Path.Combine(root, relative));
                    if (File.Exists(path))
                        RetrySharingViolation(() => File.Delete(path));
                    if (File.Exists(path + BrotliSuffix))
                        RetrySharingViolation(() => File.Delete(path + BrotliSuffix));
                    SingleMetadata.Remove(path + BrotliSuffix);
                    TryPruneFile(new FileInfo(CachePath(device.Key, relative)), null);
                }
                foreach (
                    var group in packed.Where(group =>
                        group.Any(row => paths.Contains(row.RelativePath))
                    )
                )
                {
                    var keep = group.Where(row => !paths.Contains(row.RelativePath)).ToArray();
                    if (keep.Length == 0)
                    {
                        var index = LoadIndex(root);
                        RetrySharingViolation(() => File.Delete(group.Key));
                        index.Remove(Path.GetFileName(group.Key));
                        SaveIndex(root, index);
                    }
                    else
                        RewritePack(root, group.Key, keep);
                }
            }
        }
    }

    private static string ExportPath(StoredBatteryLog row) =>
        string.Join(
            "/",
            new[] { DeviceKey(row.DeviceId), row.Kind, row.Source, row.Name }.Where(part =>
                !string.IsNullOrEmpty(part)
            )
        );

    private static void ExportRows(
        IReadOnlyList<StoredBatteryLog> rows,
        Action<string, byte[]> write
    )
    {
        lock (Gate)
        {
            var unique = rows.DistinctBy(ExportPath, StringComparer.OrdinalIgnoreCase);
            VisitRows(
                ResolveRows(unique),
                (row, bytes) =>
                {
                    var path = ExportPath(row);
                    LogParts(path[(path.IndexOf('/') + 1)..]);
                    write(path, bytes);
                }
            );
        }
    }

    public static void Export(IReadOnlyList<StoredBatteryLog> rows, string directory) =>
        ExportRows(
            rows,
            (relative, bytes) =>
                WriteAtomic(
                    Path.Combine(directory, relative),
                    output => output.Write(bytes),
                    overwrite: false
                )
        );

    public static void ExportToZip(IReadOnlyList<StoredBatteryLog> rows, string zipPath) =>
        WriteAtomic(
            zipPath,
            output =>
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                ExportRows(
                    rows,
                    (relative, bytes) =>
                    {
                        using var entry = zip.CreateEntry(relative, CompressionLevel.Optimal)
                            .Open();
                        entry.Write(bytes);
                    }
                );
            }
        );

    private static string QueueDestination(string root, StoredBatteryLog row) =>
        row.RelativePath.Contains('/')
            ? Path.Combine(root, row.RelativePath)
            : Path.Combine(root, "Host", row.Name);

    private static void QueueLog(string path, byte[] bytes, bool repair)
    {
        // 転送側が完成したファイルを検出する前に、再送種別を確定する。
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".force-resend", []);
        if (repair)
            File.WriteAllBytes(path + ".auto-repair", []);
        if (!File.Exists(path))
            WriteAtomic(path, output => output.Write(bytes), overwrite: false);
    }

    public static int Requeue(
        IReadOnlyList<StoredBatteryLog> rows,
        IReadOnlyList<PairedPhone> phones
    )
    {
        lock (Gate)
        {
            var copied = 0;
            foreach (var group in rows.Where(row => !row.Pending).GroupBy(row => row.DeviceId))
            {
                var phone = phones.FirstOrDefault(phone => phone.PhysicalDeviceId == group.Key);
                if (phone is null)
                    continue;
                var queue = TransferServer.QueuePath(phone);
                VisitRows(
                    ResolveRows(group.DistinctBy(row => row.Id)),
                    (row, bytes) =>
                    {
                        var destination = QueueDestination(queue, row);
                        if (File.Exists(destination))
                            return;
                        QueueLog(destination, bytes, false);
                        copied++;
                    }
                );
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
    public static int RequeueArchiveForDualCellRepairIfNeeded(
        PairedPhone phone,
        string version = "2"
    ) => RequeueArchiveForRepairIfNeeded(phone, version, dualCellOnly: true);

    // 10 などをセル1と誤認しないよう、値の直後が区切り文字か行末の場合だけ一致させる。
    [GeneratedRegex(@"""BatteryPackID""\s*:\s*1\s*(?:[,}\]]|$)")]
    private static partial Regex SecondBatteryPackRegex();

    private static bool HasSecondBatteryPack(IEnumerable<StoredBatteryLog> archive)
    {
        foreach (
            var row in archive
                .OrderByDescending(row => row.StoredAt)
                .ThenByDescending(row => row.Name, StringComparer.Ordinal)
                .Take(3)
        )
        {
            try
            {
                using var reader = new StreamReader(new MemoryStream(ReadRow(row)));
                while (reader.ReadLine() is { } line)
                    if (SecondBatteryPackRegex().IsMatch(line))
                        return true;
            }
            catch (IOException)
            {
                // 使用中のログは飛ばすが、4件目は判定に含めない。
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
            var archive = ArchiveRows(archivedRoot, phone.PhysicalDeviceId, phone.Name).ToArray();

            // 単セル端末にも0件の完了マーカーを保存し、次回以降は保管庫を走査しない。
            if (
                Directory.Exists(archivedRoot)
                && (
                    !dualCellOnly
                    || string.Equals(phone.Model, "iPhone19,4", StringComparison.Ordinal)
                    || HasSecondBatteryPack(archive)
                )
            )
            {
                VisitRows(
                    archive,
                    (row, bytes) =>
                    {
                        QueueLog(QueueDestination(queueRoot, row), bytes, true);
                        queued++;
                    }
                );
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

    public static (long CompressedBytes, long RawBytes, int Count) GetArchiveUsage()
    {
        lock (Gate)
        {
            var rows = List([]);
            return (DiskBytes(), rows.Sum(row => row.RawSize), rows.Count);
        }
    }

    private static long DiskBytes() =>
        !Directory.Exists(ArchiveRoot)
            ? 0
            : new DirectoryInfo(ArchiveRoot)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file =>
                    file.Name.EndsWith(".mlogpack", StringComparison.OrdinalIgnoreCase)
                    || file.Name.EndsWith(".ips.ca.synced", StringComparison.OrdinalIgnoreCase)
                    || file.Name.EndsWith(
                        ".ips.ca.synced" + BrotliSuffix,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .Sum(file => file.Length);

    private static void PruneLocked()
    {
        CleanCache();
        if (_settings.RetentionMonths > 0)
        {
            var cutoff = DateTime.UtcNow.AddMonths(-Math.Min(_settings.RetentionMonths, 60));
            Delete(List([]).Where(row => row.StoredAt < cutoff).ToArray());
        }
        if (_settings.LimitMB <= 0)
            return;
        var limit = (long)_settings.LimitMB * 1_000_000;
        var size = DiskBytes();
        if (size <= limit)
            return;
        // パック内の寄与率は推定せず、再圧縮後の実サイズを確認してから次を選ぶ。
        foreach (var row in List([]).OrderBy(row => row.StoredAt))
        {
            Delete(new[] { row });
            size = DiskBytes();
            if (size <= limit)
                break;
        }
    }
}
