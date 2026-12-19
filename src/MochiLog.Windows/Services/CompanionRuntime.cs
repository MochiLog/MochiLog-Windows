using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public sealed class CompanionRuntime : IDisposable
{
    public static CompanionRuntime Shared { get; } = new();
    public CompanionState State { get; }
    public TransferServer Server { get; }
    public IReadOnlyList<ConnectedDevice> Available { get; private set; } = [];
    public string Status { get; private set; } = UiText.Get("win_searching");
    public string CollectionStatus { get; private set; } = "";
    public event Action? Changed;
    public event Action<PairedPhone>? PairingConfirmed;
    public ConcurrentDictionary<Guid, byte> LegacyPhoneIds { get; } = new();
    private readonly SemaphoreSlim _collection = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<string> _events = [];
    private readonly Dictionary<Guid, string> _lastAutomaticDecision = [];
    private readonly Dictionary<
        Guid,
        (string Error, DateTimeOffset First, int Count)
    > _automaticFailures = [];
    private static string EventsFile => Path.Combine(StateStore.Root, "support-events.json");
    private static string ArchiveRoot => Path.Combine(StateStore.Root, "DebugLogs");
    private static string RetentionFile =>
        Path.Combine(StateStore.Root, "debug-retention-days.txt");
    private static string MigrationFile => Path.Combine(StateStore.Root, "debug-archive-migrated");
    public ConcurrentDictionary<Guid, LiveBatterySnapshot> LiveBatterySnapshots { get; } = new();
    public ConcurrentDictionary<Guid, byte> LiveBatteryFailures { get; } = new();
    public ConcurrentDictionary<Guid, byte> LiveBatteryBusy { get; } = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _batteryInterest = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _batteryAttempt = new();
    private int _batteryViewers;
    private bool _started;
    private readonly DiagnosticSnapshotStore _diagnosticSnapshots = new(StateStore.Root);

    private CompanionRuntime()
    {
        Collector.Trace = Record;
        State = StateStore.Load();
        try
        {
            if (File.Exists(EventsFile) && new FileInfo(EventsFile).Length <= 4 * 1024 * 1024)
                _events.AddRange(
                    (
                        JsonSerializer.Deserialize<string[]>(File.ReadAllText(EventsFile)) ?? []
                    ).TakeLast(500)
                );
        }
        catch (IOException) { }
        catch (JsonException) { }
        MigrateLegacyEvents();
        Server = new TransferServer(State);
        Server.SupportReport = BuildTransferReport;
        Server.Audit = Record;
        Server.LiveBatteryRequested += (phone, manual) =>
        {
            _batteryInterest[phone.PhysicalDeviceId] = DateTimeOffset.UtcNow;
            _ = RefreshBatteryAsync(phone, manual);
        };
        Server.StatusChanged += message => Record(message);
        Server.PhoneConfirmed += phone =>
        {
            Record($"{phone.Name}: app pairing confirmed");
            PairingConfirmed?.Invoke(phone);
            _ = CollectAsync(phone, trigger: "app pairing confirmed");
        };
        Server.PhoneAddressChanged += phone =>
        {
            Record($"{phone.Name}: authenticated network address updated");
            _ = CollectAsync(phone, trigger: "authenticated address changed");
        };
        Server.LegacyPhoneDetected += phone =>
        {
            if (LegacyPhoneIds.TryAdd(phone.PhysicalDeviceId, 0))
            {
                Record(
                    $"{phone.Name}: previous mobile transfer protocol; update MochiLog in TestFlight or App Store"
                );
                Changed?.Invoke();
            }
        };
        Server.SecurePhoneDetected += phone =>
        {
            if (LegacyPhoneIds.TryRemove(phone.PhysicalDeviceId, out _))
                Changed?.Invoke();
        };
        Server.PairingRevoked += physicalDeviceId =>
        {
            LegacyPhoneIds.TryRemove(physicalDeviceId, out _);
            Record("MochiLog app pairing removed for one device");
            Changed?.Invoke();
        };
    }

    public void Start()
    {
        if (_started)
            return;
        _started = true;
        _ = Task.Run(() =>
        {
            try
            {
                BatteryLogStorage.CompactArchives();
            }
            catch (Exception error)
            {
                Record("Battery log archive compression failed: " + error.Message);
            }
            try
            {
                BatteryLogStorage.Prune();
            }
            catch (Exception error)
            {
                Record("Battery log archive cleanup failed: " + error.Message);
            }
        });
        try
        {
            Server.Start();
        }
        catch (Exception error)
        {
            Record("Transfer server could not start: " + error.Message);
        }
        _ = PeriodicCollectionAsync(_lifetime.Token);
        _ = PeriodicBatteryAsync(_lifetime.Token);
        _ = Task.Run(() => PeriodicDiagnosticsAsync(_lifetime.Token));
        _ = RefreshAsync();
    }

    public NativeDiagnostics.Snapshot DiagnosticSnapshot()
    {
        (PairedPhone Phone, CollectionResult? Collection)[] sources;
        lock (State)
        {
            sources = State
                .Phones.Take(NativeDiagnostics.MaxDevices + 1)
                .Select(phone =>
                {
                    State.LastCollections.TryGetValue(
                        phone.PhysicalDeviceId.ToString("D").ToUpperInvariant(),
                        out var last
                    );
                    return (
                        new PairedPhone
                        {
                            PhysicalDeviceId = phone.PhysicalDeviceId,
                            Name = phone.Name,
                            Model = phone.Model,
                            ConfirmedAt = phone.ConfirmedAt,
                            AutomaticPauseUntil = phone.AutomaticPauseUntil,
                            ManualAddress = phone.ManualAddress,
                            LastKnownAddress = phone.LastKnownAddress,
                        },
                        last
                    );
                })
                .ToArray();
        }
        var devices = sources
            .Select(source =>
            {
                var phone = source.Phone;
                var last = source.Collection;
                return new NativeDiagnostics.Device(
                    phone.PhysicalDeviceId,
                    phone.Name,
                    phone.Model,
                    phone.ConfirmedAt is not null,
                    phone.AutomaticPauseUntil,
                    DiagnosticRoutes.Describe(phone),
                    last is null
                        ? null
                        : new(
                            last.Saved,
                            last.Skipped,
                            last.Failed,
                            last.Deferred,
                            last.RetryHeld,
                            last.AcquisitionComplete,
                            last.LastError,
                            last.ListingFailures
                        )
                );
            })
            .ToArray();
        string[] events;
        lock (_events)
            events = _events.ToArray();
        return NativeDiagnostics.Capture(
            typeof(CompanionRuntime).Assembly.GetName().Version?.ToString() ?? "unknown",
            Status,
            CollectionStatus,
            devices,
            events
        );
    }

    private async Task PeriodicDiagnosticsAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var sample = 0;
        try
        {
            do
            {
                try
                {
                    var snapshot = DiagnosticSnapshot();
                    _diagnosticSnapshots.Save(snapshot, DebugRetentionDays);
                    if (sample++ % 5 == 0)
                    {
                        var memory = snapshot.Resources;
                        Record(
                            $"Resource snapshot: pid={memory.ProcessId}, privateBytes={memory.PrivateBytes}, workingSetBytes={memory.WorkingSetBytes}, managedBytes={memory.ManagedBytes}, nativeDiagnosticSchema={snapshot.Schema}"
                        );
                    }
                }
                catch (Exception error)
                    when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    Record("Native diagnostic snapshot failed: " + error.Message);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
    }

    public void WatchBattery(bool visible)
    {
        Interlocked.Exchange(ref _batteryViewers, visible ? 1 : 0);
        if (visible)
            _ = RefreshAllBatteryAsync();
    }

    public async Task RefreshAllBatteryAsync()
    {
        PairedPhone[] phones;
        lock (State)
        {
            phones = State.Phones.ToArray();
        }
        await Task.WhenAll(phones.Select(phone => RefreshBatteryAsync(phone, true)));
    }

    public async Task SendBatteryNowAsync()
    {
        await RefreshAllBatteryAsync();
        Server.AnnounceQueuedFiles();
    }

    public async Task RefreshBatteryAsync(PairedPhone phone, bool manual = false)
    {
        var id = phone.PhysicalDeviceId;
        if (
            !manual
            && _batteryAttempt.TryGetValue(id, out var previous)
            && DateTimeOffset.UtcNow - previous
                < TimeSpan.FromSeconds(LiveBatteryFailures.ContainsKey(id) ? 60 : 15)
        )
            return;
        if (!LiveBatteryBusy.TryAdd(id, 0))
            return;
        var started = System.Diagnostics.Stopwatch.StartNew();
        Record(
            $"Battery snapshot started; device={id:D}, trigger={(manual ? "manual" : "automatic")}, independentOfLogCollection=true"
        );
        try
        {
            lock (State)
            {
                if (!State.Phones.Contains(phone))
                    return;
            }
            _batteryAttempt[id] = DateTimeOffset.UtcNow;
            Changed?.Invoke();
            try
            {
                var snapshot = await Task.Run(() =>
                    Collector.CurrentBatteryAsync(phone, _lifetime.Token)
                );
                lock (State)
                {
                    if (!State.Phones.Contains(phone))
                    {
                        Server.LiveBattery.Remove(id);
                        return;
                    }
                }
                LiveBatterySnapshots[id] = snapshot;
                LiveBatteryFailures.TryRemove(id, out _);
                Server.LiveBattery.Set(id, snapshot);
            }
            catch (Exception error)
            {
                Record($"Battery snapshot failed; device={id:D}, error={error.Message}");
                LiveBatteryFailures[id] = 0;
                Server.LiveBattery.Set(id, null);
            }
        }
        finally
        {
            _batteryAttempt[id] = DateTimeOffset.UtcNow;
            LiveBatteryBusy.TryRemove(id, out _);
            Record(
                $"Battery snapshot finished; device={id:D}, elapsedMs={started.ElapsedMilliseconds}, failed={LiveBatteryFailures.ContainsKey(id)}"
            );
            Changed?.Invoke();
        }
    }

    private async Task PeriodicBatteryAsync(CancellationToken cancellation)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                PairedPhone[] phones;
                lock (State)
                {
                    phones = State.Phones.ToArray();
                }
                var interested = phones.Where(phone =>
                    Volatile.Read(ref _batteryViewers) > 0
                    || (_batteryInterest.TryGetValue(phone.PhysicalDeviceId, out var contact)
                        && DateTimeOffset.UtcNow - contact < TimeSpan.FromSeconds(45)));
                await Task.WhenAll(interested.Select(phone => RefreshBatteryAsync(phone)));
            }
        }
        catch (OperationCanceledException) { }
    }

    private ConnectedDevice? _recentUsbDevice;

    /// <summary>スレッド安全にペアリング済み端末配列のスナップショットを取得する。</summary>
    public PairedPhone[] GetPhonesSnapshot()
    {
        lock (State)
            return State.Phones.ToArray();
    }

    public async Task RefreshAsync()
    {
        try
        {
            Status = UiText.Get("win_searching");
            Changed?.Invoke();
            var phonesSnapshot = GetPhonesSnapshot();
            var found = await Task.Run(() => Collector.BrowseAsync(phonesSnapshot, _lifetime.Token));
            // USB 信頼直後の端末が無線探索に現れる前に RefreshAsync() で消されないよう保持する
            var recent = _recentUsbDevice;
            if (recent is not null)
            {
                if (found.Any(item => item.Udid == recent.Udid))
                    _recentUsbDevice = null;
                else
                    found = found.Append(recent).ToArray();
            }
            Available = found;
            Status =
                Available.Count == 0
                    ? UiText.Get("win_none_found")
                    : UiText.Format("win_devices_available", Available.Count);
        }
        catch (Exception error)
        {
            Status = "Device search: " + error.Message;
        }
        Record(Status);
    }

    public async Task<ConnectedDevice> PrepareUsbAsync(
        string? selectedUdid = null,
        Action<int, string>? progress = null
    )
    {
        Status = UiText.Get("win_usb_wait");
        Changed?.Invoke();
        try
        {
            var device = await Task.Run(() =>
                Collector.PrepareUsbPairingAsync(selectedUdid, progress, _lifetime.Token)
            );
            _recentUsbDevice = device;
            Available = Available.Where(item => item.Udid != device.Udid).Append(device).ToArray();
            Status = UiText.Format("win_usb_ready", device.Name);
            Record(Status);
            return device;
        }
        catch (Exception error)
        {
            Record("USB setup failed: " + error.Message);
            throw;
        }
    }

    public async Task VerifyWirelessAsync(ConnectedDevice device)
    {
        Status = UiText.Format("win_checking", device.Name);
        Changed?.Invoke();
        await Task.Run(() => Collector.VerifyWirelessAsync(device.Udid, _lifetime.Token));
        Status = UiText.Format("win_wireless_ready", device.Name);
        Available = Available.Where(item => item.Udid != device.Udid).Append(device).ToArray();
        Record(Status);
    }

    public PairingInvitation BeginPairing(ConnectedDevice device)
    {
        if (!Available.Any(item => item.Udid == device.Udid))
            throw new InvalidOperationException(UiText.Get("win_select_pair"));
        if (string.IsNullOrWhiteSpace(device.Model))
            throw new InvalidOperationException(UiText.Get("win_pair_trust_first"));
        var invitation = Server.BeginPairing(device);
        Record($"{device.Name}: pairing QR generated (expires after 3 minutes)");
        return invitation;
    }

    public void SetManualAddress(PairedPhone phone, string? address)
    {
        address = address?.Trim();
        if (
            !string.IsNullOrEmpty(address)
            && (
                !IPAddress.TryParse(address, out var parsed)
                || parsed.AddressFamily != AddressFamily.InterNetwork
                || IPAddress.IsLoopback(parsed)
                || parsed.Equals(IPAddress.Any)
            )
        )
            throw new ArgumentException("Enter a valid iPhone or iPad IPv4 address.");
        lock (State)
        {
            phone.ManualAddress = string.IsNullOrEmpty(address) ? null : address;
            StateStore.Save(State);
        }
        Record(
            $"{phone.Name}: manual device address {(phone.ManualAddress is null ? "cleared" : "set")}"
        );
        if (phone.ManualAddress is not null)
            _ = CollectAsync(phone, trigger: "manual device address set");
    }

    private void FinishAutomaticFailures(PairedPhone phone, string outcome)
    {
        if (
            !_automaticFailures.Remove(phone.PhysicalDeviceId, out var failure)
            || failure.Count <= 1
        )
            return;
        Record(
            $"{phone.Name}: automatic collection {outcome} after {failure.Count} attempts; "
                + $"first={failure.First.ToLocalTime():O}; last error={failure.Error}"
        );
    }

    private void RecordCollectionFailure(
        PairedPhone phone,
        string trigger,
        Exception error,
        bool manual
    )
    {
        var message = Collector.StableDiagnostic(error.Message);
        if (manual)
        {
            Record($"{phone.Name}: collection failed; trigger=manual request; error={message}");
            return;
        }
        if (
            _automaticFailures.TryGetValue(phone.PhysicalDeviceId, out var previous)
            && previous.Error == message
        )
        {
            var count = previous.Count + 1;
            _automaticFailures[phone.PhysicalDeviceId] = (previous.Error, previous.First, count);
            if (count % 12 == 0)
                Record(
                    $"{phone.Name}: automatic collection still waiting; trigger={trigger}; "
                        + $"attempts={count}; first={previous.First.ToLocalTime():O}; error={message}"
                );
        }
        else
        {
            FinishAutomaticFailures(phone, "failure changed");
            _automaticFailures[phone.PhysicalDeviceId] = (message, DateTimeOffset.Now, 1);
            Record($"{phone.Name}: collection failed; trigger={trigger}; error={message}");
        }
    }

    public async Task CollectAsync(
        PairedPhone? selected = null,
        bool manual = false,
        string trigger = "5-minute timer"
    )
    {
        if (!await _collection.WaitAsync(0))
        {
            Record($"Collection trigger skipped: {trigger}; another collection is in progress");
            return;
        }
        try
        {
            PairedPhone[] phones;
            lock (State)
            {
                phones =
                    selected is null ? State.Phones.ToArray()
                    : State.Phones.Contains(selected) ? [selected]
                    : [];
            }
            var now = DateTimeOffset.UtcNow;
            var collectionOpen = now.ToOffset(TimeSpan.FromHours(9)).Hour >= 9;
            foreach (var phone in phones)
            {
                if (!manual)
                {
                    var japanNow = now.ToOffset(TimeSpan.FromHours(9));
                    var nextWindow = new DateTimeOffset(
                        japanNow.Date.AddHours(9).AddDays(japanNow.Hour >= 9 ? 1 : 0),
                        TimeSpan.FromHours(9)
                    );
                    var resume = !collectionOpen ? nextWindow : phone.AutomaticPauseUntil;
                    var reason =
                        !collectionOpen ? "before the daily collection window"
                        : phone.AutomaticPauseUntil > now
                            ? "mobile app confirmed all required daily logs"
                        : null;
                    if (
                        reason is null
                        && BatteryLogStorage.HasRequiredDailyLogs(
                            phone,
                            japanNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        )
                    )
                    {
                        reason = "verified current-day host and known Watch logs are stored";
                        resume = nextWindow;
                    }
                    if (reason is not null)
                    {
                        FinishAutomaticFailures(phone, "paused");
                        var key = $"{reason}|{resume:O}";
                        if (
                            !_lastAutomaticDecision.TryGetValue(
                                phone.PhysicalDeviceId,
                                out var previous
                            )
                            || previous != key
                        )
                        {
                            Record(
                                $"{phone.Name}: automatic collection stopped; trigger={reason}; "
                                    + $"resume={resume?.ToLocalTime():O}"
                            );
                            _lastAutomaticDecision[phone.PhysicalDeviceId] = key;
                        }
                        continue;
                    }
                    if (_lastAutomaticDecision.Remove(phone.PhysicalDeviceId))
                        Record($"{phone.Name}: automatic collection resumed; trigger={trigger}");
                }
                var attempt = Guid.NewGuid();
                Record(
                    $"{phone.Name}: collection started; attempt={attempt:D}; trigger={(manual ? "manual request" : trigger)}"
                );
                var started = System.Diagnostics.Stopwatch.StartNew();
                CollectionStatus = UiText.Format("win_reading", phone.Name);
                Changed?.Invoke();
                try
                {
                    var result = await Task.Run(() =>
                        Collector.CollectAsync(
                            phone,
                            State,
                            (done, total) =>
                            {
                                CollectionStatus = UiText.Format(
                                    "win_progress",
                                    phone.Name,
                                    done,
                                    total
                                );
                                Changed?.Invoke();
                            },
                            _lifetime.Token
                        )
                    );
                    if (result.AcquisitionComplete)
                        FinishAutomaticFailures(phone, "recovered");
                    else if (result.Failed > 0 || result.ListingFailures > 0)
                        RecordCollectionFailure(
                            phone,
                            trigger,
                            new IOException(result.LastError ?? "Battery log download failed"),
                            manual
                        );
                    CollectionStatus = UiText.Format(
                        "win_collection_result",
                        phone.Name,
                        result.Saved,
                        result.Skipped,
                        result.Failed
                    );
                    if (result.LastError is not null)
                        CollectionStatus += " " + result.LastError;
                    if (result.RetryHeld + result.Deferred > 0)
                        CollectionStatus +=
                            " "
                            + UiText.Format(
                                "win_collection_retry_wait",
                                result.RetryHeld + result.Deferred
                            );
                    StateStore.SaveCollection(State, phone.PhysicalDeviceId, result);
                    Record(CollectionStatus);
                    Record(
                        $"{phone.Name}: collection finished; attempt={attempt:D}; saved={result.Saved}, "
                            + $"excluded={result.Skipped}, deferred={result.Deferred}, failed={result.Failed}, retryHeld={result.RetryHeld}, listingFailures={result.ListingFailures}, acquisitionComplete={result.AcquisitionComplete}, elapsedMs={started.ElapsedMilliseconds}"
                    );
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    Record(
                        $"{phone.Name}: collection cancelled during app shutdown; attempt={attempt:D}"
                    );
                    break;
                }
                catch (Exception error)
                {
                    Record(
                        $"{phone.Name}: collection attempt ended; attempt={attempt:D}; result=failed; elapsedMs={started.ElapsedMilliseconds}"
                    );
                    CollectionStatus =
                        UiText.Format("win_collection_result", phone.Name, 0, 0, 1)
                        + " "
                        + error.Message;
                    try
                    {
                        StateStore.SaveCollection(
                            State,
                            phone.PhysicalDeviceId,
                            new CollectionResult(0, 0, 1, error.Message)
                        );
                    }
                    catch (Exception storageError)
                    {
                        Record(
                            "Collection failure diagnostics could not be saved: "
                                + storageError.Message
                        );
                    }
                    Changed?.Invoke();
                    RecordCollectionFailure(phone, trigger, error, manual);
                }
            }
        }
        finally
        {
            _collection.Release();
        }
    }

    public void Unpair(PairedPhone phone)
    {
        Server.Revoke(phone);
        Record($"{phone.Name}: MochiLog pairing removed; OS trust and saved logs retained");
        Changed?.Invoke();
    }

    private async Task PeriodicCollectionAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                await CollectAsync(trigger: "5-minute timer");
        }
        catch (OperationCanceledException) { }
    }

    public string DebugLog
    {
        get
        {
            lock (_events)
                return CrashDiagnostics.SummaryText
                    + Environment.NewLine
                    + string.Join(Environment.NewLine, _events);
        }
    }

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
    };
    private int? _cachedRetentionDays;
    private DateOnly? _lastPrunedDate;

    public int DebugRetentionDays
    {
        get
        {
            lock (_events)
            {
                if (_cachedRetentionDays is { } cached)
                    return cached;
                var resolved = int.TryParse(ReadRetention(), out var value)
                    ? Math.Clamp(value, 7, 365)
                    : 30;
                _cachedRetentionDays = resolved;
                return resolved;
            }
        }
        set
        {
            var clamped = Math.Clamp(value, 7, 365);
            lock (_events)
            {
                Directory.CreateDirectory(StateStore.Root);
                File.WriteAllText(RetentionFile, clamped.ToString(CultureInfo.InvariantCulture));
                _cachedRetentionDays = clamped;
                _lastPrunedDate = null;
                PruneArchive();
                DebugArchiveSync.PruneAllRemote(clamped);
                DebugArchiveSync.RefreshAllSnapshots();
                _diagnosticSnapshots.Prune(clamped);
            }
            Changed?.Invoke();
        }
    }

    private static string? ReadRetention()
    {
        try
        {
            return File.ReadAllText(RetentionFile);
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

    public IReadOnlyList<string> DebugLogDays
    {
        get
        {
            lock (_events)
                return StoredDays();
        }
    }

    public string DebugLogForDay(string? day)
    {
        if (
            day is null
            || !DateOnly.TryParseExact(
                day,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _
            )
        )
            return "";
        lock (_events)
        {
            try
            {
                return File.ReadAllText(Path.Combine(ArchiveRoot, day + ".log"));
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
    }

    public void DeleteDebugLogs()
    {
        DebugArchiveSync.RefreshAllSnapshots();
        lock (_events)
        {
            foreach (var day in StoredDays())
                DiagnosticLogArchive.RemoveDay(day, ArchiveRoot);
            _events.Clear();
            if (File.Exists(EventsFile))
            {
                try
                {
                    File.Delete(EventsFile);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            // iPhone 側から同期された日別デバッグログおよび直前クラッシュ記録もあわせて削除する
            var phoneLogsDir = Path.Combine(StateStore.Root, "PhoneDebugLogs");
            if (Directory.Exists(phoneLogsDir))
            {
                try
                {
                    Directory.Delete(phoneLogsDir, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var lastCrashFile = Path.Combine(StateStore.Root, "last-crash.json");
            if (File.Exists(lastCrashFile))
            {
                try
                {
                    File.Delete(lastCrashFile);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            File.WriteAllText(MigrationFile, "1");
            _diagnosticSnapshots.Clear();
        }
        lock (State)
        {
            if (State.PhoneDiagnostics.Count > 0)
            {
                State.PhoneDiagnostics.Clear();
                StateStore.Save(State);
            }
        }
        Changed?.Invoke();
    }

    private static string[] StoredDays() =>
        Directory.Exists(ArchiveRoot)
            ? Directory
                .EnumerateFiles(ArchiveRoot, "*.log")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Where(day =>
                    DateOnly.TryParseExact(
                        day,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out _
                    )
                )
                .OrderByDescending(day => day)
                .ToArray()
            : [];

    private static void AppendArchive(string eventText, bool legacy = false) =>
        DiagnosticLogArchive.Append(eventText, ArchiveRoot, legacy: legacy);

    private void MigrateLegacyEvents()
    {
        if (File.Exists(MigrationFile))
            return;
        try
        {
            Directory.CreateDirectory(StateStore.Root);
            foreach (var item in _events)
                AppendArchive(item, legacy: true);
            File.WriteAllText(MigrationFile, "1");
            PruneArchive();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* Retry on the next launch. */
        }
    }

    private void PruneArchive()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (_lastPrunedDate == today)
            return;
        var cutoff = today
            .AddDays(1 - DebugRetentionDays)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var day in StoredDays().Where(day => string.CompareOrdinal(day, cutoff) < 0))
            DiagnosticLogArchive.RemoveDay(day, ArchiveRoot);
        DebugArchiveSync.PruneAllRemote(DebugRetentionDays);
        _lastPrunedDate = today;
    }

    public string PhoneDiagnosticsText(PairedPhone? phone)
    {
        if (
            phone is not null
            && DebugArchiveSync.PhoneDays(phone.PhysicalDeviceId).FirstOrDefault() is { } latest
        )
            return DebugArchiveSync.PhoneText(phone.PhysicalDeviceId, latest);
        byte[]? report;
        lock (State)
        {
            if (
                phone is null
                || !State.PhoneDiagnostics.TryGetValue(
                    phone.PhysicalDeviceId.ToString("D").ToUpperInvariant(),
                    out report
                )
            )
                return UiText.Get("win_no_phone_report");
        }
        try
        {
            using var parsed = JsonDocument.Parse(report);
            return
                parsed.RootElement.TryGetProperty("recentEvents", out var events)
                && events.ValueKind == JsonValueKind.Array
                ? string.Join(
                    Environment.NewLine,
                    events.EnumerateArray().Select(e => e.GetString())
                )
                : UiText.Get("win_no_phone_report");
        }
        catch (JsonException)
        {
            return UiText.Get("win_no_phone_report");
        }
    }

    public IReadOnlyList<string> PhoneDebugDays(PairedPhone? phone) =>
        phone is null ? [] : DebugArchiveSync.PhoneDays(phone.PhysicalDeviceId);

    public string PhoneDebugForDay(PairedPhone? phone, string? day) =>
        phone is null || day is null ? "" : DebugArchiveSync.PhoneText(phone.PhysicalDeviceId, day);

    private byte[] BuildTransferReport(PairedPhone phone)
    {
        byte[]? phoneReport;
        lock (State)
            State.PhoneDiagnostics.TryGetValue(
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant(),
                out phoneReport
            );
        List<string> events;
        lock (_events)
            events = _events.TakeLast(30).ToList();
        var report = new Dictionary<string, object?>
        {
            ["schema"] = 1,
            ["platform"] = "Windows",
            ["generatedAt"] = DateTimeOffset.Now,
            ["deviceName"] = phone.Name,
            ["osVersion"] = Environment.OSVersion.VersionString,
            ["diagnosticLogFormatVersion"] = DiagnosticLogArchive.FormatVersion,
            ["archiveManifest"] = DebugArchiveSync.LocalManifest(phone.PhysicalDeviceId),
            ["recentEvents"] = events,
        };
        using var settings = JsonDocument.Parse(SettingsSnapshot());
        report["settingsSnapshot"] = settings.RootElement;
        try
        {
            if (
                DebugArchiveSync.RequestPhoneChunk(phoneReport, phone.PhysicalDeviceId) is
                { } request
            )
                report["archiveRequest"] = request;
            if (DebugArchiveSync.ComputerChunk(phoneReport) is { } chunk)
                report["archiveChunk"] = chunk;
        }
        catch (Exception error)
            when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Record("Debug archive report: " + error.Message);
        }
        while (true)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(report);
            if (data.Length <= 16_384)
                return data;
            if (events.Count > 0)
            {
                events.RemoveAt(0);
                continue;
            }
            if (
                report.TryGetValue("archiveChunk", out var value)
                && value is Dictionary<string, object> chunk
                && chunk.TryGetValue("data", out var encoded)
                && encoded is string text
                && Convert.FromBase64String(text) is { Length: > 128 } bytes
            )
            {
                chunk["data"] = Convert.ToBase64String(bytes.AsSpan(0, bytes.Length / 2));
                continue;
            }
            report.Remove("archiveChunk");
            report.Remove("settingsSnapshot");
            return JsonSerializer.SerializeToUtf8Bytes(report);
        }
    }

    public byte[] SettingsSnapshot()
    {
        int count;
        lock (State)
            count = State.Phones.Count;
        return SupportSettingsSnapshot.Capture(count, DebugRetentionDays, Server.ListeningPort);
    }

    public byte[] SupportDiagnosticsData(PairedPhone? phone)
    {
        var id = phone?.PhysicalDeviceId.ToString("D").ToUpperInvariant();
        var pending = phone is null
            ? 0
            : new[] { "Host", "Watch" }.Sum(kind =>
                Directory.Exists(Path.Combine(TransferServer.QueuePath(phone), kind))
                    ? Directory
                        .EnumerateFiles(
                            Path.Combine(TransferServer.QueuePath(phone), kind),
                            "Analytics-*.ips.ca.synced",
                            SearchOption.AllDirectories
                        )
                        .Count()
                    : 0
            );
        int delivered;
        CollectionResult? lastCollection;
        lock (State)
        {
            delivered = id is null ? 0 : State.Delivered.Count(token => token.StartsWith(id + "|"));
            lastCollection =
                id is not null && State.LastCollections.TryGetValue(id, out var last) ? last : null;
        }
        var snapshot = DiagnosticSnapshot();
        return JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schema = 1,
                platform = "Windows",
                generatedAt = DateTimeOffset.Now,
                appVersion = typeof(CompanionRuntime).Assembly.GetName().Version?.ToString(),
                osVersion = Environment.OSVersion.VersionString,
                deviceName = phone?.Name,
                deviceModel = phone?.Model,
                pairingConfirmed = phone?.ConfirmedAt is not null,
                pendingFiles = pending,
                deliveredFiles = delivered,
                lastCollection,
                lastCrash = CrashDiagnostics.Latest(),
                nativeDiagnostics = snapshot,
                recentEvents = snapshot.RecentEvents.TakeLast(40).ToArray(),
            },
            IndentedJsonOptions
        );
    }

    public byte[]? PhoneSupportDiagnosticsData(PairedPhone? phone)
    {
        if (phone is null)
            return null;
        lock (State)
        {
            return State.PhoneDiagnostics.TryGetValue(
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant(),
                out var report
            )
                ? report
                : null;
        }
    }

    public void RecordUiLifecycle(string message) => Record("UI memory: " + message);

    private void Record(string message)
    {
        lock (_events)
        {
            var detail = message.Replace('\r', ' ').Replace('\n', ' ');
            var trimmed = detail.Length > 800 ? detail[..800] : detail;
            var eventText = $"{DateTimeOffset.Now:O} | {trimmed}";
            _events.Add(eventText);
            if (_events.Count > 500)
                _events.RemoveRange(0, _events.Count - 500);
            try
            {
                Directory.CreateDirectory(StateStore.Root);
                var temporary = EventsFile + ".new";
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(_events));
                File.Move(temporary, EventsFile, true);
                AppendArchive(eventText);
                PruneArchive();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* デバッグログの失敗で転送処理を中断させない */
            }
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        Server.Dispose();
        _lifetime.Dispose();
    }
}
