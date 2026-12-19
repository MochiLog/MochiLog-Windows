using System.Security.Cryptography;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public sealed class PairedPhone
{
    public string Udid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public Guid PhysicalDeviceId { get; set; }
    public byte[] Secret { get; set; } = [];
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? LastKnownAddress { get; set; }
    public string? ManualAddress { get; set; }
    public DateTimeOffset? AutomaticPauseUntil { get; set; }
}

public sealed class CompanionState
{
    public Guid HostId { get; set; } = Guid.NewGuid();

    // Keep the selected listening port stable across restarts, including on PCs
    // where Windows has reserved the usual port for another service.
    public int? TransferPort { get; set; }
    public List<PairedPhone> Phones { get; set; } = [];

    // Revoked keys authenticate a delayed unpair acknowledgement only.
    // These phones are excluded from discovery, collection and transfer.
    public List<PairedPhone> RevokedPhones { get; set; } = [];
    public HashSet<string> Delivered { get; set; } = [];

    // Future timestamps protect downloaded-but-unclassified content from repeat
    // downloads. Elapsed timestamps also preserve failed-read order for probes;
    // failed downloads do not add another delay to the outer five-minute timer.
    public Dictionary<string, DateTimeOffset> RecheckAfter { get; set; } = [];
    public Dictionary<string, UnclassifiedObservation> UnclassifiedObservations { get; set; } = [];
    public Dictionary<string, byte[]> PhoneDiagnostics { get; set; } = [];
    public Dictionary<string, CollectionResult> LastCollections { get; set; } = [];
    public Dictionary<Guid, DateTimeOffset> UsedRequestNonces { get; set; } = [];
    public HashSet<Guid> SecureTransferPhones { get; set; } = [];
}

public sealed class UnclassifiedObservation
{
    public string Fingerprint { get; set; } = "";
    public int Confirmations { get; set; }
    public DateTimeOffset? LastConfirmedAt { get; set; }
}

public static class StateStore
{
#if MOCHILOG_PROTOCOL_TEST
    // DPAPI のないテスト環境ではペアリング情報をディスクに保存しない。
    private static byte[]? testState;
    public static string Root { get; } =
        Path.Combine(
            Path.GetTempPath(),
            "MochiLog-Windows-Protocol-Test",
            Guid.NewGuid().ToString("N")
        );
#else
    public static string Root { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MochiLog Windows"
        );
#endif
    private static string FileName => Path.Combine(Root, "state.bin");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly object Gate = new();

    public static CompanionState Load()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Root);
#if MOCHILOG_PROTOCOL_TEST
            if (!OperatingSystem.IsWindows())
                return testState is null
                    ? new CompanionState()
                    : JsonSerializer.Deserialize<CompanionState>(testState, JsonOptions)!;
#endif
            if (!File.Exists(FileName))
                return new CompanionState();
            try
            {
                var encrypted = File.ReadAllBytes(FileName);
                var plain = ProtectedData.Unprotect(
                    encrypted,
                    null,
                    DataProtectionScope.CurrentUser
                );
                return JsonSerializer.Deserialize<CompanionState>(plain, JsonOptions)
                    ?? new CompanionState();
            }
            catch (Exception error)
            {
                throw new InvalidDataException(
                    "The paired-device store cannot be opened; pairing keys were not reset.",
                    error
                );
            }
        }
    }

    public static void SaveCollection(CompanionState state, Guid deviceId, CollectionResult result)
    {
        lock (state)
        {
            state.LastCollections[deviceId.ToString("D").ToUpperInvariant()] = result;
            Save(state);
        }
    }

    public static void Save(CompanionState state)
    {
        lock (state)
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Root);
                var plain = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
#if MOCHILOG_PROTOCOL_TEST
                if (!OperatingSystem.IsWindows())
                {
                    testState = plain;
                    return;
                }
#endif
                var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                var temporary = FileName + ".new";
                File.WriteAllBytes(temporary, encrypted);
                File.Move(temporary, FileName, true);
            }
        }
    }
}
