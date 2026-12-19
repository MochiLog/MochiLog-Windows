using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MochiLog_Windows.Services;

static partial class Program
{
    private static async Task CheckDualCellRepair()
    {
        const string singlePack = """{"BatteryPackID":0}""";
        const string secondPack = """{"BatteryPackID":1}""";
        static string LogName(int day) => $"Analytics-2026-12-{day:D2}-090000.ips.ca.synced";
        var state = new CompanionState();

        PairedPhone CreatePhone(string model, params string[] newestFirst)
        {
            var phone = new PairedPhone
            {
                Name = model,
                Model = model,
                PhysicalDeviceId = Guid.NewGuid(),
                Secret = RandomNumberGenerator.GetBytes(32),
                ConfirmedAt = DateTimeOffset.UtcNow,
            };
            state.Phones.Add(phone);
            var directory = Path.Combine(
                StateStore.Root,
                "BatteryLogArchive",
                Upper(phone.PhysicalDeviceId),
                "Host"
            );
            Directory.CreateDirectory(directory);
            var newest = DateTime.UtcNow;
            for (var index = 0; index < newestFirst.Length; index++)
            {
                var path = Path.Combine(directory, LogName(index + 1));
                File.WriteAllText(path, newestFirst[index]);
                File.SetLastWriteTimeUtc(path, newest.AddMinutes(-index));
            }
            return phone;
        }

        static string Marker(PairedPhone phone, int version = 2) =>
            Path.Combine(
                StateStore.Root,
                $"archive-repair-v{version}-{Upper(phone.PhysicalDeviceId)}.json"
            );

        static void CheckMarker(PairedPhone phone, int expected)
        {
            var path = Marker(phone);
            using var marker = JsonDocument.Parse(File.ReadAllBytes(path));
            Check(
                marker.RootElement.GetProperty("version").GetString() == "2"
                    && marker.RootElement.GetProperty("requeued").GetInt32() == expected
                    && !File.Exists(path + ".tmp"),
                $"{phone.Model} の修復完了マーカーが不正です。"
            );
        }

        var duo = CreatePhone("iPhone19,4", singlePack);
        var single = CreatePhone("iPhone17,1", singlePack);
        var unknown = CreatePhone("iPhone99,1", singlePack, singlePack, secondPack, singlePack);
        var outside = CreatePhone(
            "iPad99,2",
            singlePack,
            singlePack,
            """{"BatteryPackID":10}""",
            secondPack
        );
        var spaced = CreatePhone("iPhone99,3", """{"BatteryPackID": 1}""");
        var events = new ConcurrentQueue<string>();
        using var server = new TransferServer(state, 0);
        server.StatusChanged += events.Enqueue;
        server.Start();
        _serverPort = server.ListeningPort;

        async Task<JsonElement> Pull(
            PairedPhone phone,
            bool secure = true,
            bool reimportRepair = false,
            bool dualCellRepair = true,
            string? dailyAction = null
        )
        {
            var nonce = Guid.NewGuid();
            var identity = $"{Upper(state.HostId)}|{Upper(phone.PhysicalDeviceId)}|{Upper(nonce)}";
            var fields = new Dictionary<string, string>
            {
                ["version"] = "2",
                ["hostID"] = Upper(state.HostId),
                ["physicalDeviceID"] = Upper(phone.PhysicalDeviceId),
                ["nonce"] = Upper(nonce),
                ["ack"] = "",
                ["mac"] = Hex(Hmac(phone.Secret, $"v2|{identity}|")),
                ["offerVersion"] = "1",
                ["offerMAC"] = Hex(Hmac(phone.Secret, $"file-offer|v1|{identity}")),
            };
            if (reimportRepair)
                fields["reimportRepairVersion"] = "1";
            if (dualCellRepair)
                fields["dualCellRepairVersion"] = "1";
            if (dailyAction == "pause")
            {
                var until = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString();
                fields["dailyPauseUntil"] = until;
                fields["dailyPauseMAC"] = Hex(
                    Hmac(phone.Secret, $"daily-pause|v1|{identity}|{until}")
                );
            }
            if (dailyAction == "resume")
                fields["dailyResumeMAC"] = Hex(Hmac(phone.Secret, $"daily-resume|v1|{identity}"));
            var response = secure
                ? await ExchangeSecureAsync(state.HostId, phone, nonce, fields)
                : await ExchangeAsync(fields);
            var reply = Open(response, phone.Secret, state.HostId, phone.PhysicalDeviceId, nonce);
            Check(reply.Name.Length == 0, "事前照会でログ本体が送信されました。");
            var control = JsonSerializer.Deserialize<JsonElement>(reply.Content);
            Check(
                control.GetProperty("dualCellRepairVersion").GetString() == "1"
                    && control.GetProperty("reimportRepairVersion").GetString() == "1",
                "修復対応バージョンが応答に含まれていません。"
            );
            return control;
        }

        var queued = Path.Combine(TransferServer.QueuePath(duo), "Host", LogName(1));
        await Pull(duo, secure: false);
        Check(!File.Exists(Marker(duo)) && !File.Exists(queued), "旧通信で修復が開始されました。");
        await Pull(duo, reimportRepair: true, dualCellRepair: false);
        Check(
            File.Exists(Marker(duo, 1)) && !File.Exists(Marker(duo)) && File.Exists(queued),
            "v1 が v2 に干渉しました。"
        );
        BatteryLogStorage.ArchiveAcknowledged(queued, duo);

        var offer = await Pull(duo, reimportRepair: true);
        Check(
            offer.GetProperty("type").GetString() == "file-offer"
                && offer.GetProperty("force").GetString() == "true"
                && offer.GetProperty("repairMode").GetString() == "true"
                && File.ReadAllText(queued) == singlePack
                && File.Exists(queued + ".force-resend")
                && File.Exists(queued + ".auto-repair"),
            "v1 完了済みの iPhone Duo に修復用の強制再送が提示されませんでした。"
        );
        CheckMarker(duo, 1);
        BatteryLogStorage.ArchiveAcknowledged(queued, duo);
        var report = await Pull(duo);
        Check(
            !report.TryGetProperty("type", out _)
                && !File.Exists(queued)
                && BatteryLogStorage.RequeueArchiveForDualCellRepairIfNeeded(duo) == 0
                && events.Count(line => line.Contains("automatic dual-cell repair")) == 1,
            "再接続でログが再投入されたか、空応答の修復対応情報が欠けています。"
        );
        CheckMarker(duo, 1);

        // 完了マーカーを書き込めない場合も通常の応答を返し、次の接続で再試行する。
        var blocked = Marker(single) + ".tmp";
        Directory.CreateDirectory(blocked);
        await Pull(single);
        Check(
            !File.Exists(Marker(single)),
            "修復失敗時に通常の応答が失われたか、完了扱いになりました。"
        );
        foreach (var action in new[] { "pause", "resume" })
        {
            var ack = await Pull(single, dailyAction: action);
            Check(
                ack.GetProperty("type").GetString() == $"daily-{action}-ack"
                    && single.AutomaticPauseUntil.HasValue == (action == "pause")
                    && !File.Exists(Marker(single)),
                $"修復失敗時に日次処理が完了しませんでした（{action}）。"
            );
        }
        Directory.Delete(blocked);
        await Pull(single);
        CheckMarker(single, 0);
        // 判定後に保管庫の内容が変わっても、0件の完了マーカーを優先する。
        File.WriteAllText(BatteryLogStorage.List(single).Single().Path, secondPack);
        await Pull(single);
        CheckMarker(single, 0);
        Check(
            !Directory.Exists(TransferServer.QueuePath(single)),
            "単セル端末のログがコピーされました。"
        );

        // 最新のログが使用中でも4件目を判定対象に繰り上げない。
        var latest = BatteryLogStorage.List(outside).First().Path;
        using (File.Open(latest, FileMode.Open, FileAccess.Read, FileShare.None))
            await Pull(outside);
        CheckMarker(outside, 0);
        Check(
            !Directory.Exists(TransferServer.QueuePath(outside)),
            "4件目のログで再送が発生しました。"
        );
        foreach (var phone in new[] { unknown, spaced })
        {
            var expected = phone == unknown ? 4 : 1;
            var detected = await Pull(phone);
            CheckMarker(phone, expected);
            var pending = BatteryLogStorage.List(phone).Where(row => row.Pending).ToArray();
            Check(
                detected.GetProperty("repairMode").GetString() == "true"
                    && pending.Length == expected
                    && pending.All(row =>
                        File.Exists(row.Path + ".force-resend")
                        && File.Exists(row.Path + ".auto-repair")
                    ),
                "未知モデルの保管庫全体が修復用に再投入されませんでした。"
            );
            foreach (var row in pending)
                BatteryLogStorage.ArchiveAcknowledged(row.Path, phone);
        }
        foreach (var phone in state.Phones)
            BatteryLogStorage.Delete(BatteryLogStorage.List(phone));
        Console.WriteLine("PASS: dual-cell archive repair, version isolation and idempotence");
    }
}
