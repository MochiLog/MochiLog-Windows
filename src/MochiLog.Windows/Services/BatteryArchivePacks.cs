using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public static partial class BatteryLogStorage
{
    private sealed record PackEntry(
        string Relative,
        long RawSize,
        DateTimeOffset StoredAt,
        string Digest
    );

    private sealed record PackInfo(long Length, DateTime Modified, List<PackEntry> Entries);

    private static readonly UTF8Encoding PathEncoding = new(false, true);
    private static readonly object CompactionGate = new();

    private static string IndexPath(string root) => Path.Combine(root, "archive-index.json");

    private static string Bucket(StoredBatteryLog row)
    {
        var month = DateOnly.TryParseExact(
            row.LogDay,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day
        )
            ? day.ToString("yyyy-MM", CultureInfo.InvariantCulture)
            : row.StoredAt.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return $"{row.Kind}-{month}.mlogpack";
    }

    // BinaryReader / BinaryWriter の整数はリトルエンディアン。展開は常に1件ずつ行う。
    private static void VisitPack(
        string path,
        Func<string, bool> include,
        Action<string, byte[]> visit,
        int? requestedCount = null
    )
    {
        using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete
        );
        using var decoder = new BrotliStream(input, CompressionMode.Decompress);
        using var reader = new BinaryReader(decoder, PathEncoding);
        if (!reader.ReadBytes(8).AsSpan().SequenceEqual("MLOGPKB1"u8))
            throw new InvalidDataException("Invalid battery log pack header");
        var count = reader.ReadUInt32();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scratch = new byte[81920];
        for (uint index = 0; index < count; index++)
        {
            var relative = PathEncoding.GetString(reader.ReadBytes(reader.ReadUInt16()));
            LogParts(relative);
            if (!seen.Add(relative))
                throw new InvalidDataException("Duplicate packed log");
            var length = checked((int)reader.ReadUInt32());
            if (include(relative))
            {
                var bytes = reader.ReadBytes(length);
                if (bytes.Length != length)
                    throw new EndOfStreamException();
                visit(relative, bytes);
                // 個別読み出しでは対象の SHA-256 確認後、残りの月分の展開を省く。
                if (requestedCount.HasValue && --requestedCount == 0)
                    return;
            }
            else
            {
                while (length > 0)
                {
                    var size = Math.Min(length, scratch.Length);
                    decoder.ReadExactly(scratch.AsSpan(0, size));
                    length -= size;
                }
            }
        }
        if (decoder.ReadByte() != -1)
            throw new InvalidDataException("Unexpected data after packed logs");
    }

    // 選択されたログが同じパックに属するとき、展開は1回で済ませる。
    private static void VisitRows(
        IEnumerable<StoredBatteryLog> rows,
        Action<StoredBatteryLog, byte[]> visit
    )
    {
        foreach (var group in rows.GroupBy(row => row.Path))
        {
            if (group.First().PackFileName is null)
            {
                foreach (var row in group)
                    visit(row, ReadLoose(row));
                continue;
            }
            var wanted = group.ToDictionary(row => row.RelativePath);
            VisitPack(
                group.Key,
                wanted.ContainsKey,
                (relative, bytes) =>
                {
                    var row = wanted[relative];
                    if (row.RawSize != bytes.Length || DigestBytes(bytes) != row.RawDigest)
                        throw new InvalidDataException("Packed log checksum mismatch");
                    wanted.Remove(relative);
                    visit(row, bytes);
                },
                wanted.Count
            );
            if (wanted.Count != 0)
                throw new InvalidDataException("Missing packed logs");
        }
    }

    private static void SaveIndex(string root, Dictionary<string, PackInfo> packs) =>
        WriteAtomic(IndexPath(root), output => JsonSerializer.Serialize(output, packs));

    private static Dictionary<string, PackInfo> LoadIndex(string root)
    {
        var directory = new DirectoryInfo(Path.Combine(root, "Packs"));
        if (!directory.Exists)
            return [];
        var path = IndexPath(root);
        Dictionary<string, PackInfo> packs = [];
        if (File.Exists(path))
        {
            try
            {
                packs =
                    JsonSerializer.Deserialize<Dictionary<string, PackInfo>>(
                        File.ReadAllBytes(path)
                    ) ?? [];
            }
            catch (JsonException)
            { /* パック本体から復旧する。 */
            }
        }
        var files = directory.GetFiles("*.mlogpack").ToDictionary(file => file.Name);
        var changed = false;
        foreach (var missing in packs.Keys.Except(files.Keys).ToArray())
            changed |= packs.Remove(missing);
        foreach (var file in files.Values)
        {
            if (
                packs.TryGetValue(file.Name, out var previous)
                && previous?.Length == file.Length
                && previous.Modified == file.LastWriteTimeUtc
                && previous.Entries is { Count: > 0 }
            )
                continue;

            // パック置換後、索引更新前に終了した場合も、新しい本体と旧ファイルが残っている。
            var old = previous?.Entries?.ToDictionary(item => item.Relative) ?? [];
            var entries = new List<PackEntry>();
            VisitPack(
                file.FullName,
                _ => true,
                (relative, bytes) =>
                {
                    var loose = Path.Combine(root, relative);
                    var storedAt =
                        old.TryGetValue(relative, out var item) ? item.StoredAt
                        : File.Exists(loose) ? File.GetLastWriteTimeUtc(loose)
                        : File.Exists(loose + BrotliSuffix)
                            ? File.GetLastWriteTimeUtc(loose + BrotliSuffix)
                        : file.LastWriteTimeUtc;
                    var digest = DigestBytes(bytes);
                    if (item is not null && item.Digest != digest)
                        throw new InvalidDataException("Packed log checksum mismatch");
                    entries.Add(new(relative, bytes.Length, storedAt, digest));
                }
            );
            packs[file.Name] = new(file.Length, file.LastWriteTimeUtc, entries);
            changed = true;
        }
        if (changed)
            SaveIndex(root, packs);
        return packs;
    }

    private static IEnumerable<StoredBatteryLog> PackedRows(string root, Guid device, string name)
    {
        foreach (var (file, pack) in LoadIndex(root))
        {
            var path = Path.Combine(root, "Packs", file);
            // Solid の行別サイズは按分し、パック全体で実サイズと一致させる。
            var remainingSize = pack.Length;
            var remainingRaw = pack.Entries.Sum(entry => entry.RawSize);
            foreach (var entry in pack.Entries)
            {
                var share =
                    remainingRaw == 0
                        ? remainingSize
                        : (long)((decimal)remainingSize * entry.RawSize / remainingRaw);
                remainingSize -= share;
                remainingRaw -= entry.RawSize;
                yield return CreateRow(
                    device,
                    name,
                    entry.Relative,
                    path,
                    share,
                    entry.StoredAt,
                    false,
                    entry.RawSize,
                    entry.Digest,
                    file
                );
            }
        }
    }

    private static List<PackEntry> WritePack(string temp, StoredBatteryLog[] rows)
    {
        var entries = new List<PackEntry>();
        using var output = new FileStream(
            temp,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None
        );
        using (
            var encoder = new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true)
        )
        using (var writer = new BinaryWriter(encoder, PathEncoding))
        {
            writer.Write("MLOGPKB1"u8);
            writer.Write((uint)rows.Length);
            VisitRows(
                rows,
                (row, bytes) =>
                {
                    var relative = PathEncoding.GetBytes(row.RelativePath);
                    writer.Write(checked((ushort)relative.Length));
                    writer.Write(relative);
                    writer.Write((uint)bytes.Length);
                    writer.Write(bytes);
                    entries.Add(
                        new(row.RelativePath, bytes.Length, row.StoredAt, DigestBytes(bytes))
                    );
                }
            );
        }
        output.Flush(flushToDisk: true);
        return entries;
    }

    private static (long Size, DateTime Modified) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc) : (-1, default);
    }

    private static void RewritePack(
        string root,
        string path,
        StoredBatteryLog[] rows,
        Dictionary<string, (long Size, DateTime Modified)>? sources = null
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".mlog-{Guid.NewGuid():N}.tmp");
        try
        {
            List<PackEntry> entries;
            try
            {
                entries = WritePack(temp, rows);
            }
            catch (IOException)
                when (sources is not null && sources.Any(pair => Stamp(pair.Key) != pair.Value))
            {
                // 圧縮中に削除・更新されたファイルは次回走査時に判定する。
                return;
            }
            var expected = entries.ToDictionary(
                entry => entry.Relative,
                StringComparer.OrdinalIgnoreCase
            );
            var verified = 0;
            VisitPack(
                temp,
                _ => true,
                (relative, bytes) =>
                {
                    if (
                        !expected.TryGetValue(relative, out var entry)
                        || entry.RawSize != bytes.Length
                        || entry.Digest != DigestBytes(bytes)
                    )
                        throw new InvalidDataException("Archive verification failed");
                    verified++;
                }
            );
            if (verified != entries.Count)
                throw new InvalidDataException("Incomplete archive");
            lock (Gate)
            {
                // バックグラウンド処理中に削除・設定変更があれば、古い結果を公開しない。
                if (
                    sources is not null
                    && (
                        !_settings.CompressionEnabled
                        || sources.Any(pair => Stamp(pair.Key) != pair.Value)
                    )
                )
                    return;
                var index = LoadIndex(root);
                var key = Path.GetFileName(path);
                // 同じ長さでも新旧パックを復旧時に識別できるようにする。
                if (
                    index.TryGetValue(key, out var old)
                    && old.Modified == File.GetLastWriteTimeUtc(temp)
                )
                    File.SetLastWriteTimeUtc(temp, old.Modified.AddSeconds(2));
                File.Move(temp, path, overwrite: true);
                var stamp = Stamp(path);
                index[key] = new(stamp.Size, stamp.Modified, entries);
                SaveIndex(root, index);
                if (sources is null)
                    return;
                foreach (var source in sources.Keys.Where(source => source != path))
                {
                    SingleMetadata.Remove(source);
                    TryPruneFile(new FileInfo(source), null);
                }
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>単体ファイルのある月だけを単位に、圧縮と読み戻しをロック外で実行する。</summary>
    public static void CompactArchives()
    {
        lock (CompactionGate)
        {
            if (!Settings.CompressionEnabled || !Directory.Exists(ArchiveRoot))
                return;
            foreach (var root in Directory.GetDirectories(ArchiveRoot))
            {
                if (!Guid.TryParse(Path.GetFileName(root), out var device))
                    continue;
                StoredBatteryLog[] loose;
                lock (Gate)
                {
                    // この端末のパック作成・原子的書き込みが進行していない区間で中断分を掃除する。
                    foreach (
                        var temp in new DirectoryInfo(root).EnumerateFiles(
                            ".mlog-*.tmp",
                            SearchOption.AllDirectories
                        )
                    )
                        if (
                            Guid.TryParseExact(
                                Path.GetFileNameWithoutExtension(temp.Name)[6..],
                                "N",
                                out _
                            )
                        )
                            TryPruneFile(temp, null);
                    loose = LooseRows(root, device, "", false).ToArray();
                }
                foreach (var bucket in loose.GroupBy(Bucket))
                {
                    var path = Path.Combine(root, "Packs", bucket.Key);
                    Dictionary<string, (long Size, DateTime Modified)> sources;
                    StoredBatteryLog[] rows;
                    lock (Gate)
                    {
                        if (!_settings.CompressionEnabled)
                            return;
                        var current = bucket.Where(row => File.Exists(row.Path)).ToArray();
                        if (current.Length == 0)
                            continue;
                        var packed = PackedRows(root, device, "").Where(row => row.Path == path);
                        var combined = packed.Concat(current).ToArray();
                        sources = current
                            .Select(row => row.Path)
                            .Append(path)
                            .ToDictionary(file => file, Stamp);
                        rows = combined
                            .DistinctBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        // 置換後に残った旧ファイルは、パックと同一の場合に限り掃除する。
                        foreach (var duplicate in combined.Except(rows))
                        {
                            var first = rows.First(row =>
                                string.Equals(
                                    row.RelativePath,
                                    duplicate.RelativePath,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            );
                            if (
                                (first.RawDigest ?? DigestBytes(ReadLoose(first)))
                                != DigestBytes(ReadLoose(duplicate))
                            )
                                throw new InvalidDataException("Conflicting archived logs");
                        }
                    }
                    RewritePack(root, path, rows, sources);
                }
            }
        }
    }
}
