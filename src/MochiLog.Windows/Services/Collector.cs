using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MochiLog_Windows.Services;

public sealed record ConnectedDevice(
    string Udid,
    string Name,
    string Model,
    bool UsbConnected = false,
    bool UsbTrusted = false
);

public sealed record CollectionResult(
    int Saved,
    int Skipped,
    int Failed,
    string? LastError,
    int Deferred = 0,
    int RetryHeld = 0,
    int ListingFailures = 0
)
{
    public bool AcquisitionComplete =>
        Failed == 0 && RetryHeld == 0 && Deferred == 0 && ListingFailures == 0;
}

public static partial class Collector
{
    public static Action<string>? Trace { get; set; }
    private static string? Tool =>
        new[]
        {
#if MOCHILOG_PROTOCOL_TEST
            Environment.GetEnvironmentVariable("MOCHILOG_TEST_COLLECTOR") ?? "",
#endif
            Path.Combine(AppContext.BaseDirectory, "Collector", "pymobiledevice3.exe"),
            Path.Combine(AppContext.BaseDirectory, "pymobiledevice3.exe"),
        }.FirstOrDefault(File.Exists);

    public static async Task<string> RunAsync(
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellation = default
    )
    {
        var executable =
            Tool
            ?? throw new FileNotFoundException(
                "The bundled device collector is missing. Reinstall MochiLog Windows."
            );
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 日本語 Windows (CP932) 等で絵文字端末名や UTF-8 plist が文字化け・破損するのを防ぐ
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        var command = arguments.ToArray();
        var operation = string.Join(
            " ",
            command.Take(2).Where(v => !v.StartsWith("--", StringComparison.Ordinal))
        );
        var job = Guid.NewGuid();
        var started = Stopwatch.StartNew();
        Trace?.Invoke(
            $"Collector job started; job={job:D}, operation={operation}, timeoutSeconds={timeout.TotalSeconds}"
        );
        foreach (var argument in command)
            start.ArgumentList.Add(argument);
        start.Environment["NO_COLOR"] = "1";
        var successful = false;
        try
        {
            var result = await GuardedProcess.RunAsync(start, timeout, cancellation);
            var stdout = result.Output;
            var stderr = result.Error;
            // A successful pull-batch can contain per-file failures in a JSON
            // "error" field. Only standalone diagnostics, never JSON data, can
            // turn the entire command into a failure.
            var toolError = ToolFailureLine(stdout, stderr);
            if (result.ExitCode != 0 || toolError is not null)
            {
                var detail =
                    toolError
                    ?? AnsiEscapeRegex()
                        .Replace(stderr, "")
                        .Split('\n')
                        .LastOrDefault(line => !string.IsNullOrWhiteSpace(line))
                        ?.Trim()
                    ?? "No error detail returned.";
                var reason = StableDiagnostic(detail);
                throw new IOException(
                    result.ExitCode == 0
                        ? UiText.Format("win_collector_reported_error", reason)
                        : $"Collector exited {result.ExitCode}: {reason}"
                );
            }
            successful = true;
            return stdout;
        }
        finally
        {
            Trace?.Invoke(
                $"Collector job finished; job={job:D}, operation={operation}, elapsedMs={started.ElapsedMilliseconds}, success={successful}"
            );
        }
    }

    public static async Task<LiveBatterySnapshot> CurrentBatteryAsync(
        PairedPhone phone,
        CancellationToken cancellation = default
    )
    {
        var arguments = new List<string> { "battery-snapshot", "--udid", phone.Udid };
        // 手動IP指定時のみ --host で強制し、それ以外は USB / ネイティブ接続優先で --fallback-host を渡す
        if (!string.IsNullOrWhiteSpace(phone.ManualAddress))
            arguments.AddRange(["--host", phone.ManualAddress.Trim()]);
        else if (DiagnosticRoutes.Candidates(phone).FirstOrDefault()?.Address is { Length: > 0 } fallback)
            arguments.AddRange(["--fallback-host", fallback]);
        // RunAsync uses private redirected streams, never log storage.
        return LiveBatterySnapshot.Parse(
            await RunAsync(arguments, TimeSpan.FromSeconds(45), cancellation)
        );
    }

    internal static string? ToolFailureLine(string stdout, string stderr)
    {
        static string[] Lines(string value) =>
            AnsiEscapeRegex()
                .Replace(value, "")
                .Split('\n')
                .Select(line => line.Trim())
                .ToArray();
        return Lines(stderr).LastOrDefault(line => AnyErrorFatalRegex().IsMatch(line))
            ?? Lines(stdout).LastOrDefault(line => LeadingErrorFatalRegex().IsMatch(line));
    }

    public static async Task<IReadOnlyList<ConnectedDevice>> BrowseAsync(
        IEnumerable<PairedPhone>? known = null,
        CancellationToken cancellation = default
    )
    {
        var discovered = new Dictionary<string, ConnectedDevice>();
        Exception? nativeFailure = null;
        if (!OperatingSystem.IsWindows())
            try
            {
                var output = await RunAsync(
                    ["remote", "browse", "--native", "--timeout", "4"],
                    TimeSpan.FromSeconds(25),
                    cancellation
                );
                foreach (
                    var device in JsonSerializer.Deserialize<JsonElement>(output).EnumerateArray()
                )
                {
                    var model = device.GetProperty("model").GetString() ?? "";
                    if (!SupportedModel(model))
                        continue;
                    var id = device.GetProperty("udid").GetString() ?? "";
                    if (id.Length > 0)
                        discovered[id] = new ConnectedDevice(
                            id,
                            device.TryGetProperty("name", out var name)
                                ? name.GetString() ?? model
                                : model,
                            model
                        );
                }
            }
            catch (Exception error)
            {
                nativeFailure = error;
            }
        try
        {
            var list = await RunAsync(
                ["usbmux", "list", "--network", "--simple"],
                TimeSpan.FromSeconds(20),
                cancellation
            );
            foreach (var id in JsonSerializer.Deserialize<string[]>(list) ?? [])
            {
                if (discovered.ContainsKey(id))
                    continue;
                try
                {
                    var info = await RunAsync(
                        ["lockdown", "info", "--mobdev2", "--udid", id],
                        TimeSpan.FromSeconds(20),
                        cancellation
                    );
                    var json = JsonSerializer.Deserialize<JsonElement>(info);
                    var model = json.GetProperty("ProductType").GetString() ?? "";
                    if (SupportedModel(model))
                        discovered[id] = new ConnectedDevice(
                            id,
                            json.TryGetProperty("DeviceName", out var name)
                                ? name.GetString() ?? model
                                : model,
                            model
                        );
                }
                catch
                { /* One stale Bonjour entry does not hide other devices. */
                }
            }
        }
        catch
        { /* Apple Devices may omit Wi-Fi devices from usbmux; try known pair records. */
        }
        try
        {
            var list = await RunAsync(
                ["usbmux", "list", "--usb", "--simple"],
                TimeSpan.FromSeconds(20),
                cancellation
            );
            foreach (var id in JsonSerializer.Deserialize<string[]>(list) ?? [])
            {
                try
                {
                    var info = await RunAsync(
                        ["lockdown", "info", "--udid", id],
                        TimeSpan.FromSeconds(20),
                        cancellation
                    );
                    var json = JsonSerializer.Deserialize<JsonElement>(info);
                    var model = json.GetProperty("ProductType").GetString() ?? "";
                    if (SupportedModel(model))
                        discovered[id] = new ConnectedDevice(
                            id,
                            json.TryGetProperty("DeviceName", out var name)
                                ? name.GetString() ?? model
                                : model,
                            model,
                            UsbConnected: true,
                            UsbTrusted: true
                        );
                }
                catch
                {
                    // Keep an untrusted USB device selectable even when its name
                    // is unavailable; the trust button can then target its UDID.
                    discovered[id] = discovered.TryGetValue(id, out var previous)
                        ? previous with
                        {
                            UsbConnected = true,
                            UsbTrusted = false,
                        }
                        : new ConnectedDevice(
                            id,
                            $"{UiText.Get("win_usb_unknown")} · {id[^Math.Min(id.Length, 8)..]}",
                            "",
                            UsbConnected: true,
                            UsbTrusted: false
                        );
                }
            }
        }
        catch
        { /* USB is optional after initial pairing. */
        }
        // The Microsoft Store Apple Devices service does not enumerate paired
        // Wi-Fi devices through usbmux. Bonjour still advertises them, and an
        // explicit mobdev2 connection can use the pair record made over USB.
        if (OperatingSystem.IsWindows())
            try
            {
                var list = await RunAsync(
                    ["bonjour", "mobdev2", "--timeout", "4"],
                    TimeSpan.FromSeconds(15),
                    cancellation
                );
                foreach (
                    var device in JsonSerializer.Deserialize<JsonElement>(list).EnumerateArray()
                )
                {
                    var id = device.GetProperty("UniqueDeviceID").GetString() ?? "";
                    if (id.Length == 0 || discovered.ContainsKey(id))
                        continue;
                    try
                    {
                        var info = await RunAsync(
                            ["lockdown", "info", "--mobdev2", "--udid", id],
                            TimeSpan.FromSeconds(20),
                            cancellation
                        );
                        var json = JsonSerializer.Deserialize<JsonElement>(info);
                        var model = json.GetProperty("ProductType").GetString() ?? "";
                        if (SupportedModel(model))
                            discovered[id] = new ConnectedDevice(
                                id,
                                json.TryGetProperty("DeviceName", out var name)
                                    ? name.GetString() ?? model
                                    : model,
                                model
                            );
                    }
                    catch
                    { /* An advertised but unpaired device is not usable yet. */
                    }
                }
            }
            catch
            { /* Retain devices found through other transports. */
            }
        // Apple Devices from the Microsoft Store does not place Wi-Fi devices in
        // usbmux. Explicit mobdev2 uses its USB-created pair record instead.
        foreach (var phone in known ?? [])
        {
            if (discovered.ContainsKey(phone.Udid))
                continue;
            try
            {
                var info = await RunAsync(
                    ["lockdown", "info", "--mobdev2", "--udid", phone.Udid],
                    TimeSpan.FromSeconds(20),
                    cancellation
                );
                var json = JsonSerializer.Deserialize<JsonElement>(info);
                var model = json.GetProperty("ProductType").GetString() ?? "";
                if (SupportedModel(model))
                    discovered[phone.Udid] = new ConnectedDevice(
                        phone.Udid,
                        json.TryGetProperty("DeviceName", out var name)
                            ? name.GetString() ?? model
                            : model,
                        model
                    );
            }
            catch { }
        }
        if (discovered.Count == 0 && nativeFailure is not null)
            throw nativeFailure;
        return discovered.Values.ToArray();
    }

    public static async Task<ConnectedDevice> PrepareUsbPairingAsync(
        string? selectedUdid = null,
        Action<int, string>? progress = null,
        CancellationToken cancellation = default
    )
    {
        progress?.Invoke(1, UiText.Get("win_usb_stage_detect"));
        var output = await RunAsync(
            ["usbmux", "list", "--usb", "--simple"],
            TimeSpan.FromSeconds(20),
            cancellation
        );
        var ids = JsonSerializer.Deserialize<string[]>(output) ?? [];
        if (ids.Length == 0)
        {
            if (
                OperatingSystem.IsWindows()
                && await AppleUsbRecovery.HasConnectedDeviceAsync(cancellation)
            )
                throw new AppleUsbBridgeUnavailableException();
            throw new InvalidOperationException(UiText.Get("win_usb_missing"));
        }
        if (
            selectedUdid is not null
            && !ids.Contains(selectedUdid, StringComparer.OrdinalIgnoreCase)
        )
            throw new InvalidOperationException(UiText.Get("win_usb_not_connected"));
        if (selectedUdid is null && ids.Length > 1)
            throw new InvalidOperationException(UiText.Get("win_usb_select_multiple"));
        var id = selectedUdid ?? ids[0];
        progress?.Invoke(2, UiText.Get("win_usb_stage_trust"));
        try
        {
            await RunAsync(
                ["lockdown", "info", "--udid", id],
                TimeSpan.FromSeconds(20),
                cancellation
            );
        }
        catch
        {
            await RunAsync(
                ["lockdown", "pair", "--udid", id],
                TimeSpan.FromSeconds(90),
                cancellation
            );
        }
        var info = JsonSerializer.Deserialize<JsonElement>(
            await RunAsync(
                ["lockdown", "info", "--udid", id],
                TimeSpan.FromSeconds(20),
                cancellation
            )
        );
        var model = info.GetProperty("ProductType").GetString() ?? "";
        var version = info.GetProperty("ProductVersion").GetString() ?? "0";
        if (
            !SupportedModel(model)
            || !int.TryParse(version.Split('.')[0], out var major)
            || major < 27
        )
            throw new InvalidOperationException("This beta requires iOS or iPadOS 27 or later.");
        progress?.Invoke(3, UiText.Get("win_usb_stage_wifi"));
        await RunAsync(
            ["lockdown", "wifi-connections", "on", "--udid", id],
            TimeSpan.FromSeconds(20),
            cancellation
        );
        progress?.Invoke(4, UiText.Get("win_usb_stage_pair"));
        await RunAsync(
            ["lockdown", "remotepairing", "--pair", "--udid", id],
            TimeSpan.FromSeconds(60),
            cancellation
        );
        return new ConnectedDevice(
            id,
            info.TryGetProperty("DeviceName", out var name) ? name.GetString() ?? model : model,
            model,
            UsbConnected: true,
            UsbTrusted: true
        );
    }

    public static async Task VerifyWirelessAsync(
        string udid,
        CancellationToken cancellation = default
    )
    {
        var listing = await RunAsync(
            ["crash", "ls", "--mobdev2", "--udid", udid, "/", "--depth", "1"],
            TimeSpan.FromSeconds(45),
            cancellation
        );
        if (!listing.Contains("/Retired", StringComparison.Ordinal))
            throw new IOException(
                "The device's wireless diagnostics service did not return a file listing."
            );
    }

    private static async Task<(string Root, string[] Connection)> RootListingAsync(
        string udid,
        CancellationToken cancellation,
        Func<IEnumerable<string>, TimeSpan, CancellationToken, Task<string>>? runCommand = null,
        Guid? physicalDeviceId = null
    )
    {
        var deviceLabel = physicalDeviceId?.ToString("D").ToUpperInvariant() ?? "unknown";
        var run = runCommand ?? RunAsync;
        var network = new[] { "--mobdev2", "--udid", udid };
        var native = new[] { "--native", "--udid", udid };
        Exception? wirelessError = null;
        try
        {
            var listing = await run(
                ["crash", "ls", .. network, "/", "--depth", "1"],
                TimeSpan.FromSeconds(45),
                cancellation
            );
            if (!string.IsNullOrWhiteSpace(listing))
            {
                Trace?.Invoke(
                    $"Diagnostic route selected; device={deviceLabel}, transport=Wi-Fi lockdown"
                );
                return (listing, network);
            }
        }
        catch (Exception error)
        {
            wirelessError = error;
        }
        if (!OperatingSystem.IsWindows())
        {
            var root = await run(
                ["crash", "ls", .. native, "/", "--depth", "1"],
                TimeSpan.FromSeconds(45),
                cancellation
            );
            if (root.Contains("/Retired", StringComparison.Ordinal))
            {
                Trace?.Invoke(
                    $"Diagnostic route selected; device={deviceLabel}, transport=native OS tunnel"
                );
                return (root, native);
            }
        }
        // An attached device can still be collected when wireless discovery is
        // temporarily unavailable. This is an explicit fallback, never reported
        // as a successful wireless connection by VerifyWirelessAsync.
        var attached =
            JsonSerializer.Deserialize<string[]>(
                await run(
                    ["usbmux", "list", "--usb", "--simple"],
                    TimeSpan.FromSeconds(20),
                    cancellation
                )
            ) ?? [];
        if (attached.Contains(udid))
        {
            var usb = new[] { "--udid", udid };
            var root = await run(
                ["crash", "ls", .. usb, "/", "--depth", "1"],
                TimeSpan.FromSeconds(45),
                cancellation
            );
            if (root.Contains("/Retired", StringComparison.Ordinal))
            {
                Trace?.Invoke($"Diagnostic route selected; device={deviceLabel}, transport=USB lockdown");
                return (root, usb);
            }
        }
        throw new IOException(
            "The device's diagnostics service is unavailable over Wi-Fi or USB. "
                + wirelessError?.Message,
            wirelessError
        );
    }

    public static async Task<CollectionResult> CollectAsync(
        PairedPhone phone,
        CompanionState state,
        Action<int, int>? progress = null,
        CancellationToken cancellation = default
    )
    {
        if (OperatingSystem.IsWindows() && DiagnosticRoutes.Candidates(phone).Count > 0)
        {
            try
            {
                return await CollectDirectAsync(phone, state, progress, cancellation);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // USB remains useful when a saved network address is stale.
                try
                {
                    return await CollectLegacyAsync(phone, state, progress, cancellation);
                }
                catch (Exception fallback)
                {
                    throw new IOException(
                        $"Wireless collection failed: {error.Message}; USB fallback: {fallback.Message}",
                        fallback
                    );
                }
            }
        }
        return await CollectLegacyAsync(phone, state, progress, cancellation);
    }

    private sealed record DirectFile(string Path, string? Source);

    private static string? ListingWarning(string? error, int failures) =>
        failures == 0
            ? error
            : string.Join(
                " ",
                new[] { error, UiText.Get("win_collection_listing_incomplete") }.Where(value =>
                    !string.IsNullOrWhiteSpace(value)
                )
            );

    private static int ReadListingFailures(JsonElement scan, PairedPhone phone)
    {
        if (!scan.TryGetProperty("listingFailures", out var failures))
            return 0;
        if (failures.ValueKind != JsonValueKind.Array || failures.GetArrayLength() > 128)
            throw new InvalidDataException("Invalid diagnostic listing failures");
        foreach (var failure in failures.EnumerateArray())
        {
            var directory = failure.GetProperty("directory").GetString() ?? "unknown";
            var source = failure.GetProperty("source").GetString() ?? "host";
            var reason = failure.GetProperty("error").GetString() ?? "Unknown error";
            Trace?.Invoke(
                $"{phone.Name}: diagnostic directory listing incomplete; directory={StableDiagnostic(directory)}; source={StableDiagnostic(source)}; error={StableDiagnostic(reason)}; retry=next collection"
            );
        }
        return failures.GetArrayLength();
    }

    internal static async Task<CollectionResult> CollectDirectAsync(
        PairedPhone phone,
        CompanionState state,
        Action<int, int>? progress,
        CancellationToken cancellation,
        Func<IEnumerable<string>, TimeSpan, CancellationToken, Task<string>>? runCommand = null
    )
    {
        var run = runCommand ?? RunAsync;
        string? address = null;
        string? listing = null;
        var listingFailures = 0;
        Exception? routeFailure = null;
        foreach (var candidate in DiagnosticRoutes.Candidates(phone))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                Trace?.Invoke(
                    $"Diagnostic route requested; device={phone.PhysicalDeviceId.ToString("D").ToUpperInvariant()}, transport=RemotePairing, address={candidate.Address}, addressSource={candidate.Source}"
                );
                var text = await run(
                    [
                        "direct-rsd",
                        "scan",
                        "--udid",
                        phone.Udid,
                        "--host",
                        candidate.Address,
                        "--port",
                        "49152",
                    ],
                    TimeSpan.FromMinutes(2),
                    cancellation
                );
                using var validated = JsonDocument.Parse(text);
                if (validated.RootElement.GetProperty("files").ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Invalid direct diagnostic listing");
                listingFailures = ReadListingFailures(validated.RootElement, phone);
                address = candidate.Address;
                listing = text;
                DiagnosticRoutes.RememberVerified(address, phone.PhysicalDeviceId);
                break;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                routeFailure = error;
                Trace?.Invoke(
                    $"Diagnostic route rejected; device={phone.PhysicalDeviceId.ToString("D").ToUpperInvariant()}, addressSource={candidate.Source}; error={StableDiagnostic(error.Message)}"
                );
            }
        }
        if (listing is null || address is null)
            throw routeFailure ?? new IOException("No diagnostic route is available");
        using var scan = JsonDocument.Parse(listing);
        var files = scan
            .RootElement.GetProperty("files")
            .EnumerateArray()
            .Select(item => new DirectFile(
                item.GetProperty("path").GetString()!,
                item.GetProperty("source").ValueKind == JsonValueKind.Null
                    ? null
                    : item.GetProperty("source").GetString()
            ))
            .Where(item => CandidateLogPath(item.Path, item.Source))
            .OrderBy(item => item.Path.Contains("/Retired/", StringComparison.Ordinal) ? 0 : 1)
            .DistinctBy(item => (item.Source, Path.GetFileName(item.Path)))
            .ToArray();
        RecordCandidateListing(phone, files.Select(f => (f.Path, f.Source)));
        var queue = TransferServer.QueuePath(phone);
        Directory.CreateDirectory(queue);
        var pending = new List<DirectFile>();
        var retryHeld = 0;
        foreach (var item in files)
        {
            var name = Path.GetFileName(item.Path);
            var deliveredKey = DownloadKey(phone, item.Path, item.Source);
            lock (state)
            {
                if (IsDelivered(state.Delivered, phone, name, item.Source))
                    continue;
                if (
                    state.RecheckAfter.TryGetValue(deliveredKey, out var retryAt)
                    && retryAt > DateTimeOffset.UtcNow
                )
                {
                    retryHeld++;
                    continue;
                }
            }
            if (
                new[] { "Host", "Watch" }.Any(kind =>
                    File.Exists(Path.Combine(queue, kind, item.Source ?? "", name))
                )
            )
                continue;
            pending.Add(item);
        }
        Dictionary<string, DateTimeOffset> attempts;
        lock (state)
        {
            attempts = new(state.RecheckAfter);
        }
        pending = ReadProbeOrder(
                PrioritizedCandidates(
                    pending.Select(f => (f.Path, f.Source)),
                    item => attempts.ContainsKey(DownloadKey(phone, item.Path, item.Source))
                ),
                item =>
                    attempts.TryGetValue(DownloadKey(phone, item.Path, item.Source), out var at)
                        ? at
                        : null
            )
            .Select(f => new DirectFile(f.Path, f.Source))
            .ToList();
        Trace?.Invoke(
            $"{phone.Name}: diagnostic listing ready; hostCandidates={files.Count(f => f.Source is null)}; proxyCandidates={files.Count(f => f.Source is not null)}; downloadDue={pending.Count}"
        );
        if (pending.Count == 0)
        {
            progress?.Invoke(0, 0);
            return new CollectionResult(
                0,
                0,
                0,
                ListingWarning(null, listingFailures),
                RetryHeld: retryHeld,
                ListingFailures: listingFailures
            );
        }
        progress?.Invoke(0, pending.Count);
        var staging = Path.Combine(queue, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var batchFailures = new Dictionary<int, string>();
            var batchDownloads = new Dictionary<int, string>();
            var blockedIndices = new HashSet<int>();
            var part = 0;
            async Task Pull(int[] indices)
            {
                var directory = Path.Combine(staging, "part-" + part++);
                Directory.CreateDirectory(directory);
                var manifest = Path.Combine(directory, "manifest.json");
                await File.WriteAllTextAsync(
                    manifest,
                    JsonSerializer.Serialize(
                        indices.Select(index => new
                        {
                            path = pending[index].Path,
                            source = pending[index].Source,
                        })
                    ),
                    cancellation
                );
                foreach (var index in indices)
                    Trace?.Invoke(
                        $"{phone.Name}: battery candidate download requested; file={Path.GetFileName(pending[index].Path)}; source={pending[index].Source ?? "host"}"
                    );
                var output = await run(
                    [
                        "direct-rsd",
                        "pull-batch",
                        "--udid",
                        phone.Udid,
                        "--host",
                        address,
                        "--port",
                        "49152",
                        "--manifest",
                        manifest,
                        "--output",
                        directory,
                    ],
                    TimeSpan.FromMinutes(Math.Min(30, Math.Max(3, indices.Length * 3))),
                    cancellation
                );
                using var results = JsonDocument.Parse(output);
                var rows = results
                    .RootElement.GetProperty("results")
                    .EnumerateArray()
                    .ToDictionary(row => row.GetProperty("index").GetInt32());
                for (var local = 0; local < indices.Length; local++)
                {
                    var index = indices[local];
                    if (
                        !rows.TryGetValue(local, out var row) || !row.GetProperty("ok").GetBoolean()
                    )
                        batchFailures[index] =
                            row.ValueKind == JsonValueKind.Undefined
                                ? "Missing diagnostic download result"
                            : row.TryGetProperty("error", out var reason)
                                ? reason.GetString() ?? "Unknown error"
                            : "Unknown error";
                    else
                        batchDownloads[index] = Path.Combine(
                            directory,
                            local.ToString(),
                            Path.GetFileName(pending[index].Path)
                        );
                }
            }
            // A listing may succeed while every file open in a source is denied.
            // Probe each host/accessory independently before the remaining batch.
            foreach (var source in pending.Select(item => item.Source ?? "host").Distinct())
            {
                var indices = Enumerable
                    .Range(0, pending.Count)
                    .Where(index => (pending[index].Source ?? "host") == source)
                    .ToArray();
                try
                {
                    await Pull([indices[0]]);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    foreach (var idx in indices)
                        batchFailures[idx] = error.Message;
                    continue;
                }
                if (
                    batchFailures.TryGetValue(indices[0], out var reason)
                    && ReadPermissionDenied(reason)
                )
                {
                    blockedIndices.UnionWith(indices.Skip(1));
                    Trace?.Invoke(
                        $"{phone.Name}: source download suspended; source={source}; trigger=AFC permission denied; blocked={indices.Length - 1}; retry=next collection; other sources continue"
                    );
                }
                else if (indices.Length > 1)
                {
                    // pull-batch の 1 回あたり上限（1,000 件）を超えないようチャンク分割し、他ソースを保護する
                    foreach (var chunk in indices.Skip(1).Chunk(1000))
                    {
                        try
                        {
                            await Pull(chunk);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            foreach (var idx in chunk)
                                batchFailures[idx] = error.Message;
                        }
                    }
                }
            }
            var saved = 0;
            var skipped = 0;
            var failed = 0;
            var deferred = 0;
            string? lastError = null;
            var stateDirty = false;
            try
            {
                for (var index = 0; index < pending.Count; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var item = pending[index];
                    progress?.Invoke(index, pending.Count);
                    var name = Path.GetFileName(item.Path);
                    var token = (item.Source is null ? "Host::" : $"Watch::{item.Source}::") + name;
                    var deliveredKey =
                        phone.PhysicalDeviceId.ToString("D").ToUpperInvariant() + "|" + token;
                    if (blockedIndices.Contains(index))
                    {
                        retryHeld++;
                        continue;
                    }
                    if (batchFailures.TryGetValue(index, out var failure))
                    {
                        var reason = WhitespaceRegex().Replace(failure, " ").Trim();
                        if (reason.Length > 200)
                            reason = reason[..200];
                        RecordDownloadFailure(
                            state,
                            phone,
                            item.Path,
                            item.Source,
                            reason,
                            save: false
                        );
                        stateDirty = true;
                        failed++;
                        lastError = $"{name}: {reason}; retry=next collection";
                        continue;
                    }
                    var downloaded = batchDownloads[index];
                    var kind = BatteryLogKind(downloaded);
                    if (kind is null)
                    {
                        lock (state)
                        {
                            if (
                                RecordUnclassified(
                                    state,
                                    deliveredKey,
                                    downloaded,
                                    item.Path,
                                    item.Source
                                )
                            )
                                deferred++;
                            else
                                skipped++;
                            stateDirty = true;
                        }
                    }
                    else
                    {
                        var folder = Path.Combine(queue, kind, item.Source ?? "");
                        Directory.CreateDirectory(folder);
                        File.Move(downloaded, Path.Combine(folder, name), true);
                        lock (state)
                        {
                            if (
                                state.UnclassifiedObservations.Remove(deliveredKey)
                                | state.RecheckAfter.Remove(deliveredKey)
                            )
                                stateDirty = true;
                        }
                        saved++;
                        Trace?.Invoke(
                            $"{phone.Name}: battery report stored; file={name}; kind={kind}; source={item.Source ?? "host"}"
                        );
                    }
                }
            }
            finally
            {
                if (stateDirty)
                {
                    lock (state)
                        StateStore.Save(state);
                }
            }
            progress?.Invoke(pending.Count, pending.Count);
            if (blockedIndices.Count > 0)
                Trace?.Invoke(
                    $"{phone.Name}: source read gate held {blockedIndices.Count} unattempted file(s); trigger=AFC permission denied; files remain pending; retry=next collection"
                );
            return new CollectionResult(
                saved,
                skipped,
                failed,
                ListingWarning(
                    failed == 0
                        ? null
                        : lastError ?? "Some diagnostic files could not be downloaded.",
                    listingFailures
                ),
                deferred,
                retryHeld,
                listingFailures
            );
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<CollectionResult> CollectLegacyAsync(
        PairedPhone phone,
        CompanionState state,
        Action<int, int>? progress,
        CancellationToken cancellation,
        Func<IEnumerable<string>, TimeSpan, CancellationToken, Task<string>>? runCommand = null
    )
    {
        var run = runCommand ?? RunAsync;
        var (root, connection) = await RootListingAsync(
            phone.Udid,
            cancellation,
            run,
            phone.PhysicalDeviceId
        );
        var sources = root.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => ProxiedPath().IsMatch(line))
            .ToArray();
        var files = new List<(string Path, string? Source)>();
        var listingFailures = 0;
        async Task<string?> AddDirectory(string path, string? source, string? cachedListing = null)
        {
            try
            {
                var listing =
                    cachedListing
                    ?? await run(
                        ["crash", "ls", .. connection, path, "--depth", "1"],
                        TimeSpan.FromSeconds(90),
                        cancellation
                    );
                files.AddRange(AnalyticsEntries(path, source, listing));
                return listing;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                listingFailures++;
                Trace?.Invoke(
                    $"{phone.Name}: diagnostic directory listing incomplete; directory={path}; source={source ?? "host"}; error={StableDiagnostic(error.Message)}; retry=next collection"
                );
                return null;
            }
        }
        await AddDirectory("/", null, root);
        if (root.Split('\n', StringSplitOptions.TrimEntries).Contains("/Retired"))
            await AddDirectory("/Retired", null);
        foreach (var source in sources)
        {
            var current = await AddDirectory(source, source[1..]);
            var retired = source + "/Retired";
            if (
                current is null
                || current.Split('\n', StringSplitOptions.TrimEntries).Contains(retired)
            )
                await AddDirectory(retired, source[1..]);
        }
        files = files
            .OrderBy(item => item.Path.Contains("/Retired/", StringComparison.Ordinal) ? 0 : 1)
            .DistinctBy(item => (item.Source, System.IO.Path.GetFileName(item.Path)))
            .ToList();
        Dictionary<string, DateTimeOffset> attempts;
        HashSet<string> delivered;
        lock (state)
        {
            attempts = new(state.RecheckAfter);
            delivered = new(state.Delivered);
        }
        files = PrioritizedCandidates(
            files,
            item => attempts.ContainsKey(DownloadKey(phone, item.Path, item.Source))
        );
        RecordCandidateListing(phone, files);
        Trace?.Invoke(
            $"{phone.Name}: diagnostic listing ready; hostCandidates={files.Count(f => f.Source is null)}; proxyCandidates={files.Count(f => f.Source is not null)}"
        );
        var saved = 0;
        var skipped = 0;
        var failed = 0;
        var deferred = 0;
        var retryHeld = 0;
        string? lastError = null;
        var deniedSources = new HashSet<string>();
        var blocked = 0;
        var queue = TransferServer.QueuePath(phone);
        Directory.CreateDirectory(queue);
        var due = new List<(string Path, string? Source)>();
        foreach (var item in files)
        {
            var name = Path.GetFileName(item.Path);
            var key = DownloadKey(phone, item.Path, item.Source);
            if (IsDelivered(delivered, phone, name, item.Source))
                continue;
            if (attempts.TryGetValue(key, out var after) && after > DateTimeOffset.UtcNow)
            {
                retryHeld++;
                continue;
            }
            if (
                new[] { "Host", "Watch" }.Any(kind =>
                    File.Exists(
                        Path.Combine(queue, kind, item.Source ?? "", Path.GetFileName(item.Path))
                    )
                )
            )
                continue;
            due.Add(item);
        }
        files = ReadProbeOrder(
            due,
            item =>
                attempts.TryGetValue(DownloadKey(phone, item.Path, item.Source), out var at)
                    ? at
                    : null
        );
        for (var index = 0; index < files.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var item = files[index];
            var name = System.IO.Path.GetFileName(item.Path);
            var tokenPrefix = item.Source is null ? "Host::" : $"Watch::{item.Source}::";
            var token = tokenPrefix + name;
            progress?.Invoke(index, files.Count);
            var deliveredKey =
                phone.PhysicalDeviceId.ToString("D").ToUpperInvariant() + "|" + token;
            lock (state)
            {
                if (IsDelivered(state.Delivered, phone, name, item.Source))
                    continue;
                if (
                    state.RecheckAfter.TryGetValue(deliveredKey, out var retryAt)
                    && retryAt > DateTimeOffset.UtcNow
                )
                {
                    retryHeld++;
                    continue;
                }
            }
            var sourceFolder = item.Source ?? "";
            if (
                new[] { "Host", "Watch" }.Any(kind =>
                    File.Exists(System.IO.Path.Combine(queue, kind, sourceFolder, name))
                )
            )
                continue;
            if (deniedSources.Contains(item.Source ?? "host"))
            {
                retryHeld++;
                blocked++;
                continue;
            }
            Trace?.Invoke(
                $"{phone.Name}: battery candidate download requested; file={name}; source={item.Source ?? "host"}"
            );
            var staging = System.IO.Path.Combine(queue, ".staging-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                await run(
                    ["crash", "pull", staging, item.Path, .. connection],
                    TimeSpan.FromMinutes(3),
                    cancellation
                );
                var downloaded = System.IO.Path.Combine(staging, name);
                var kind = BatteryLogKind(downloaded);
                if (kind is null)
                {
                    lock (state)
                    {
                        if (
                            RecordUnclassified(
                                state,
                                deliveredKey,
                                downloaded,
                                item.Path,
                                item.Source
                            )
                        )
                            deferred++;
                        else
                            skipped++;
                        StateStore.Save(state);
                    }
                }
                else
                {
                    var folder = System.IO.Path.Combine(
                        queue,
                        kind,
                        item.Source is null ? "" : item.Source
                    );
                    Directory.CreateDirectory(folder);
                    File.Move(downloaded, System.IO.Path.Combine(folder, name), overwrite: true);
                    lock (state)
                    {
                        if (
                            state.UnclassifiedObservations.Remove(deliveredKey)
                            | state.RecheckAfter.Remove(deliveredKey)
                        )
                            StateStore.Save(state);
                    }
                    saved++;
                    Trace?.Invoke(
                        $"{phone.Name}: battery report stored; file={name}; kind={kind}; source={item.Source ?? "host"}"
                    );
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                RecordDownloadFailure(state, phone, item.Path, item.Source, error.Message);
                if (ReadPermissionDenied(error.Message))
                {
                    deniedSources.Add(item.Source ?? "host");
                    Trace?.Invoke(
                        $"{phone.Name}: source download suspended; source={item.Source ?? "host"}; trigger=AFC permission denied; retry=next collection; other sources continue"
                    );
                }
                failed++;
                lastError = error.Message;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        progress?.Invoke(files.Count, files.Count);
        if (blocked > 0)
            Trace?.Invoke(
                $"{phone.Name}: source read gate held {blocked} unattempted file(s); trigger=AFC permission denied; files remain pending; retry=next collection"
            );
        return new CollectionResult(
            saved,
            skipped,
            failed,
            ListingWarning(lastError, listingFailures),
            deferred,
            retryHeld,
            listingFailures
        );
    }

    /// <summary>UTF-8 バイトスパンのまま改行数・バッテリーキー・先頭ヘッダー JSON を検証し、巨大な文字列化を回避する。</summary>
    private static string? BatteryLogKind(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > 64 * 1024 * 1024)
            return null;
        var bytes = File.ReadAllBytes(file);
        var span = bytes.AsSpan();
        var lines = 0;
        var firstNewline = -1;
        var searchOffset = 0;
        while (lines < 100)
        {
            var next = span[searchOffset..].IndexOf((byte)10);
            if (next < 0)
                break;
            if (firstNewline < 0)
                firstNewline = searchOffset + next;
            lines++;
            searchOffset += next + 1;
        }
        if (lines < 100)
            return null;
        if (
            span.IndexOf("last_value_CycleCount"u8) < 0
            || span.IndexOf("last_value_NominalChargeCapacity"u8) < 0
            || span.IndexOf("last_value_AppleRawMaxCapacity"u8) < 0
        )
            return null;
        var headerLength = firstNewline >= 0 ? firstNewline : bytes.Length;
        try
        {
            using var header = JsonDocument.Parse(bytes.AsMemory(0, headerLength));
            var os = header.RootElement.GetProperty("os_version").GetString() ?? "";
            if (os.Contains("watch", StringComparison.OrdinalIgnoreCase))
                return "Watch";
            if (
                os.Contains("iphone", StringComparison.OrdinalIgnoreCase)
                || os.Contains("ipad", StringComparison.OrdinalIgnoreCase)
                || os.Contains("ios", StringComparison.OrdinalIgnoreCase)
            )
                return "Host";
        }
        catch { }
        return null;
    }

    internal static bool ShouldRecheckUnclassified(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists)
            return true;
        if (info.Length >= 1_000_000)
            return true;
        var span = File.ReadAllBytes(file).AsSpan();
        return span.IndexOf("last_value_CycleCount"u8) >= 0
            || span.IndexOf("last_value_NominalChargeCapacity"u8) >= 0
            || span.IndexOf("last_value_AppleRawMaxCapacity"u8) >= 0;
    }

    internal static UnclassifiedObservation? ObserveUnclassified(
        string file,
        UnclassifiedObservation? previous,
        DateTimeOffset? now = null
    )
    {
        string fingerprint;
        using (var stream = File.OpenRead(file))
        {
            if (stream.Length == 0)
                return null;
            fingerprint = Convert.ToHexString(SHA256.HashData(stream));
        }
        var clock = now ?? DateTimeOffset.UtcNow;
        if (previous?.Fingerprint == fingerprint)
        {
            if (previous.LastConfirmedAt is not { } confirmedAt)
                return new UnclassifiedObservation
                {
                    Fingerprint = fingerprint,
                    Confirmations = previous.Confirmations,
                    LastConfirmedAt = clock,
                };
            if (clock - confirmedAt < TimeSpan.FromMinutes(30))
                return previous;
            return new UnclassifiedObservation
            {
                Fingerprint = fingerprint,
                Confirmations = Math.Min(3, previous.Confirmations + 1),
                LastConfirmedAt = clock,
            };
        }
        return new UnclassifiedObservation
        {
            Fingerprint = fingerprint,
            Confirmations = 1,
            LastConfirmedAt = clock,
        };
    }

    // Keep a plausible, incomplete report eligible for retry. A small report
    // without battery markers is excluded only after three matching pulls;
    // an empty pull never advances that confirmation count.
    private static bool RecordUnclassified(
        CompanionState state,
        string key,
        string file,
        string path,
        string? source
    )
    {
        var uncertain = ShouldRecheckUnclassified(file);
        var plausible =
            uncertain
            || !path.Contains("/Retired/", StringComparison.Ordinal)
            || IsLikelyDailyReport(path, source);
        if (plausible && !uncertain)
        {
            state.UnclassifiedObservations.TryGetValue(key, out var previous);
            var observation = ObserveUnclassified(file, previous);
            if (observation is not null)
            {
                state.UnclassifiedObservations[key] = observation;
                if (observation.Confirmations >= 3)
                    plausible = false;
            }
        }
        if (plausible)
        {
            var retryAt = UnclassifiedRetryAt(Path.GetFileName(path));
            state.RecheckAfter[key] = retryAt;
            state.UnclassifiedObservations.TryGetValue(key, out var observation);
            Trace?.Invoke(
                $"Battery report deferred; device={key.Split('|')[0]}; file={Path.GetFileName(path)}; source={source ?? "host"}; bytes={new FileInfo(file).Length}; confirmations={observation?.Confirmations ?? 0}; retry={retryAt.ToLocalTime():O}"
            );
            return true;
        }
        Trace?.Invoke(
            $"Battery report excluded; device={key.Split('|')[0]}; file={Path.GetFileName(path)}; source={source ?? "host"}; stableConfirmations={state.UnclassifiedObservations.GetValueOrDefault(key)?.Confirmations ?? 0}"
        );
        state.Delivered.Add(key);
        state.RecheckAfter.Remove(key);
        state.UnclassifiedObservations.Remove(key);
        return false;
    }

    internal static DateTimeOffset UnclassifiedRetryAt(string name, DateTimeOffset? now = null)
    {
        var clock = now ?? DateTimeOffset.UtcNow;
        var day = clock
            .ToOffset(TimeSpan.FromHours(9))
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return clock.AddMinutes(
            name.StartsWith("Analytics-" + day + "-", StringComparison.Ordinal) ? 5 : 30
        );
    }

    internal static bool ReadPermissionDenied(string message) =>
        ReadPermissionDeniedRegex().IsMatch(message);

    private static string DownloadKey(PairedPhone phone, string path, string? source) =>
        phone.PhysicalDeviceId.ToString("D").ToUpperInvariant()
        + "|"
        + (source is null ? "Host::" : $"Watch::{source}::")
        + Path.GetFileName(path);

    /// <summary>実キュー分類（Host/Watch および旧フラット配置）の差異を吸収して既配信済みかを照合する。</summary>
    private static bool IsDelivered(
        HashSet<string> delivered,
        PairedPhone phone,
        string name,
        string? source
    )
    {
        var prefix = phone.PhysicalDeviceId.ToString("D").ToUpperInvariant() + "|";
        if (source is null)
        {
            return delivered.Contains(prefix + "Host::" + name)
                || delivered.Contains(prefix + "Watch::" + name)
                || delivered.Contains(prefix + name);
        }
        return delivered.Contains(prefix + $"Watch::{source}::" + name)
            || delivered.Contains(prefix + $"Host::{source}::" + name);
    }

    internal static List<(string Path, string? Source)> PrioritizedCandidates(
        IEnumerable<(string Path, string? Source)> files,
        Func<(string Path, string? Source), bool>? rechecked = null
    ) =>
        files
            .OrderByDescending(
                f => Path.GetFileName(f.Path)[..Math.Min(20, Path.GetFileName(f.Path).Length)],
                StringComparer.Ordinal
            )
            .ThenBy(f => rechecked?.Invoke(f) ?? false)
            .ThenByDescending(f => Path.GetFileName(f.Path), StringComparer.Ordinal)
            .ThenBy(f => f.Source ?? "", StringComparer.Ordinal)
            .ToList();

    internal static List<(string Path, string? Source)> ReadProbeOrder(
        IEnumerable<(string Path, string? Source)> files,
        Func<(string Path, string? Source), DateTimeOffset?> attemptedAt
    )
    {
        var ordered = files.ToArray();
        var probes = ordered
            .GroupBy(item => item.Source ?? "host")
            .Select(group =>
                group
                    .OrderBy(item => attemptedAt(item).HasValue)
                    .ThenBy(item => attemptedAt(item) ?? DateTimeOffset.MinValue)
                    .First()
            )
            .ToArray();
        var chosen = probes.ToHashSet();
        return probes.Concat(ordered.Where(item => !chosen.Contains(item))).ToList();
    }

    internal static DateTimeOffset RecordDownloadFailure(
        CompanionState state,
        PairedPhone phone,
        string path,
        string? source,
        string error,
        DateTimeOffset? now = null,
        bool save = true
    )
    {
        var name = Path.GetFileName(path);
        var token = (source is null ? "Host::" : $"Watch::{source}::") + name;
        var key = phone.PhysicalDeviceId.ToString("D").ToUpperInvariant() + "|" + token;
        // Automatic attempts already have a five-minute outer scheduler.
        // Persist attempt order, not another five/thirty-minute failure cooldown.
        var retryAt = now ?? DateTimeOffset.UtcNow;
        lock (state)
        {
            state.RecheckAfter[key] = retryAt;
            if (save)
                StateStore.Save(state);
        }
        // No failure, including permission denial, can enter the delivered ledger.
        var reason = WhitespaceRegex().Replace(StableDiagnostic(error), " ").Trim();
        if (reason.Length > 300)
            reason = reason[..300];
        Trace?.Invoke(
            $"{phone.Name}: battery candidate download failed; file={name}; source={source ?? "host"}; retry=next collection; fileCooldown=false; error={reason}"
        );
        return retryAt;
    }

    private static void RecordCandidateListing(
        PairedPhone phone,
        IEnumerable<(string Path, string? Source)> files
    )
    {
        var prefix =
            "Analytics-"
            + DateTimeOffset
                .UtcNow.ToOffset(TimeSpan.FromHours(9))
                .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            + "-";
        var current = files
            .Where(f => Path.GetFileName(f.Path).StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();
        Trace?.Invoke($"{phone.Name}: current-day candidates observed; count={current.Length}");
        foreach (var item in current)
            Trace?.Invoke(
                $"{phone.Name}: current-day candidate observed; file={Path.GetFileName(item.Path)}; source={item.Source ?? "host"}; location={(item.Path.Contains("/Retired/", StringComparison.Ordinal) ? "retired" : "current")}"
            );
    }

    internal static string StableDiagnostic(string message) =>
        DiagnosticTimestampPrefixRegex().Replace(message, "");

    internal static bool IsLikelyDailyReport(string path, string? source)
    {
        var name = System.IO.Path.GetFileName(path);
        return DailyReportPrefixRegex().IsMatch(name)
            && (source is not null || HostDailyReportSuffixRegex().IsMatch(name));
    }

    private static bool SupportedModel(string model) =>
        model.StartsWith("iPhone", StringComparison.Ordinal)
        || model.StartsWith("iPad", StringComparison.Ordinal);

    internal static bool CandidateLogPath(string path, string? source)
    {
        var directory = source is null ? "/" : $"/{source}/";
        var name = Path.GetFileName(path);
        return (source is null || ProxiedPath().IsMatch("/" + source))
            && (
                path.StartsWith(directory + "Analytics-", StringComparison.Ordinal)
                || path.StartsWith(directory + "Retired/Analytics-", StringComparison.Ordinal)
            )
            && ValidLogName().IsMatch(name)
            && !name.Contains("session", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Analytics-Census-", StringComparison.Ordinal);
    }

    internal static List<(string Path, string? Source)> AnalyticsEntries(
        string directory,
        string? source,
        string listing
    )
    {
        var prefix = directory.TrimEnd('/') + "/Analytics-";
        return listing
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(path =>
                path.StartsWith(prefix, StringComparison.Ordinal) && CandidateLogPath(path, source)
            )
            .Select(path => (path, source))
            .ToList();
    }

    [GeneratedRegex("^/ProxiedDevice-[a-fA-F0-9]+$")]
    private static partial Regex ProxiedPath();

    [GeneratedRegex(
        @"^Analytics-[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{6}[A-Za-z0-9._-]*\.ips\.ca\.synced$"
    )]
    private static partial Regex ValidLogName();

    [GeneratedRegex(@"\x1B\[[0-9;]*m")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"\b(?:ERROR|FATAL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnyErrorFatalRegex();

    [GeneratedRegex(@"^(?:ERROR|FATAL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingErrorFatalRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"FILE_OPEN failed with status:\s*10\b|\bPERM_DENIED\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReadPermissionDeniedRegex();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)? \S+ \S+\[\d+\] (?:ERROR|FATAL) ")]
    private static partial Regex DiagnosticTimestampPrefixRegex();

    [GeneratedRegex(@"^Analytics-[0-9]{4}-[0-9]{2}-[0-9]{2}-09[0-1][0-9][0-9][0-9]")]
    private static partial Regex DailyReportPrefixRegex();

    [GeneratedRegex(@"\.[0-9]+\.ips\.ca\.synced$")]
    private static partial Regex HostDailyReportSuffixRegex();
}
