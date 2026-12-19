using System.IO.Compression;
using System.Security.Cryptography;

namespace MochiLog_Windows.Services;

public static partial class BatteryLogStorage
{
    private const string BrotliSuffix = ".mlog.br";

    private static string DeviceKey(Guid device) => device.ToString("D").ToUpperInvariant();

    private static string DeviceRoot(Guid device) => Path.Combine(ArchiveRoot, DeviceKey(device));

    private static string CacheRoot => Path.Combine(StateStore.Root, "SharedLogCache");

    private static string CachePath(Guid device, string relative) =>
        Path.Combine(CacheRoot, DeviceKey(device), relative);

    private static void WriteAtomic(string path, Action<Stream> write, bool overwrite = true)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".mlog-{Guid.NewGuid():N}.tmp");
        try
        {
            using (
                var output = new FileStream(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                write(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    // パック、キュー、旧フラット配置で共通の相対パスだけを許可する。
    private static string[] LogParts(string relative)
    {
        var parts = relative.Split('/');
        if (
            !(parts.Length == 1 || (parts.Length is 2 or 3 && parts[0] is "Host" or "Watch"))
            || parts.Any(part =>
                part is "" or "." or ".."
                || part.EndsWith(' ')
                || part.EndsWith('.')
                || part.Contains('\\')
                || part.Contains(':')
                || part.Any(char.IsControl)
            )
            || !parts[^1].StartsWith("Analytics-", StringComparison.Ordinal)
            || !parts[^1].EndsWith(".ips.ca.synced", StringComparison.Ordinal)
        )
            throw new InvalidDataException("Invalid battery log path");
        return parts;
    }

    private static StoredBatteryLog CreateRow(
        Guid device,
        string name,
        string relative,
        string path,
        long size,
        DateTimeOffset storedAt,
        bool pending,
        long rawSize,
        string? digest,
        string? pack = null
    )
    {
        var parts = LogParts(relative);
        return new StoredBatteryLog(
            (pending ? "pending/" : "archive/") + DeviceKey(device) + "/" + relative,
            path,
            device,
            name,
            parts.Length == 1 ? "Host" : parts[0],
            parts.Length == 3 ? parts[1] : null,
            size,
            storedAt,
            pending
        )
        {
            RelativePath = relative,
            RawSize = rawSize,
            RawDigest = digest,
            IsCompressed =
                pack is not null || path.EndsWith(BrotliSuffix, StringComparison.Ordinal),
            PackFileName = pack,
        };
    }

    private sealed record SingleInfo(long Size, DateTime Modified, long RawSize, string Digest);

    private static readonly Dictionary<string, SingleInfo> SingleMetadata = new(
        StringComparer.OrdinalIgnoreCase
    );

    private static SingleInfo CompressedMetadata(string path)
    {
        var file = new FileInfo(path);
        if (
            SingleMetadata.TryGetValue(file.FullName, out var info)
            && info.Size == file.Length
            && info.Modified == file.LastWriteTimeUtc
        )
            return info;
        using var input = file.OpenRead();
        using var decoder = new BrotliStream(input, CompressionMode.Decompress);
        using var hash = SHA256.Create();
        var buffer = new byte[81920];
        long length = 0;
        int read;
        while ((read = decoder.Read(buffer)) != 0)
        {
            hash.TransformBlock(buffer, 0, read, null, 0);
            length += read;
        }
        hash.TransformFinalBlock([], 0, 0);
        return SingleMetadata[file.FullName] = new(
            file.Length,
            file.LastWriteTimeUtc,
            length,
            Convert.ToHexStringLower(hash.Hash!)
        );
    }

    private static IEnumerable<StoredBatteryLog> LooseRows(
        string root,
        Guid device,
        string name,
        bool pending
    )
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (
            var file in new DirectoryInfo(root).EnumerateFiles(
                "Analytics-*",
                SearchOption.AllDirectories
            )
        )
        {
            var compressed = !pending && file.Name.EndsWith(BrotliSuffix, StringComparison.Ordinal);
            var path = compressed ? file.FullName[..^BrotliSuffix.Length] : file.FullName;
            if (!path.EndsWith(".ips.ca.synced", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(root, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            // 収集中の一時ディレクトリや未分類のファイルは対象にしない。
            try
            {
                LogParts(relative);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            var metadata = compressed ? CompressedMetadata(file.FullName) : null;
            yield return CreateRow(
                device,
                name,
                relative,
                file.FullName,
                file.Length,
                file.LastWriteTimeUtc,
                pending,
                metadata?.RawSize ?? file.Length,
                metadata?.Digest
            );
        }
    }

    // 一覧の表示後にコンパクションが完了していても、同じ論理パスを参照する。
    private static IEnumerable<StoredBatteryLog> ResolveRows(IEnumerable<StoredBatteryLog> rows)
    {
        foreach (var group in rows.GroupBy(row => (row.DeviceId, row.Pending)))
        {
            if (group.Key.Pending)
            {
                foreach (var row in group)
                    yield return row;
                continue;
            }
            var device = group.Key.DeviceId;
            var current = ArchiveRows(DeviceRoot(device), device, group.First().DeviceName)
                .ToDictionary(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);
            foreach (var row in group)
                yield return current.TryGetValue(row.RelativePath, out var found)
                    ? found
                    : throw new FileNotFoundException("Archived log no longer exists", row.Name);
        }
    }

    private static StoredBatteryLog? FindArchived(Guid deviceId, string baseToken)
    {
        var relative = baseToken.Replace("::", "/");
        try
        {
            LogParts(relative);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        var root = DeviceRoot(deviceId);
        var packed = PackedRows(root, deviceId, "")
            .ToDictionary(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);
        StoredBatteryLog? Find(string key)
        {
            if (packed.TryGetValue(key, out var row))
                return row;
            var path = Path.Combine(root, key);
            var file = new FileInfo(path);
            SingleInfo? metadata = null;
            if (!file.Exists)
            {
                file = new FileInfo(path + BrotliSuffix);
                if (!file.Exists)
                    return null;
                metadata = CompressedMetadata(file.FullName);
            }
            return CreateRow(
                deviceId,
                "",
                key,
                file.FullName,
                file.Length,
                file.LastWriteTimeUtc,
                false,
                metadata?.RawSize ?? file.Length,
                metadata?.Digest
            );
        }
        return Find(relative)
            ?? (
                relative.StartsWith("Host/", StringComparison.Ordinal)
                && relative.LastIndexOf('/') == 4
                    ? Find(relative[5..])
                    : null
            );
    }

    private static byte[] ReadLoose(StoredBatteryLog row)
    {
        if (!row.IsCompressed)
            return File.ReadAllBytes(row.Path);
        using var input = File.OpenRead(row.Path);
        using var decoder = new BrotliStream(input, CompressionMode.Decompress);
        var bytes = new byte[checked((int)row.RawSize)];
        decoder.ReadExactly(bytes);
        if (decoder.ReadByte() != -1 || DigestBytes(bytes) != row.RawDigest)
            throw new InvalidDataException("Invalid compressed log");
        return bytes;
    }

    private static string FileDigest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static string DigestBytes(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] ReadRow(StoredBatteryLog row)
    {
        if (row.PackFileName is null)
            return ReadLoose(row);
        byte[]? result = null;
        VisitRows(new[] { row }, (_, bytes) => result = bytes);
        return result ?? throw new InvalidDataException("Missing packed log");
    }

    public static byte[] ReadRawBytes(StoredBatteryLog row)
    {
        lock (Gate)
            return ReadRow(ResolveRows(new[] { row }).Single());
    }

    public static byte[]? ReadArchivedBytes(Guid deviceId, string baseToken)
    {
        lock (Gate)
            return FindArchived(deviceId, baseToken) is { } row ? ReadRow(row) : null;
    }

    private static void CleanCache()
    {
        if (!Directory.Exists(CacheRoot))
            return;
        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (
            var file in new DirectoryInfo(CacheRoot).EnumerateFiles(
                "*",
                SearchOption.AllDirectories
            )
        )
            if (file.LastWriteTimeUtc < cutoff)
                TryPruneFile(file, null);
    }

    /// <summary>共有時のみ原本を復元する。削除済みのログはキャッシュからも返さない。</summary>
    public static string? MaterializeArchivedFile(Guid deviceId, string baseToken)
    {
        lock (Gate)
        {
            var row = FindArchived(deviceId, baseToken);
            if (row is null || row.RawSize > 64 * 1024 * 1024)
                return null;
            if (!row.IsCompressed)
                return row.Path;
            CleanCache();
            var path = CachePath(deviceId, row.RelativePath);
            if (!File.Exists(path) || FileDigest(path) != row.RawDigest)
            {
                var bytes = ReadRow(row);
                WriteAtomic(path, output => output.Write(bytes));
            }
            return path;
        }
    }
}
