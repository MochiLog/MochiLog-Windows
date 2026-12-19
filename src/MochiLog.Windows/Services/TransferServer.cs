using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Makaretu.Dns;
using Microsoft.Win32;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace MochiLog_Windows.Services;

public sealed record PairingInvitation(
    Guid HostId,
    Guid SessionId,
    string Model,
    string Code,
    string Url
);

internal sealed class PairingSession
{
    public required PairingInvitation Invitation { get; init; }
    public required ConnectedDevice Device { get; init; }
    public required X25519PrivateKeyParameters PrivateKey { get; init; }
    public DateTimeOffset ExpiresAt { get; init; } = DateTimeOffset.UtcNow.AddMinutes(3);
    public byte[]? PublicKey { get; set; }
    public byte[]? Secret { get; set; }
    public Guid PhysicalDeviceId { get; set; }
    public int Attempts { get; set; }
    public bool Confirmed { get; set; }
    public int AuditEvents { get; set; }
}

public sealed partial class TransferServer : IDisposable
{
    private static readonly byte[] NewLineBytes = [(byte)'\n'];
#if MOCHILOG_PROTOCOL_TEST
    public const int PreferredPort = 54566;
#else
    public const int PreferredPort = 54556;
#endif
    private const int MaximumLogBytes = 64 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly CompanionState _state;
    private readonly int _preferredPort;
    private readonly SemaphoreSlim _activeClients = new(16, 16);
    private readonly Dictionary<Guid, DateTimeOffset> _lastIdleLogAt = [];
    private readonly HashSet<string> _pendingArchive = [];
    private PairingSession? _session;
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private ServiceDiscovery? _discovery;
    private string? _advertisedAddresses;
    private bool _disposed;
    public int ListeningPort { get; private set; }
    public event Action<string>? StatusChanged;
    public event Action<PairedPhone>? PhoneConfirmed;
    public event Action<PairedPhone>? PhoneAddressChanged;
    public event Action<PairedPhone>? LegacyPhoneDetected;
    public event Action<PairedPhone>? SecurePhoneDetected;
    public event Action<Guid>? PairingRevoked;
    public LiveBatteryCache LiveBattery { get; } = new();
    public event Action<PairedPhone, bool>? LiveBatteryRequested;
    public Func<PairedPhone, byte[]>? SupportReport { get; set; }
    public Action<string>? Audit { get; set; }

    public TransferServer(CompanionState state, int? preferredPort = null)
    {
        _state = state;
        _cloudSharing.Audit = message => StatusChanged?.Invoke(message);
        _preferredPort = preferredPort ?? PreferredPort;
    }

    public void Revoke(PairedPhone phone)
    {
        Guid revokedId;
        lock (_gate)
        {
            lock (_state)
            {
                var current = _state.Phones.FirstOrDefault(p =>
                    p.PhysicalDeviceId == phone.PhysicalDeviceId
                );
                if (current is null)
                    return;
                revokedId = current.PhysicalDeviceId;
                _state.Phones.Remove(current);
                _state.RevokedPhones.RemoveAll(p => p.PhysicalDeviceId == current.PhysicalDeviceId);
                _state.RevokedPhones.Add(current);
                try
                {
                    StateStore.Save(_state);
                }
                catch
                {
                    _state.RevokedPhones.Remove(current);
                    _state.Phones.Add(current);
                    throw;
                }
            }
        }
        PairingRevoked?.Invoke(revokedId);
    }

    public void Start()
    {
        if (_listener is not null)
            return;
        SocketException? bindError = null;
        var candidates = new[] { _state.TransferPort, _preferredPort, 0 }
            .Where(port => port is >= 0 and <= 65535)
            .Select(port => port!.Value)
            .Distinct();
        foreach (var candidate in candidates)
        {
            var listener = new TcpListener(IPAddress.Any, candidate);
            try
            {
                listener.Start(20);
                _listener = listener;
                ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                break;
            }
            catch (SocketException error)
                when (error.SocketErrorCode
                        is SocketError.AccessDenied
                            or SocketError.AddressAlreadyInUse
                )
            {
                listener.Stop();
                bindError = error;
                StatusChanged?.Invoke(
                    $"Transfer port {candidate} unavailable ({error.SocketErrorCode}); trying another port."
                );
            }
        }
        if (_listener is null)
            throw new IOException("No available port for encrypted transfer.", bindError);
        lock (_state)
        {
            if (_state.TransferPort != ListeningPort)
            {
                _state.TransferPort = ListeningPort;
                try
                {
                    StateStore.Save(_state);
                }
                catch (Exception error)
                {
                    StatusChanged?.Invoke("Transfer port could not be saved: " + error.Message);
                }
            }
        }
        _lifetime = new CancellationTokenSource();
        _ = AcceptLoopAsync(_lifetime.Token);
        NetworkChange.NetworkAddressChanged += NetworkAddressChanged;
        if (OperatingSystem.IsWindows())
            SystemEvents.PowerModeChanged += PowerModeChanged;
        AdvertiseCurrentAddresses();
        StatusChanged?.Invoke($"Encrypted transfer server listening on port {ListeningPort}.");
    }

    private void NetworkAddressChanged(object? sender, EventArgs args) =>
        Task.Run(AdvertiseCurrentAddresses);

    private void PowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume)
            _ = Task.Run(() => AdvertiseCurrentAddresses(force: true));
    }

    private void AdvertiseCurrentAddresses() => AdvertiseCurrentAddresses(force: false);

    public void AnnounceQueuedFiles() => AdvertiseCurrentAddresses(force: true);

    private void AdvertiseCurrentAddresses(bool force)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var (addresses, tailnet) = DiscoverAddresses();
            var signature = string.Join(",", addresses) + "|" + tailnet;
            if (!force && _advertisedAddresses == signature)
                return;
            try
            {
                // 破棄と同時にキャッシュ署名を必ずクリアし、一時断後に同一 IP を再取得しても再広告できるようにする
                _discovery?.Dispose();
                _discovery = null;
                _advertisedAddresses = null;
                if (addresses.Length == 0 && tailnet is null)
                    return;
                _discovery = new ServiceDiscovery();
                var profile = new ServiceProfile(
                    Upper(_state.HostId),
                    "_mochilog._tcp",
                    (ushort)ListeningPort,
                    addresses.Select(IPAddress.Parse)
                );
                profile.AddProperty("v", "1");
                profile.AddProperty("port", ListeningPort.ToString());
                profile.AddProperty("ipv4", string.Join(",", addresses));
                if (tailnet is not null)
                {
                    profile.AddProperty("tailnet", tailnet);
                    profile.AddProperty("tailnetPort", ListeningPort.ToString());
                }
                _discovery.Advertise(profile);
                _discovery.Announce(profile);
                _advertisedAddresses = signature;
                StatusChanged?.Invoke("Network address changed; local discovery was updated.");
            }
            catch (Exception error)
            {
                _discovery?.Dispose();
                _discovery = null;
                _advertisedAddresses = null;
                StatusChanged?.Invoke("Local discovery: " + error.Message);
            }
        }
    }

    public PairingInvitation BeginPairing(ConnectedDevice device)
    {
        if (_listener is null)
            throw new InvalidOperationException("Encrypted transfer server is not running.");
        if (string.IsNullOrWhiteSpace(device.Model))
            throw new InvalidOperationException(
                "A trusted device model is required before creating a pairing QR."
            );
        var privateKey = new X25519PrivateKeyParameters(new SecureRandom());
        var publicKey = new byte[32];
        privateKey.GeneratePublicKey().Encode(publicKey, 0);
        var host = _state.HostId;
        var sessionId = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        var (addresses, tailnet) = DiscoverAddresses();
        var fields = new Dictionary<string, string>
        {
            ["v"] = "3",
            ["transfer"] = "3",
            ["platform"] = "windows",
            ["host"] = Upper(host),
            ["session"] = Upper(sessionId),
            ["model"] = device.Model,
            ["public"] = Convert.ToBase64String(publicKey),
            ["ipv4"] = string.Join(",", addresses),
            ["port"] = ListeningPort.ToString(),
        };
        PairedPhone? previouslyPaired;
        lock (_state)
            previouslyPaired = _state.Phones.FirstOrDefault(phone => phone.Udid == device.Udid);
        if (previouslyPaired is not null)
            fields["device"] = Upper(previouslyPaired.PhysicalDeviceId);
        if (tailnet is not null)
        {
            fields["tailnet"] = tailnet;
            fields["tailnetPort"] = ListeningPort.ToString();
        }
        var url =
            "mochilog-mac://pair?"
            + string.Join(
                "&",
                fields.Select(field =>
                    Uri.EscapeDataString(field.Key) + "=" + Uri.EscapeDataString(field.Value)
                )
            );
        var invitation = new PairingInvitation(host, sessionId, device.Model, code, url);
        lock (_gate)
        {
            _session = new PairingSession
            {
                Invitation = invitation,
                Device = device,
                PrivateKey = privateKey,
            };
        }
        Audit?.Invoke(
            $"PC pairing: QR invitation created; session={Upper(sessionId)}, lanRoutes={addresses.Length}, tailnet={tailnet is not null}"
        );
        return invitation;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(token);
                if (!_activeClients.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = HandleAsync(client, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception error)
            {
                StatusChanged?.Invoke("Listener: " + error.Message);
            }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken lifetime)
    {
        try
        {
            CancellationTokenSource timeout;
            try
            {
                timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            }
            catch (ObjectDisposedException)
            {
                client.Dispose();
                return;
            }
            using (client)
            using (timeout)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var phase = "request";
                try
                {
                    var stream = client.GetStream();
                    using var input = new MemoryStream(1024);
                    var readBuffer = new byte[4096];
                    var foundNewline = false;
                    while (input.Length < 32_768)
                    {
                        var remaining = 32_768 - (int)input.Length;
                        var readCount = await stream.ReadAsync(
                            readBuffer.AsMemory(0, Math.Min(readBuffer.Length, remaining)),
                            timeout.Token
                        );
                        if (readCount == 0)
                            return;
                        var newlineIndex = Array.IndexOf(readBuffer, (byte)10, 0, readCount);
                        if (newlineIndex >= 0)
                        {
                            if (newlineIndex > 0)
                                input.Write(readBuffer, 0, newlineIndex);
                            foundNewline = true;
                            break;
                        }
                        input.Write(readBuffer, 0, readCount);
                    }
                    if (!foundNewline || input.Length >= 32_768)
                        return;
                    using var json = JsonDocument.Parse(
                        input.GetBuffer().AsMemory(0, (int)input.Length)
                    );
                    var root = json.RootElement;
                    var remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                    var peer =
                        remoteAddress?.IsIPv4MappedToIPv6 == true
                            ? remoteAddress.MapToIPv4().ToString()
                            : remoteAddress?.ToString();
                    if (
                        root.TryGetProperty("type", out var type)
                        && type.GetString() is "pair-init" or "pair-confirm"
                    )
                    {
                        phase = "pairing";
                        var response = Pair(root, peer);
                        if (response is not null)
                        {
                            await stream.WriteAsync(response, timeout.Token);
                            await stream.WriteAsync(NewLineBytes, timeout.Token);
                        }
                        return;
                    }
                    if (type.ValueKind == JsonValueKind.String && type.GetString() == "unpair")
                    {
                        phase = "revocation";
                        var response = RevokeFromPhone(root);
                        if (response is not null)
                        {
                            await stream.WriteAsync(response, timeout.Token);
                            await stream.WriteAsync(NewLineBytes, timeout.Token);
                        }
                        return;
                    }
                    var preparedAt = System.Diagnostics.Stopwatch.StartNew();
                    phase = "prepare";
                    var packet = Pull(root, peer);
                    if (packet is not null)
                    {
                        var prepareMs = preparedAt.ElapsedMilliseconds;
                        var requestId = Get(root, "nonce") ?? "control";
                        var recipient = Get(root, "physicalDeviceID") ?? "control";
                        var sent = 0;
                        var started = System.Diagnostics.Stopwatch.StartNew();
                        var lastProgress = 0L;
                        try
                        {
                            // Pull() が 25 秒を超えた場合でも既に期限切れの timeout.Token を渡さず、サーバー寿命 lifetime を渡す
                            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                            phase = "write";
                            await TransferWriteLoop.WriteAsync(
                                stream,
                                packet,
                                TimeSpan.FromSeconds(25),
                                lifetime,
                                count =>
                                {
                                    sent = count;
                                    if (started.ElapsedMilliseconds - lastProgress >= 30000)
                                    {
                                        lastProgress = started.ElapsedMilliseconds;
                                        StatusChanged?.Invoke(
                                            $"Transfer trace: write progress request={requestId}, recipient={recipient}, bytes={sent}/{packet.Length}, elapsedMs={started.ElapsedMilliseconds}"
                                        );
                                    }
                                }
                            );
                        }
                        finally
                        {
                            StatusChanged?.Invoke(
                                $"Transfer trace: write request={requestId}, recipient={recipient}, bytes={sent}/{packet.Length}, prepareMs={prepareMs}, writeMs={started.ElapsedMilliseconds}; TCP write only; application processing not confirmed"
                            );
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    Audit?.Invoke(
                        $"Transfer stopped: phase={phase}, reason={(lifetime.IsCancellationRequested ? "server-shutdown" : "idle-or-request-timeout")}"
                    );
                    StatusChanged?.Invoke("Transfer timed out.");
                }
                catch (Exception error)
                {
                    Audit?.Invoke(
                        $"Transfer failed: phase={phase}, type={error.GetType().Name}, code=0x{error.HResult:X8}"
                    );
                    StatusChanged?.Invoke("Transfer rejected: " + error.Message);
                }
            }
        }
        finally
        {
            _activeClients.Release();
        }
    }

    private void AuditPairing(PairingSession session, string result)
    {
        if (session.AuditEvents++ >= 32)
            return;
        Audit?.Invoke(
            $"PC pairing: server session={Upper(session.Invitation.SessionId)}, result={result}"
        );
    }

    private byte[]? Pair(JsonElement request, string? peer = null)
    {
        if (!Guid.TryParse(Get(request, "sessionID"), out var sessionId))
            return null;
        lock (_gate)
        {
            var session = _session;
            if (session is null || session.Invitation.SessionId != sessionId)
                return null;
            if (
                !Guid.TryParse(Get(request, "physicalDeviceID"), out var physicalId)
                || physicalId == Guid.Empty
            )
            {
                AuditPairing(session, "invalid-device-identity");
                return null;
            }
            if (!TryBase64(Get(request, "clientPublicKey"), 32, out var clientPublic))
            {
                AuditPairing(session, "invalid-client-public-key");
                return null;
            }
            if (
                session.ExpiresAt < DateTimeOffset.UtcNow
                || Get(request, "version") != "3"
                || _state.Phones.Any(phone =>
                    phone.Udid == session.Device.Udid && phone.PhysicalDeviceId != physicalId
                )
                || session.PhysicalDeviceId != Guid.Empty && session.PhysicalDeviceId != physicalId
                || session.PublicKey is not null
                    && !CryptographicOperations.FixedTimeEquals(session.PublicKey, clientPublic)
            )
            {
                var reason =
                    session.ExpiresAt < DateTimeOffset.UtcNow ? "session-expired"
                    : Get(request, "version") != "3" ? "unsupported-protocol"
                    : session.PublicKey is not null
                    && !CryptographicOperations.FixedTimeEquals(session.PublicKey, clientPublic)
                        ? "client-public-key-changed"
                    : "device-identity-conflict";
                AuditPairing(session, reason);
                return null;
            }
            if (session.Secret is null)
            {
                var shared = new byte[32];
                try
                {
                    session.PrivateKey.GenerateSecret(
                        new X25519PublicKeyParameters(clientPublic, 0),
                        shared,
                        0
                    );
                }
                catch (Exception error)
                    when (error is ArgumentException or InvalidOperationException)
                {
                    AuditPairing(session, "key-agreement-failed");
                    return null;
                }
                session.Secret = Hkdf(
                    shared,
                    Encoding.UTF8.GetBytes(Upper(sessionId)),
                    Encoding.UTF8.GetBytes(
                        $"MochiLog pair v3|{Upper(_state.HostId)}|{Upper(physicalId)}"
                    )
                );
                session.PublicKey = clientPublic;
                session.PhysicalDeviceId = physicalId;
                CryptographicOperations.ZeroMemory(shared);
            }
            if (Get(request, "type") == "pair-init")
            {
                AuditPairing(session, "challenge-created");
                return JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        type = "pair-challenge",
                        sessionID = Upper(sessionId),
                        proof = Mac(session.Secret, $"pair-challenge|{Upper(sessionId)}"),
                    }
                );
            }
            if (
                session.Attempts >= 3
                || !TryHex(Get(request, "confirmationMAC"), out var supplied)
                || !CryptographicOperations.FixedTimeEquals(
                    supplied,
                    Hmac(
                        session.Secret,
                        $"pair-confirm|{Upper(sessionId)}|{session.Invitation.Code}"
                    )
                )
            )
            {
                session.Attempts++;
                AuditPairing(session, "confirmation-rejected");
                return null;
            }
            if (!session.Confirmed)
            {
                var phone = new PairedPhone
                {
                    Udid = session.Device.Udid,
                    Name = session.Device.Name,
                    Model = session.Device.Model,
                    PhysicalDeviceId = physicalId,
                    Secret = session.Secret,
                    LastKnownAddress = ValidPeerAddress(peer) ? peer : null,
                };
                lock (_state)
                {
                    var previousPhones = _state.Phones.ToList();
                    var previousRevoked = _state.RevokedPhones.ToList();
                    var hadSecure = _state.SecureTransferPhones.Contains(phone.PhysicalDeviceId);
                    _state.Phones.RemoveAll(existing =>
                        existing.Udid == phone.Udid
                        || existing.PhysicalDeviceId == phone.PhysicalDeviceId
                    );
                    _state.RevokedPhones.RemoveAll(existing =>
                        existing.PhysicalDeviceId == phone.PhysicalDeviceId
                    );
                    _state.Phones.Add(phone);
                    _state.SecureTransferPhones.Remove(phone.PhysicalDeviceId);
                    try
                    {
                        StateStore.Save(_state);
                    }
                    catch
                    {
                        // 永続化に失敗した場合はメモリ上の状態も元のスナップショットへロールバックする
                        _state.Phones.Clear();
                        _state.Phones.AddRange(previousPhones);
                        _state.RevokedPhones.Clear();
                        _state.RevokedPhones.AddRange(previousRevoked);
                        if (hadSecure)
                            _state.SecureTransferPhones.Add(phone.PhysicalDeviceId);
                        AuditPairing(session, "save-credentials-failed");
                        throw;
                    }
                }
                session.Confirmed = true;
                AuditPairing(session, "confirmed-credentials-saved");
                PhoneConfirmed?.Invoke(phone);
            }
            return JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    type = "pair-complete",
                    sessionID = Upper(sessionId),
                    proof = Mac(session.Secret, $"pair-complete|{Upper(sessionId)}"),
                }
            );
        }
    }

    private byte[]? RevokeFromPhone(JsonElement request)
    {
        if (
            Get(request, "version") != "1"
            || !Guid.TryParse(Get(request, "hostID"), out var hostId)
            || hostId != _state.HostId
            || !Guid.TryParse(Get(request, "physicalDeviceID"), out var physicalId)
            || !Guid.TryParse(Get(request, "nonce"), out var nonce)
            || !TryHex(Get(request, "proof"), out var supplied)
        )
            return null;
        lock (_gate)
        {
            PairedPhone? phone;
            bool isActivePhone;
            lock (_state)
            {
                phone = _state
                    .Phones.Concat(_state.RevokedPhones)
                    .FirstOrDefault(p => p.PhysicalDeviceId == physicalId);
                isActivePhone = phone is not null && _state.Phones.Contains(phone);
            }
            if (phone is null)
                return null;
            var identity = $"{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}";
            if (
                !CryptographicOperations.FixedTimeEquals(
                    supplied,
                    Hmac(phone.Secret, $"unpair|v1|{identity}")
                )
            )
                return null;
            if (isActivePhone)
                Revoke(phone);
            return JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    type = "unpair-ack",
                    nonce = Upper(nonce),
                    proof = Mac(phone.Secret, $"unpair-ack|v1|{identity}"),
                }
            );
        }
    }

    private byte[]? Pull(JsonElement request, string? peer = null)
    {
        if (Get(request, "version") == "3")
        {
            if (
                !Guid.TryParse(Get(request, "hostID"), out var outerHost)
                || outerHost != _state.HostId
                || !Guid.TryParse(Get(request, "physicalDeviceID"), out var outerPhysical)
                || !Guid.TryParse(Get(request, "nonce"), out var outerNonce)
                || !request.TryGetProperty("issuedAt", out var issuedField)
                || !issuedField.TryGetInt64(out var issuedAt)
                || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (double)issuedAt) > 300
                || !TryBase64UpTo(Get(request, "box"), 24_576, out var box)
                || box.Length < 28
            )
                return null;
            lock (_gate)
            {
                PairedPhone? device;
                lock (_state)
                    device = _state
                        .Phones.Concat(_state.RevokedPhones)
                        .FirstOrDefault(p => p.PhysicalDeviceId == outerPhysical);
                if (device is null)
                    return null;
                var plain = new byte[box.Length - 28];
                var context = Encoding.UTF8.GetBytes(
                    $"v3|request|{Upper(outerHost)}|{Upper(outerPhysical)}|{Upper(outerNonce)}|{issuedAt}"
                );
                try
                {
                    using var aes = new AesGcm(device.Secret, 16);
                    aes.Decrypt(
                        box.AsSpan(0, 12),
                        box.AsSpan(12, plain.Length),
                        box.AsSpan(12 + plain.Length, 16),
                        plain,
                        context
                    );
                }
                catch (CryptographicException)
                {
                    return null;
                }
                using var inner = JsonDocument.Parse(plain);
                var body = inner.RootElement;
                if (
                    Get(body, "version") != "2"
                    || !Guid.TryParse(Get(body, "hostID"), out var innerHost)
                    || innerHost != outerHost
                    || !Guid.TryParse(Get(body, "physicalDeviceID"), out var innerPhysical)
                    || innerPhysical != outerPhysical
                    || !Guid.TryParse(Get(body, "nonce"), out var innerNonce)
                    || innerNonce != outerNonce
                )
                    return null;
                return PullV2(body, peer, secure: true);
            }
        }
        return PullV2(request, peer, secure: false);
    }

    private readonly CloudLogSharing _cloudSharing = new();

    private sealed class PreparationTrace(Action<string> record, string context) : IDisposable
    {
        private readonly System.Diagnostics.Stopwatch started =
            System.Diagnostics.Stopwatch.StartNew();

        public void Dispose() =>
            record($"Transfer trace: prepared {context}, elapsedMs={started.ElapsedMilliseconds}");
    }

    private byte[]? PullV2(JsonElement request, string? peer, bool secure)
    {
        if (
            Get(request, "version") != "2"
            || !Guid.TryParse(Get(request, "hostID"), out var hostId)
            || hostId != _state.HostId
            || !Guid.TryParse(Get(request, "physicalDeviceID"), out var physicalId)
            || !Guid.TryParse(Get(request, "nonce"), out var nonce)
            || !TryHex(Get(request, "mac"), out var supplied)
        )
            return null;
        lock (_gate)
        {
            PairedPhone? phone;
            var now = DateTimeOffset.UtcNow;
            lock (_state)
            {
                phone = _state
                    .Phones.Concat(_state.RevokedPhones)
                    .FirstOrDefault(p => p.PhysicalDeviceId == physicalId);
                if (phone is null)
                    return null;
                if (_state.SecureTransferPhones.Contains(physicalId) && !secure)
                    return null;
                if (_state.UsedRequestNonces.ContainsKey(nonce))
                    return null;
            }
            var ack = Get(request, "ack") ?? "";
            var message = $"v2|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}|{ack}";
            var backgroundNotice =
                Get(request, "presence") == "background"
                && ack.Length == 0
                && CryptographicOperations.FixedTimeEquals(
                    supplied,
                    Hmac(
                        phone.Secret,
                        $"v2|background|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}"
                    )
                );
            if (
                !backgroundNotice
                && !CryptographicOperations.FixedTimeEquals(supplied, Hmac(phone.Secret, message))
            )
                return null;
            if (!secure)
                LegacyPhoneDetected?.Invoke(phone);
            else
                SecurePhoneDetected?.Invoke(phone);
            bool isRevoked;
            var routeChanged = false;
            lock (_state)
            {
                foreach (
                    var expired in _state
                        .UsedRequestNonces.Where(n => now - n.Value > TimeSpan.FromMinutes(10))
                        .Select(n => n.Key)
                        .ToArray()
                )
                    _state.UsedRequestNonces.Remove(expired);
                _state.UsedRequestNonces[nonce] = now;
                var newlyUpgraded = secure && _state.SecureTransferPhones.Add(physicalId);
                try
                {
                    StateStore.Save(_state);
                }
                catch
                {
                    _state.UsedRequestNonces.Remove(nonce);
                    if (newlyUpgraded)
                        _state.SecureTransferPhones.Remove(physicalId);
                    return null;
                }
                isRevoked = _state.RevokedPhones.Contains(phone);
                if (!isRevoked && ValidPeerAddress(peer) && phone.LastKnownAddress != peer)
                {
                    phone.LastKnownAddress = peer;
                    StateStore.Save(_state);
                    routeChanged = true;
                }
            }
            if (isRevoked)
            {
                if (backgroundNotice)
                    return null;
                return EncryptControl(
                    phone.Secret,
                    hostId,
                    physicalId,
                    nonce,
                    JsonSerializer.SerializeToUtf8Bytes(new { type = "unpair" })
                );
            }
            if (
                secure
                && Get(request, "diagnosticAddressVersion") == "1"
                && Get(request, "diagnosticAddresses") is { } hints
                && DiagnosticRoutes.ReceiveHints(hints, physicalId, now)
            )
                routeChanged = true;
            // Notify once, after both updates. Starting collection before the
            // sealed LAN hints are installed can race back to the old peer IP.
            if (routeChanged)
                PhoneAddressChanged?.Invoke(phone);
            if (backgroundNotice)
                return null;
            if (
                Get(request, "presence") == "foreground"
                && TryHex(Get(request, "presenceMAC"), out var presence)
                && CryptographicOperations.FixedTimeEquals(
                    presence,
                    Hmac(phone.Secret, $"presence|{Upper(nonce)}|foreground")
                )
                && phone.ConfirmedAt is null
            )
            {
                lock (_state)
                {
                    phone.ConfirmedAt = now;
                    StateStore.Save(_state);
                }
                PhoneConfirmed?.Invoke(phone);
            }
            PairedPhone[] SnapshotPhones()
            {
                lock (_state)
                    return _state.Phones.ToArray();
            }
            using var preparationTrace = Get(request, "liveBatteryVersion") is null
                ? new PreparationTrace(
                    message => StatusChanged?.Invoke(message),
                    $"request={nonce:D}, recipient={physicalId:D}, cloudPolicy={Get(request, "cloudSharingOnly") is not null}"
                )
                : null;
            if (
                Get(request, "localDiagnosticsPairing") is null
                && (
                    Get(request, "liveBatteryVersion") is null
                    || Get(request, "liveBatterySharedVersion") == "1"
                )
            )
                _cloudSharing.Update(
                    physicalId,
                    secure && Get(request, "cloudSharingVersion") == "1"
                        ? Get(request, "cloudSharingScope")
                        : null,
                    now
                );
            if (Get(request, "localDiagnosticsPairing") is not null)
            {
                if (
                    !secure
                    || Get(request, "localDiagnosticsPairing") != "1"
                    || ack.Length != 0
                    || Get(request, "offerToken") is not null
                )
                    return null;
                return EncryptLog(
                    phone.Secret,
                    hostId,
                    physicalId,
                    nonce,
                    "",
                    LocalDiagnosticsPairing.Control(phone)
                );
            }
            if (Get(request, "cloudSharingOnly") is not null)
            {
                if (
                    !secure
                    || Get(request, "cloudSharingOnly") != "1"
                    || Get(request, "cloudSharingVersion") != "1"
                    || ack.Length != 0
                    || Get(request, "offerToken") is not null
                )
                    return null;
                var phonesSnapshot = SnapshotPhones();
                var pending = _cloudSharing.Next(physicalId, phonesSnapshot, now) is not null;
                var control = new Dictionary<string, string>
                {
                    ["type"] = "cloud-sharing-policy",
                    ["cloudSharingVersion"] = "1",
                    ["pending"] = pending ? "true" : "false",
                };
                if (
                    Get(request, "logSourceIdentityVersion") == "1"
                    && _cloudSharing.Scope(physicalId, now) is { } identityScope
                )
                {
                    var models = phonesSnapshot
                        .Where(p =>
                            _cloudSharing.Scope(p.PhysicalDeviceId, now) == identityScope
                        )
                        .Take(64)
                        .ToDictionary(p => p.PhysicalDeviceId.ToString("D"), p => p.Model);
                    control["sourceModels"] = JsonSerializer.Serialize(models);
                    StatusChanged?.Invoke(
                        $"Import identity policy: recipient={physicalId:D}, authenticatedModels={models.Count}"
                    );
                }
                var policy = JsonSerializer.SerializeToUtf8Bytes(control);
                return EncryptLog(phone.Secret, hostId, physicalId, nonce, "", policy);
            }
            if (Get(request, "liveBatteryVersion") is not null)
            {
                if (!secure || Get(request, "liveBatteryVersion") != "1" || ack.Length != 0)
                    return null;
                var scope = _cloudSharing.Scope(physicalId, now);
                var allowed = SnapshotPhones()
                    .Where(source =>
                        source.PhysicalDeviceId == physicalId
                        || (
                            Get(request, "liveBatterySharedVersion") == "1"
                            && scope is not null
                            && _cloudSharing.Scope(source.PhysicalDeviceId, now) == scope
                        )
                    )
                    .Take(64)
                    .ToArray();
                var sourceId = physicalId;
                if (
                    Get(request, "liveBatterySourceID") is { } requested
                    && !Guid.TryParse(requested, out sourceId)
                )
                    return null;
                var source = allowed.FirstOrDefault(p => p.PhysicalDeviceId == sourceId);
                if (source is null)
                    return null;
                var data = LiveBattery.ResponseDictionary(
                    sourceId,
                    Get(request, "liveBatteryRevision"),
                    Get(request, "liveBatteryDetailsVersion") == "1",
                    Get(request, "liveBatteryDetailsRevision")
                );
                if (Get(request, "liveBatterySharedVersion") == "1")
                {
                    data["sharedVersion"] = 1;
                    data["sourcePhysicalDeviceID"] = Upper(sourceId);
                    data["scope"] = scope ?? "";
                    data["sources"] = allowed
                        .Select(p => new
                        {
                            physicalDeviceID = Upper(p.PhysicalDeviceId),
                            model = p.Model,
                        })
                        .ToArray();
                }
                var control = JsonSerializer.SerializeToUtf8Bytes(data);
                LiveBatteryRequested?.Invoke(source, Get(request, "liveBatteryRefresh") == "1");
                return EncryptControl(phone.Secret, hostId, physicalId, nonce, control);
            }

            if (
                Get(request, "clientDiagnosticsBox") is { } encoded
                && TryBase64UpTo(encoded, 8_256, out var diagnosticBox)
                && diagnosticBox.Length >= 28
            )
            {
                try
                {
                    var report = new byte[diagnosticBox.Length - 28];
                    var context = Encoding.UTF8.GetBytes(
                        $"v2|diagnostics|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}"
                    );
                    using var cipher = new AesGcm(phone.Secret, 16);
                    cipher.Decrypt(
                        diagnosticBox.AsSpan(0, 12),
                        diagnosticBox.AsSpan(12, report.Length),
                        diagnosticBox.AsSpan(12 + report.Length, 16),
                        report,
                        context
                    );
                    if (report.Length <= 8_192)
                    {
                        try
                        {
                            DebugArchiveSync.ReceivePhoneChunk(
                                report,
                                physicalId,
                                DebugArchiveSync.RetentionDays,
                                message => StatusChanged?.Invoke(message)
                            );
                        }
                        catch (Exception error)
                            when (error
                                    is IOException
                                        or JsonException
                                        or UnauthorizedAccessException
                            )
                        {
                            StatusChanged?.Invoke(
                                "Phone debug archive could not be saved: " + error.Message
                            );
                        }
                        lock (_state)
                        {
                            _state.PhoneDiagnostics[Upper(physicalId)] = report;
                            StateStore.Save(_state);
                        }
                    }
                }
                catch (CryptographicException)
                {
                    return null;
                }
            }
            if (
                TryHex(Get(request, "dailyResumeMAC"), out var resumeMac)
                && CryptographicOperations.FixedTimeEquals(
                    resumeMac,
                    Hmac(
                        phone.Secret,
                        $"daily-resume|v1|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}"
                    )
                )
            )
            {
                lock (_state)
                {
                    phone.AutomaticPauseUntil = null;
                    StateStore.Save(_state);
                }
                StatusChanged?.Invoke(
                    $"{phone.Name}: automatic collection resumed; "
                        + $"trigger=authenticated mobile request at {DateTimeOffset.Now:O}"
                );
                var control = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        type = "daily-resume-ack",
                        cloudSharingVersion = "1",
                        reimportRepairVersion = "1",
                        dualCellRepairVersion = "1",
                    }
                );
                return EncryptControl(phone.Secret, hostId, physicalId, nonce, control);
            }
            if (secure && Get(request, "reimportRepairVersion") == "1")
            {
                try
                {
                    var repairQueued = BatteryLogStorage.RequeueArchiveForRepairIfNeeded(phone, "1");
                    if (repairQueued > 0)
                        StatusChanged?.Invoke(
                            $"{phone.Name}: queued {repairQueued} archived log(s) for automatic reimport repair"
                        );
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusChanged?.Invoke("Archive repair deferred: " + error.Message);
                }
            }
            if (secure && Get(request, "dualCellRepairVersion") == "1")
            {
                try
                {
                    var repairQueued = BatteryLogStorage.RequeueArchiveForDualCellRepairIfNeeded(
                        phone,
                        "2"
                    );
                    if (repairQueued > 0)
                        StatusChanged?.Invoke(
                            $"{phone.Name}: queued {repairQueued} archived log(s) for automatic dual-cell repair"
                        );
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusChanged?.Invoke("Dual-cell archive repair deferred: " + error.Message);
                }
            }
            var hasPendingBeforePause = Directory.Exists(QueuePath(phone))
                && new[] { "Host", "Watch" }.Any(kind =>
                {
                    var dir = Path.Combine(QueuePath(phone), kind);
                    return Directory.Exists(dir)
                        && Directory.EnumerateFiles(
                                dir,
                                "Analytics-*.ips.ca.synced",
                                SearchOption.AllDirectories
                            )
                            .Any();
                });
            if (
                !hasPendingBeforePause
                && Get(request, "dailyPauseUntil") is { } untilText
                && long.TryParse(untilText, out var untilSeconds)
                && untilSeconds > now.ToUnixTimeSeconds()
                && untilSeconds <= now.AddHours(26).ToUnixTimeSeconds()
                && TryHex(Get(request, "dailyPauseMAC"), out var pauseMac)
                && CryptographicOperations.FixedTimeEquals(
                    pauseMac,
                    Hmac(
                        phone.Secret,
                        $"daily-pause|v1|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}|{untilText}"
                    )
                )
            )
            {
                lock (_state)
                {
                    phone.AutomaticPauseUntil = DateTimeOffset.FromUnixTimeSeconds(untilSeconds);
                    StateStore.Save(_state);
                }
                StatusChanged?.Invoke(
                    $"{phone.Name}: automatic collection stopped; "
                        + $"trigger=confirmed daily receipt; resume={phone.AutomaticPauseUntil.Value.ToLocalTime():O}"
                );
                var control = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        type = "daily-pause-ack",
                        cloudSharingVersion = "1",
                        reimportRepairVersion = "1",
                        dualCellRepairVersion = "1",
                        until = untilText,
                    }
                );
                return EncryptControl(phone.Secret, hostId, physicalId, nonce, control);
            }
            if (ack.StartsWith("Shared::", StringComparison.Ordinal))
            {
                var file = _cloudSharing.Resolve(ack, physicalId, SnapshotPhones(), now);
                if (file is not null)
                {
                    _cloudSharing.Acknowledge(ack, file, physicalId);
                    StatusChanged?.Invoke(
                        $"Cloud sharing: ACK request={nonce:D}, recipient={physicalId:D}, file={CloudLogSharing.DebugLabel(ack)}; source queue protected"
                    );
                }
            }
            else if (!string.IsNullOrEmpty(ack) && ValidToken(ack))
            {
                var file = Path.Combine(
                    QueuePath(phone),
                    ack.Replace("::", Path.DirectorySeparatorChar.ToString())
                );
                if (File.Exists(file))
                {
                    AcknowledgeOwnFile(file, phone, ack);
                }
            }
            // Only completed, classified files are transferable. A batch
            // collector may be writing into .staging-* under this queue.
            var queueRoot = QueuePath(phone);
            List<string> PendingFiles() =>
                new[] { "Host", "Watch" }
                    .SelectMany(kind =>
                        Directory.Exists(Path.Combine(queueRoot, kind))
                            ? Directory.EnumerateFiles(
                                Path.Combine(queueRoot, kind),
                                "Analytics-*.ips.ca.synced",
                                SearchOption.AllDirectories
                            )
                            : []
                    )
                    .Order(StringComparer.Ordinal)
                    .ToList();
            var offerEnabled =
                Get(request, "offerVersion") == "1"
                && TryHex(Get(request, "offerMAC"), out var offerMac)
                && CryptographicOperations.FixedTimeEquals(
                    offerMac,
                    Hmac(
                        phone.Secret,
                        $"file-offer|v1|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}"
                    )
                );
            if (Get(request, "offerVersion") == "1" && !offerEnabled)
                StatusChanged?.Invoke(
                    $"{phone.Name}: preflight rejected; capability authentication failed"
                );
            if (
                offerEnabled
                && Get(request, "offerToken") is not null
                && (
                    Get(request, "offerDigest") is null
                    || Get(request, "offerDecision") is null
                    || Get(request, "offerDecisionMAC") is null
                )
            )
                StatusChanged?.Invoke(
                    $"{phone.Name}: preflight decision rejected; incomplete fields"
                );
            if (
                offerEnabled
                && Get(request, "offerToken") is { } offeredToken
                && Get(request, "offerDigest") is { } offeredDigest
                && Get(request, "offerDecision") is { } decision
                && decision is "have" or "send"
                && (ValidToken(offeredToken) || CloudLogSharing.Parse(offeredToken) is not null)
                && TryHex(offeredDigest, out _)
                && TryHex(Get(request, "offerDecisionMAC"), out var decisionMac)
                && CryptographicOperations.FixedTimeEquals(
                    decisionMac,
                    Hmac(
                        phone.Secret,
                        $"file-decision|v1|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}|{offeredToken}|{offeredDigest}|{decision}"
                    )
                )
            )
            {
                var sharedOffer = offeredToken.StartsWith("Shared::", StringComparison.Ordinal);
                var offeredFile = sharedOffer
                    ? (
                        secure && Get(request, "logSourceIdentityVersion") == "1"
                            ? _cloudSharing.Resolve(offeredToken, physicalId, SnapshotPhones(), now)
                            : null
                    )
                    : Path.Combine(
                        queueRoot,
                        offeredToken.Replace("::", Path.DirectorySeparatorChar.ToString())
                    );
                byte[]? offeredBytes = null;
                string? offeredHash = null;
                if (offeredFile is not null)
                {
                    try
                    {
                        using var stream = OpenTransferLog(offeredFile);
                        if (decision == "have")
                            offeredHash = Convert.ToHexStringLower(SHA256.HashData(stream));
                        else
                        {
                            offeredBytes = ReadTransferLog(stream);
                            offeredHash = Convert.ToHexStringLower(SHA256.HashData(offeredBytes));
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        StatusChanged?.Invoke("Preflight read deferred: " + error.Message);
                    }
                }
                if (offeredHash is not null)
                {
                    // .force-resend controls only the source device's own queue.
                    var forced = !sharedOffer && File.Exists(offeredFile + ".force-resend");
                    if (decision == "have")
                    {
                        if (offeredHash == offeredDigest && !forced)
                        {
                            if (sharedOffer)
                                _cloudSharing.Acknowledge(offeredToken, offeredFile!, physicalId);
                            else
                            {
                                AcknowledgeOwnFile(offeredFile!, phone, offeredToken);
                            }
                            StatusChanged?.Invoke(
                                $"{phone.Name}: preflight decision=have, action=skip {CloudLogSharing.DebugLabel(offeredToken)}; SHA-256 {offeredDigest[..12]}"
                            );
                        }
                        else
                            StatusChanged?.Invoke(
                                $"{phone.Name}: preflight decision={decision} not applied for {CloudLogSharing.DebugLabel(offeredToken)}; {(offeredHash != offeredDigest ? "digest changed" : "manual resend overrides skip")}; offering current file"
                            );
                    }
                    else
                    {
                        var bytes = offeredBytes!;
                        if (offeredHash == offeredDigest)
                        {
                            StatusChanged?.Invoke(
                                $"{phone.Name}: preflight decision=send, action=transfer {CloudLogSharing.DebugLabel(offeredToken)}; SHA-256 {offeredDigest[..12]}; bytes={bytes.Length}"
                            );
                            return EncryptLog(
                                phone.Secret,
                                hostId,
                                physicalId,
                                nonce,
                                offeredToken,
                                bytes
                            );
                        }
                        StatusChanged?.Invoke(
                            $"{phone.Name}: preflight decision={decision} not applied for {CloudLogSharing.DebugLabel(offeredToken)}; digest changed; offering current file"
                        );
                    }
                }
                else
                    StatusChanged?.Invoke(
                        $"{phone.Name}: preflight decision rejected for {CloudLogSharing.DebugLabel(offeredToken)}; queue file missing or too large"
                    );
            }
            else if (
                offerEnabled
                && Get(request, "offerToken") is { } rejectedToken
                && Get(request, "offerDigest") is not null
                && Get(request, "offerDecision") is not null
            )
                StatusChanged?.Invoke(
                    $"{phone.Name}: preflight decision rejected for {CloudLogSharing.DebugLabel(rejectedToken)}; authentication or token invalid"
                );
            var ownPending = PendingFiles();
            string? own = null;
            string? digest = null;
            byte[]? ownContent = null;
            long nextLength = 0;
            foreach (var candidate in ownPending)
            {
                var candidateToken = QueueToken(queueRoot, candidate);
                try
                {
                    if (!ValidToken(candidateToken))
                        throw new IOException("Invalid queue token");
                    var key = Upper(phone.PhysicalDeviceId) + "|" + candidateToken;
                    bool delivered;
                    lock (_state)
                        delivered = _state.Delivered.Contains(key);
                    if (_pendingArchive.Contains(key)
                        || (delivered && !File.Exists(candidate + ".force-resend")))
                    {
                        AcknowledgeOwnFile(candidate, phone, candidateToken);
                        continue;
                    }
                    using var stream = OpenTransferLog(candidate);
                    nextLength = stream.Length;
                    if (offerEnabled)
                        digest = Convert.ToHexStringLower(SHA256.HashData(stream));
                    else
                        ownContent = ReadTransferLog(stream);
                    own = candidate;
                    break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusChanged?.Invoke($"Transfer skipped {Path.GetFileName(candidate)}: {error.Message}");
                }
            }
            var phonesForSharing = SnapshotPhones();
            var shared =
                own is null
                && secure
                && Get(request, "cloudSharingVersion") == "1"
                && Get(request, "logSourceIdentityVersion") == "1"
                && offerEnabled
                    ? _cloudSharing.Next(physicalId, phonesForSharing, now)
                    : null;
            var next = own ?? shared?.File;
            var token = own is null ? shared?.Token ?? "" : QueueToken(queueRoot, own);
            if (shared is not null)
            {
                try
                {
                    using var stream = OpenTransferLog(shared.Value.File);
                    nextLength = stream.Length;
                    digest = Convert.ToHexStringLower(SHA256.HashData(stream));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusChanged?.Invoke("Shared queue entry unavailable: " + error.Message);
                    next = null;
                    token = "";
                }
            }
            if (offerEnabled && next is not null && digest is not null)
            {
                var forced = own is not null && File.Exists(next + ".force-resend");
                var isAutoRepair = own is not null && File.Exists(next + ".auto-repair");
                var remainingCount = own is not null ? ownPending.Count : 1;
                StatusChanged?.Invoke(
                    $"{phone.Name}: preflight offer {CloudLogSharing.DebugLabel(token)}; SHA-256 {digest[..12]}; bytes={nextLength}; forced={forced}; remaining={remainingCount}; repair={isAutoRepair}"
                );
                var sourceId = CloudLogSharing.Parse(token)?.Origin ?? physicalId;
                var sourceModel =
                    phonesForSharing.FirstOrDefault(p => p.PhysicalDeviceId == sourceId)?.Model ?? "";
                StatusChanged?.Invoke(
                    $"Import identity offer: source={sourceId:D}, recipient={physicalId:D}, model={sourceModel}"
                );
                var offerPayload = new Dictionary<string, string>
                {
                    ["type"] = "file-offer",
                    ["token"] = token,
                    ["sha256"] = digest,
                    ["sourceModel"] = sourceModel,
                    ["force"] = forced ? "true" : "false",
                    ["queueRemaining"] = remainingCount.ToString(CultureInfo.InvariantCulture),
                };
                if (isAutoRepair)
                    offerPayload["repairMode"] = "true";
                var offer = JsonSerializer.SerializeToUtf8Bytes(offerPayload);
                return EncryptLog(phone.Secret, hostId, physicalId, nonce, "", offer);
            }
            var filename = Encoding.UTF8.GetBytes(token);
            var content = next is null
                ? SupportReport?.Invoke(phone)
                    ?? JsonSerializer.SerializeToUtf8Bytes(
                        new
                        {
                            schema = 1,
                            platform = "Windows",
                            generatedAt = DateTimeOffset.Now,
                            recentEvents = new[] { "Windows alpha companion connected" },
                        }
                    )
                : ownContent!;
            if (next is null)
                content = CloudCapability(content);
            var plain = new byte[2 + filename.Length + content.Length];
            BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)filename.Length);
            filename.CopyTo(plain.AsSpan(2));
            content.CopyTo(plain.AsSpan(2 + filename.Length));
            var frame = EncryptResponse(phone.Secret, hostId, physicalId, nonce, plain);
            if (token.Length == 0)
            {
                if (
                    !_lastIdleLogAt.TryGetValue(physicalId, out var lastIdle)
                    || now - lastIdle >= TimeSpan.FromMinutes(1)
                )
                {
                    StatusChanged?.Invoke($"{phone.Name}: no new logs");
                    _lastIdleLogAt[physicalId] = now;
                }
            }
            else
            {
                _lastIdleLogAt.Remove(physicalId);
                StatusChanged?.Invoke($"{phone.Name}: sending {token}");
            }
            return frame;
        }
    }

    private static byte[] CloudCapability(byte[] content)
    {
        var json =
            System.Text.Json.Nodes.JsonNode.Parse(content) as System.Text.Json.Nodes.JsonObject;
        if (json is null)
            return content;
        json["cloudSharingVersion"] = "1";
        json["reimportRepairVersion"] = "1";
        json["dualCellRepairVersion"] = "1";
        return JsonSerializer.SerializeToUtf8Bytes(json);
    }

    private static byte[] EncryptLog(
        byte[] secret,
        Guid hostId,
        Guid physicalId,
        Guid nonce,
        string token,
        byte[] content
    )
    {
        if (token.Length == 0)
            content = CloudCapability(content);
        var filename = Encoding.UTF8.GetBytes(token);
        if (filename.Length > 1024)
            throw new InvalidDataException("Invalid log token");
        var plain = new byte[2 + filename.Length + content.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)filename.Length);
        filename.CopyTo(plain.AsSpan(2));
        content.CopyTo(plain.AsSpan(2 + filename.Length));
        return EncryptResponse(secret, hostId, physicalId, nonce, plain);
    }

    /// <summary>ファイル全体を一括メモリ読込せずに SHA-256 小文字 16 進ダイジェストを計算する。</summary>


    /// <summary>トークン長 0 の制御フレームを単一配列で組み立てて暗号化する。</summary>
    private static byte[] EncryptControl(
        byte[] secret,
        Guid hostId,
        Guid physicalId,
        Guid nonce,
        byte[] control
    )
    {
        var plain = new byte[2 + control.Length];
        control.CopyTo(plain.AsSpan(2));
        return EncryptResponse(secret, hostId, physicalId, nonce, plain);
    }

    private static byte[] EncryptResponse(
        byte[] secret,
        Guid hostId,
        Guid physicalId,
        Guid nonce,
        ReadOnlySpan<byte> plain
    )
    {
        var bodyLength = 12 + plain.Length + 16;
        var frame = new byte[4 + bodyLength];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)bodyLength);
        var iv = frame.AsSpan(4, 12);
        RandomNumberGenerator.Fill(iv);
        var ciphertext = frame.AsSpan(16, plain.Length);
        var tag = frame.AsSpan(16 + plain.Length, 16);
        var aad = Encoding.UTF8.GetBytes(
            $"v2|response|{Upper(hostId)}|{Upper(physicalId)}|{Upper(nonce)}"
        );
        using (var aes = new AesGcm(secret, 16))
            aes.Encrypt(iv, plain, ciphertext, tag, aad);
        return frame;
    }

    public static string QueuePath(PairedPhone phone) =>
        Path.Combine(StateStore.Root, "Queue", Upper(phone.PhysicalDeviceId));

    [GeneratedRegex("^ProxiedDevice-[a-fA-F0-9]+$")]
    private static partial Regex ProxiedDeviceRegex();

    private static string QueueToken(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar.ToString(), "::");

    private static FileStream OpenTransferLog(string path)
    {
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length > MaximumLogBytes)
                throw new IOException("Battery log exceeds the transfer size limit");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static byte[] ReadTransferLog(FileStream file)
    {
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private void AcknowledgeOwnFile(string file, PairedPhone phone, string token)
    {
        var key = Upper(phone.PhysicalDeviceId) + "|" + token;
        try
        {
            lock (_state)
            {
                if (_state.Delivered.Add(key))
                {
                    try { StateStore.Save(_state); }
                    catch
                    {
                        _state.Delivered.Remove(key);
                        throw;
                    }
                }
            }
            BatteryLogStorage.ArchiveAcknowledged(file, phone,
                message => StatusChanged?.Invoke(message));
            _pendingArchive.Remove(key);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _pendingArchive.Add(key);
            StatusChanged?.Invoke("Delivered log archive deferred: " + error.Message);
        }
    }

    private static bool ValidToken(string token)
    {
        var parts = token.Split("::");
        if (parts.Length is < 2 or > 3 || parts[0] is not ("Host" or "Watch"))
            return false;
        if (parts.Length == 3 && !ProxiedDeviceRegex().IsMatch(parts[1]))
            return false;
        var file = parts[^1];
        return file == Path.GetFileName(file)
            && file.StartsWith("Analytics-", StringComparison.Ordinal)
            && file.EndsWith(".ips.ca.synced", StringComparison.Ordinal);
    }

    private static string? Get(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ValidPeerAddress(string? peer) =>
        IPAddress.TryParse(peer, out var address)
        && address.AddressFamily == AddressFamily.InterNetwork
        && !IPAddress.IsLoopback(address)
        && !address.Equals(IPAddress.Any);

    private static string Upper(Guid value) => value.ToString("D").ToUpperInvariant();

    private static byte[] Hmac(byte[] key, string message) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message));

    private static string Mac(byte[] key, string message) =>
        Convert.ToHexStringLower(Hmac(key, message));

    private static bool TryHex(string? text, out byte[] bytes)
    {
        try
        {
            bytes = text is { Length: 64 } ? Convert.FromHexString(text) : [];
            return bytes.Length == 32;
        }
        catch
        {
            bytes = [];
            return false;
        }
    }

    private static bool TryBase64(string? text, int size, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(text ?? "");
            return bytes.Length == size;
        }
        catch
        {
            bytes = [];
            return false;
        }
    }

    private static bool TryBase64UpTo(string? text, int maximum, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(text ?? "");
            return bytes.Length <= maximum;
        }
        catch
        {
            bytes = [];
            return false;
        }
    }

    private static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info)
    {
        var prk = HMACSHA256.HashData(salt, ikm);
        var input = new byte[info.Length + 1];
        info.CopyTo(input, 0);
        input[^1] = 1;
        return HMACSHA256.HashData(prk, input);
    }

    private static IEnumerable<string> AllIPv4() =>
        NetworkInterface
            .GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .OrderByDescending(nic =>
                nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
            )
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => address.Address.ToString());

    /// <summary>1 回のネットワークインターフェース列挙で LAN アドレス一覧と Tailnet アドレスを同時取得する。</summary>
    private static (string[] Lan, string? Tailnet) DiscoverAddresses()
    {
        var lan = new List<string>(4);
        var seenLan = new HashSet<string>(StringComparer.Ordinal);
        string? tailnet = null;
        foreach (var ip in AllIPv4())
        {
            if (
                lan.Count < 4
                && (ip.StartsWith("10.") || ip.StartsWith("192.168.") || Is172Private(ip))
                && seenLan.Add(ip)
            )
                lan.Add(ip);
            if (
                tailnet is null
                && ip.Split('.') is ["100", var second, _, _]
                && int.TryParse(second, out var part)
                && part is >= 64 and <= 127
            )
                tailnet = ip;
        }
        return (lan.ToArray(), tailnet);
    }

    private static bool Is172Private(string value) =>
        value.Split('.') is ["172", var second, _, _]
        && int.TryParse(second, out var part)
        && part is >= 16 and <= 31;

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= NetworkAddressChanged;
        if (OperatingSystem.IsWindows())
            SystemEvents.PowerModeChanged -= PowerModeChanged;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _discovery?.Dispose();
            _discovery = null;
            _advertisedAddresses = null;
        }
        _lifetime?.Cancel();
        _listener?.Stop();
        _lifetime?.Dispose();
    }
}
