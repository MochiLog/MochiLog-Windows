using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MochiLog_Windows.Services;

static partial class Program
{
    private static void CheckArchiveCompression()
    {
        var settings = BatteryLogStorage.Settings;
        Check(
            settings
                is {
                    KeepAfterDelivery: true,
                    CompressionEnabled: true,
                    LimitMB: 0,
                    RetentionMonths: 0
                },
            "新規保管庫の既定値が違います。"
        );
        using (var snapshot = JsonDocument.Parse(SupportSettingsSnapshot.Capture(1, 30, 54550)))
        {
            var data = snapshot.RootElement;
            Check(
                data.GetProperty("toggles")
                    .GetProperty("batteryArchiveCompressionEnabled")
                    .GetBoolean()
                    && data.GetProperty("limits").GetProperty("batteryArchiveLimitMB").GetInt32()
                        == 0
                    && data.GetProperty("limits")
                        .GetProperty("batteryArchiveRetentionMonths")
                        .GetInt32() == 0,
                "診断設定から圧縮または無制限の指定が欠落しました。"
            );
        }
        Directory.CreateDirectory(StateStore.Root);
        var settingsPath = Path.Combine(StateStore.Root, "battery-storage.json");
        File.WriteAllText(
            settingsPath,
            """{"KeepAfterDelivery":false,"LimitMB":777,"RetentionMonths":9}"""
        );
        Check(
            BatteryLogStorage.LoadSettings()
                is {
                    KeepAfterDelivery: false,
                    CompressionEnabled: true,
                    LimitMB: 777,
                    RetentionMonths: 9
                },
            "旧設定を読み込めません。"
        );
        BatteryLogStorage.UpdateSettings(true, 1, 80, false);
        BatteryLogStorage.UpdateSettings(true, 1, 80);
        Check(
            BatteryLogStorage.LoadSettings()
                is { CompressionEnabled: false, LimitMB: 100, RetentionMonths: 60 },
            "圧縮設定の維持または範囲補正に失敗しました。"
        );
        BatteryLogStorage.UpdateSettings(true, 0, 0, true);

        var phone = new PairedPhone
        {
            Name = "Archive",
            PhysicalDeviceId = Guid.NewGuid(),
            Model = "iPhone99,1",
        };
        var device = phone.PhysicalDeviceId;
        var root = Path.Combine(StateStore.Root, "BatteryLogArchive", Upper(device));
        var queue = TransferServer.QueuePath(phone);
        const string first = "Host/Analytics-2026-01-01-090000.ips.ca.synced";
        const string second = "Host/Analytics-2026-01-02-090000.ips.ca.synced";
        const string third = "Host/Analytics-2026-01-03-090000.ips.ca.synced";
        const string watch = "Watch/ProxiedDevice-ab12/Analytics-2026-01-01-090000.ips.ca.synced";
        const string february = "Host/Analytics-2026-02-01-090000.ips.ca.synced";
        static string Token(string relative) => relative.Replace("/", "::");
        static byte[] Body(int seed)
        {
            var random = new byte[8192];
            new Random(seed).NextBytes(random);
            return Encoding.UTF8.GetBytes(
                "{\"BatteryPackID\":1}\n"
                    + string.Concat(Enumerable.Repeat(Convert.ToBase64String(random) + "\n", 12))
            );
        }
        var originals = new Dictionary<string, byte[]>
        {
            [first] = Body(1),
            [second] = Body(2),
            [third] = Body(3),
            [watch] = Body(4),
            [february] = Body(5),
        };

        void Save(string relative)
        {
            var file = Path.Combine(queue, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, originals[relative]);
            BatteryLogStorage.ArchiveAcknowledged(file, phone);
            Check(!File.Exists(file), "ACK 後もキューに原本が残りました。");
        }
        void Verify(string relative, byte[]? bytes) =>
            Check(
                bytes is not null
                    && SHA256.HashData(bytes).SequenceEqual(SHA256.HashData(originals[relative])),
                "原本の SHA-256 不一致 " + relative
            );

        void CheckSharing(string relative)
        {
            var target = new PairedPhone { PhysicalDeviceId = Guid.NewGuid() };
            PairedPhone[] phones = [phone, target];
            var sharing = new CloudLogSharing();
            var now = DateTimeOffset.UtcNow;
            var scope = new string('b', 64);
            foreach (var peer in phones)
                sharing.Update(peer.PhysicalDeviceId, scope, now);
            var next =
                sharing.Next(target.PhysicalDeviceId, phones, now)
                ?? throw new Exception("共有候補なし");
            var path = sharing.Resolve(next.Token, target.PhysicalDeviceId, phones, now);
            Check(
                path == next.File
                    && Path.GetFileName(path) == Path.GetFileName(relative)
                    && path.Contains("SharedLogCache"),
                "共有キャッシュの解決に失敗しました。"
            );
            Verify(relative, File.ReadAllBytes(next.File));
            sharing.Acknowledge(next.Token, next.File, target.PhysicalDeviceId);
            var ledger = File.ReadAllText(
                Path.Combine(StateStore.Root, $"cloud-delivered-{target.PhysicalDeviceId:D}.json")
            );
            Check(
                ledger.Contains(Hex(SHA256.HashData(originals[relative])))
                    && sharing.Next(target.PhysicalDeviceId, phones, now) is null,
                "共有 ACK の原本照合に失敗しました。"
            );
            File.SetLastWriteTimeUtc(next.File, DateTime.UtcNow.AddDays(-2));
            BatteryLogStorage.Prune();
            Check(!File.Exists(next.File), "古い共有キャッシュが残っています。");
        }

        void CheckResend(StoredBatteryLog log, string version)
        {
            var path = Path.Combine(queue, first);
            Check(
                BatteryLogStorage.Requeue([log], [phone]) == 1
                    && File.Exists(path + ".force-resend"),
                "再送されませんでした。"
            );
            Verify(first, File.ReadAllBytes(path));
            BatteryLogStorage.ArchiveAcknowledged(path, phone);
            Check(
                BatteryLogStorage.RequeueArchiveForDualCellRepairIfNeeded(phone, version) == 1
                    && File.Exists(path + ".auto-repair"),
                "セル1が検出されませんでした。"
            );
            Verify(first, File.ReadAllBytes(path));
            BatteryLogStorage.ArchiveAcknowledged(path, phone);
            Check(
                BatteryLogStorage.RequeueArchiveForRepairIfNeeded(phone, version + "-all") == 1,
                "全件修復に失敗しました。"
            );
            Verify(first, File.ReadAllBytes(path));
            BatteryLogStorage.ArchiveAcknowledged(path, phone);
        }

        Save(first);
        var single = BatteryLogStorage.List(phone).Single();
        Check(
            single.IsCompressed
                && single.PackFileName is null
                && single.Path.EndsWith(".mlog.br")
                && single.Size < single.RawSize
                && single.RawSize == originals[first].Length
                && single.LogDay == "2026-01-01",
            "単体 Brotli のメタデータが不正です。"
        );
        Verify(first, BatteryLogStorage.ReadRawBytes(single));
        CheckSharing(first);
        CheckResend(single, "single");
        BatteryLogStorage.CompactArchives();
        var packed = BatteryLogStorage.List(phone).Single();
        Check(
            packed.PackFileName is not null && !File.Exists(single.Path),
            "パック置換に失敗しました。"
        );
        Verify(first, BatteryLogStorage.ReadRawBytes(single));
        CheckSharing(first);
        CheckResend(packed, "packed");

        var index = Path.Combine(root, "archive-index.json");
        var oldIndex = File.ReadAllBytes(index);
        var legacy = Path.GetFullPath(Path.Combine(root, second));
        File.WriteAllBytes(legacy, originals[second]);
        File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddYears(-4));
        Verify(second, BatteryLogStorage.ReadArchivedBytes(device, Token(second)));
        Check(
            BatteryLogStorage.MaterializeArchivedFile(device, Token(second)) == legacy,
            "旧形式のパスが変化しました。"
        );
        Save(third);
        Save(watch);
        BatteryLogStorage.UpdateSettings(true, 0, 0, false);
        Save(february);
        BatteryLogStorage.CompactArchives();
        Check(
            File.Exists(legacy) && File.Exists(Path.Combine(root, february)),
            "圧縮オフが反映されませんでした。"
        );
        BatteryLogStorage.UpdateSettings(true, 0, 0, true);
        BatteryLogStorage.CompactArchives();
        var rows = BatteryLogStorage.List(phone);
        Check(
            rows.Count == 5
                && rows.All(row => row.IsCompressed)
                && rows.Select(row => row.PackFileName).Distinct().Count() == 3
                && rows.Single(row => row.RelativePath == watch).Source == "ProxiedDevice-ab12",
            "月別・種類別のパック分割が不正です。"
        );
        var usage = BatteryLogStorage.GetArchiveUsage();
        Check(
            usage.Count == 5
                && usage.RawBytes == originals.Values.Sum(value => value.Length)
                && usage.CompressedBytes < usage.RawBytes
                && usage.CompressedBytes == rows.Sum(row => row.Size)
                && usage.CompressedBytes
                    == Directory
                        .GetFiles(Path.Combine(root, "Packs"), "*.mlogpack")
                        .Sum(path => new FileInfo(path).Length),
            "保管容量が実サイズと異なります。"
        );
        using (var input = File.OpenRead(packed.Path))
        using (var decoder = new BrotliStream(input, CompressionMode.Decompress))
        using (var reader = new BinaryReader(decoder))
        {
            Check(
                reader.ReadBytes(8).SequenceEqual("MLOGPKB1"u8.ToArray())
                    && reader.ReadUInt32() == 3,
                "パックヘッダー不一致"
            );
            for (var i = 0; i < 3; i++)
            {
                var relative = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16()));
                Verify(relative, reader.ReadBytes(checked((int)reader.ReadUInt32())));
            }
            Check(decoder.ReadByte() == -1, "末尾データが不正です。");
        }
        // 原子的置換後に停止し、古い索引と移行前のファイルが両方残った状態を再現する。
        File.WriteAllBytes(index, oldIndex);
        File.WriteAllBytes(legacy, originals[second]);
        File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddYears(-4));
        Check(BatteryLogStorage.List(phone).Count == 5, "復旧時に二重計上または欠落しました。");
        BatteryLogStorage.CompactArchives();
        Check(!File.Exists(legacy), "移行元の掃除に失敗しました。");
        BatteryLogStorage.Prune();
        Check(BatteryLogStorage.List(phone).Count == 5, "無制限で剪定されました。");
        var export = Path.Combine(StateStore.Root, "archive-export");
        var zipPath = export + ".zip";
        BatteryLogStorage.Export(rows, export);
        BatteryLogStorage.ExportToZip(rows, zipPath);
        using (var zip = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read))
        {
            Check(zip.Entries.Count == rows.Count, "ZIP 件数不一致");
            foreach (var row in rows)
            {
                var name = Upper(device) + "/" + row.RelativePath;
                Verify(row.RelativePath, File.ReadAllBytes(Path.Combine(export, name)));
                using var entry = zip.GetEntry(name)!.Open();
                using var output = new MemoryStream();
                entry.CopyTo(output);
                Verify(row.RelativePath, output.ToArray());
            }
        }
        BatteryLogStorage.Delete([rows.Single(row => row.RelativePath == third)]);
        Check(
            BatteryLogStorage.GetArchiveUsage().CompressedBytes < usage.CompressedBytes
                && BatteryLogStorage.ReadArchivedBytes(device, Token(third)) is null,
            "1件の削除で容量が減少しませんでした。"
        );
        foreach (var key in originals.Keys.Where(key => key != third))
            Verify(key, BatteryLogStorage.ReadArchivedBytes(device, Token(key)));
        BatteryLogStorage.UpdateSettings(true, 0, 1);
        Check(
            BatteryLogStorage.ReadArchivedBytes(device, Token(second)) is null,
            "古いパック内ログが残りました。"
        );
        Verify(first, BatteryLogStorage.ReadArchivedBytes(device, Token(first)));
        BatteryLogStorage.UpdateSettings(true, 0, 0);
        var old = BatteryLogStorage.List(phone).Last();
        var filler = Path.Combine(root, "Host", "Analytics-2026-03-01-000000.ips.ca.synced");
        var before = BatteryLogStorage.GetArchiveUsage();
        using (var sparse = File.Create(filler))
            sparse.SetLength(100_000_000 - before.CompressedBytes + 1);
        BatteryLogStorage.Prune();
        Check(
            BatteryLogStorage.GetArchiveUsage().CompressedBytes == 100_000_001,
            "容量無制限が無効です。"
        );
        BatteryLogStorage.UpdateSettings(true, 100, 0);
        Check(
            BatteryLogStorage.GetArchiveUsage().Count == before.Count
                && BatteryLogStorage.GetArchiveUsage().CompressedBytes <= 100_000_000
                && BatteryLogStorage.ReadArchivedBytes(device, Token(old.RelativePath)) is null
                && File.Exists(filler),
            "実サイズ順の容量制限で最古のログが剪定されませんでした。"
        );
        BatteryLogStorage.Delete(BatteryLogStorage.List(phone));
        Check(
            BatteryLogStorage.GetArchiveUsage() == (0, 0, 0)
                && !Directory.EnumerateFiles(Path.Combine(root, "Packs"), "*.mlogpack").Any(),
            "空パックが残りました。"
        );
        BatteryLogStorage.UpdateSettings(true, 0, 0, true);
        // 単体の圧縮後サイズが小さくても、転送制限は原本に対して適用する。
        var singlePath = Path.Combine(root, first) + ".mlog.br";
        using (var output = File.Create(singlePath))
        using (var compressor = new BrotliStream(output, CompressionLevel.SmallestSize))
        {
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 64; i++)
                compressor.Write(block);
            compressor.WriteByte(1);
        }
        var recipient = new PairedPhone { PhysicalDeviceId = Guid.NewGuid() };
        var sharing = new CloudLogSharing();
        var now = DateTimeOffset.UtcNow;
        var scope = new string('d', 64);
        sharing.Update(device, scope, now);
        sharing.Update(recipient.PhysicalDeviceId, scope, now);
        Check(
            BatteryLogStorage.List(phone).Single().RawSize == 64 * 1024 * 1024 + 1
                && sharing.Next(recipient.PhysicalDeviceId, [phone, recipient], now) is null
                && sharing.Resolve(
                    $"Shared::{scope}::{device:D}::{Token(first)}",
                    recipient.PhysicalDeviceId,
                    [phone, recipient],
                    now
                )
                    is null,
            "原本が上限超過のログを共有しました。"
        );
        BatteryLogStorage.Delete(BatteryLogStorage.List(phone));

        // 不完全な一時パックは公開せず、索引が読めなくてもパックを再走査する。
        var orphan = Path.Combine(root, "Packs", $".mlog-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(orphan, "incomplete");
        Save(first);
        // 索引の置換だけを実際に失敗させ、移行元が先に消えないことを確認する。
        File.Delete(index);
        Directory.CreateDirectory(index);
        try
        {
            BatteryLogStorage.CompactArchives();
            throw new Exception("索引の置換失敗が検出されませんでした。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Check(
                File.Exists(singlePath) && File.Exists(packed.Path),
                "索引更新前に移行元が失われました。"
            );
        }
        finally
        {
            Directory.Delete(index);
        }
        Check(BatteryLogStorage.List(phone).Count == 1, "復旧時に重複しました。");
        BatteryLogStorage.CompactArchives();
        Check(!File.Exists(singlePath), "復旧後の単体ファイルが残りました。");
        File.WriteAllText(index, "{");
        Verify(first, BatteryLogStorage.ReadArchivedBytes(device, Token(first)));
        Check(!File.Exists(orphan), "一時パックの掃除に失敗しました。");
        Save(second);
        File.WriteAllBytes(Path.Combine(root, third), originals[third]);
        Check(
            BatteryLogStorage.Requeue(
                [BatteryLogStorage.List(phone).Single(row => row.RelativePath == second)],
                [phone]
            ) == 1,
            "単体ファイルの再送失敗"
        );
        BatteryLogStorage.Delete(BatteryLogStorage.List(phone));
        var pending = BatteryLogStorage.List(phone).Single();
        Check(pending.Pending, "3形式の一括削除が転送待ちに干渉しました。");
        Verify(second, File.ReadAllBytes(pending.Path));
        BatteryLogStorage.ArchiveAcknowledged(pending.Path, phone);
        BatteryLogStorage.Delete(BatteryLogStorage.List(phone));
        Check(
            BatteryLogStorage.ReadArchivedBytes(device, "Host::..::" + Path.GetFileName(first))
                is null,
            "不正な保管庫トークンが解決されました。"
        );
        Console.WriteLine(
            $"PASS: 単体・月別圧縮、索引復旧、共有、再送、ZIP、削除、剪定 ({usage.RawBytes} → {usage.CompressedBytes} bytes)"
        );
    }
}
