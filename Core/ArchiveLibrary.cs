using System.Globalization;
using System.Text.Json;

namespace ReadingTimeManager.Core;

public sealed class ArchiveLibrary(string dataDirectory, Func<DateTimeOffset>? clock = null)
{
    private const string TsvName = "reading-time.tsv";
    private const string MetadataName = "metadata.json";
    private const string LineageName = "lineage.json";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string root = Path.GetFullPath(dataDirectory);
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);

    private sealed record StoredLineage(HistoryLineage Lineage, HistoryEvidence Evidence);
    private sealed record ExportReceipt(string Fingerprint, int Bytes, HistoryLineage Lineage, HistoryEvidence Evidence);

    private string Archives => Path.Combine(root, "archives");
    private string Exports => Path.Combine(root, "exports");
    private string ArchivePath(Guid id) => Path.Combine(Archives, id.ToString("N"));

    public ArchiveCatalog List()
    {
        var (entries, warnings) = ReadCatalog();
        return new(entries.OrderByDescending(item => item.LastOpened)
            .ThenByDescending(item => item.Created).ThenBy(item => item.Id).ToArray(), warnings);
    }

    public ArchiveImport Import(string source)
    {
        var bytes = File.ReadAllBytes(source);
        var fingerprint = ArchiveData.Fingerprint(bytes);
        var history = ReadingHistory.Load(bytes);
        using var lease = Acquire();
        var (catalog, _) = ReadCatalog();
        var duplicate = catalog.Where(item => item.Fingerprint == fingerprint)
            .OrderByDescending(item => item.LastOpened)
            .FirstOrDefault(SnapshotMatches);
        if (duplicate is not null) return new(duplicate, true);

        var id = Guid.NewGuid();
        var time = now();
        var name = DefaultName(time);
        var receipt = FindExport(bytes, history.RowCount);
        var records = new RecordId[history.RowCount];
        for (var index = 0; index < records.Length; index++)
            records[index] = index < receipt?.Lineage.Records.Length ? receipt.Lineage.Records[index] : new(id, index);

        var inherited = receipt?.Lineage;
        var imported = new ArchiveData(history, new(records, inherited?.Origins ?? [], inherited?.Links ?? []));
        var evidence = imported.Evidence(id, name);
        var lineage = imported.Lineage with { Origins = [.. imported.Lineage.Origins, evidence] };
        var entry = CreateEntry(id, name, time, false, fingerprint, history, []);
        WriteArchive(entry, new(lineage, evidence), bytes);
        return new(entry, false);
    }

    public ArchiveData Read(Guid id)
    {
        var entry = ReadEntry(id);
        var stored = ReadLineage(entry);
        var bytes = File.ReadAllBytes(Path.Combine(ArchivePath(id), TsvName));
        if (ArchiveData.Fingerprint(bytes) != entry.Fingerprint)
            throw new IOException("档案的 TSV 校验失败。");
        var history = ReadingHistory.Load(bytes);
        if (history.RowCount != stored.Lineage.Records.Length)
            throw new IOException("档案记录数与来源信息不一致。");
        return new(history, stored.Lineage);
    }

    public ArchiveEntry Touch(Guid id)
    {
        using var lease = Acquire();
        var entry = ReadEntry(id) with { LastOpened = now() };
        WriteMetadata(entry);
        return entry;
    }

    public ArchiveEntry Rename(Guid id, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > 120 || name.Any(char.IsControl))
            throw new HistoryEditException("请输入 1 至 120 个字符的档案名称。");

        using var lease = Acquire();
        var entry = ReadEntry(id) with { Name = name };
        WriteMetadata(entry);
        return entry;
    }

    public ArchiveEntry Save(ArchiveData data, bool isMerged, IEnumerable<Guid> sources)
    {
        var bytes = data.History.ToTsv();
        var time = now();
        var id = Guid.NewGuid();
        var name = DefaultName(time) + (isMerged ? "（合并）" : "（编辑）");
        var entry = CreateEntry(id, name, time, isMerged, ArchiveData.Fingerprint(bytes), data.History, sources.Distinct().ToArray());
        var evidence = data.Evidence(id, name);
        // Retain the saved representation alongside the pre-edit origins so
        // descendants can still recognize either representation after deletion.
        var lineage = data.Lineage with { Origins = [.. data.Lineage.Origins, evidence] };
        using var lease = Acquire();
        WriteArchive(entry, new(lineage, evidence), bytes);
        return entry;
    }

    public void Delete(Guid id)
    {
        using var lease = Acquire();
        ReadEntry(id);
        var directory = ArchivePath(id);
        var removed = Path.Combine(Archives, $".deleted-{Guid.NewGuid():N}");
        Directory.Move(directory, removed);
        RemoveArchiveFiles(removed);
    }

    public ArchiveExport Export(ArchiveData data, string destination)
    {
        destination = Path.GetFullPath(destination);
        var relative = Path.GetRelativePath(root, destination);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new HistoryEditException("请选择档案库外的导出位置。");
        if (!Path.GetExtension(destination).Equals(".tsv", StringComparison.OrdinalIgnoreCase))
            throw new HistoryEditException("请使用 .tsv 扩展名保存阅读记录。");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new HistoryEditException("该位置已有同名文件或文件夹，请换一个文件名或位置。");

        var bytes = data.History.ToTsv();
        if (!ReadingHistory.Load(bytes).Rows.SequenceEqual(data.History.Rows))
            throw new HistoryEditException("导出校验失败，TSV 记录与当前数据不一致。");
        ReadingHistory.WriteExport(destination, bytes);
        try
        {
            using var lease = Acquire();
            Directory.CreateDirectory(Exports);
            var hash = ArchiveData.Fingerprint(bytes);
            var existing = ReadReceipts(hash).FirstOrDefault(receipt => receipt.Lineage.Records.SequenceEqual(data.Lineage.Records) &&
                data.Lineage.Links.All(receipt.Lineage.Links.Contains));
            if (existing is null)
            {
                var id = Guid.NewGuid();
                var receipt = new ExportReceipt(hash, bytes.Length, data.Lineage, data.Evidence(id, "本机导出的 TSV"));
                WriteJson(Path.Combine(Exports, $"{hash}-{id:N}.json"), receipt, overwrite: false);
            }
            return new(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(error.Message);
        }
    }

    public MergeEvidence ReadMergeEvidence()
    {
        using var lease = Directory.Exists(Archives) ? Acquire() : null;
        var (catalog, warnings) = ReadCatalog();
        if (warnings.Length > 0)
            throw new IOException($"部分档案的来源信息不可读，无法完成重复分析。{warnings[0]}");
        var exports = ReadReceipts().ToArray();
        var stored = catalog.Select(ReadLineage).ToArray();
        return new(stored.SelectMany(item => item.Lineage.Origins.Append(item.Evidence))
                .Concat(exports.SelectMany(item => item.Lineage.Origins.Append(item.Evidence))).DistinctBy(item => item.Id).ToArray(),
            stored.SelectMany(item => item.Lineage.Links).Concat(exports.SelectMany(item => item.Lineage.Links)).Distinct().ToArray());
    }

    private ExportReceipt? FindExport(byte[] bytes, int rowCount)
    {
        var prefixHashes = new Dictionary<int, string>();
        var matches = ReadReceipts().Where(item => item.Evidence.Records.Length > 0 &&
            item.Evidence.Records.Length <= rowCount && item.Bytes > 0 && item.Bytes <= bytes.Length)
            .OrderByDescending(item => item.Bytes);
        ExportReceipt? best = null;
        foreach (var receipt in matches)
        {
            if (best is not null && receipt.Bytes < best.Bytes) break;
            if (!prefixHashes.TryGetValue(receipt.Bytes, out var hash))
                prefixHashes.Add(receipt.Bytes, hash = ArchiveData.Fingerprint(bytes.AsSpan(0, receipt.Bytes)));
            if (hash != receipt.Fingerprint) continue;
            if (best is not null && !best.Lineage.Records.SequenceEqual(receipt.Lineage.Records))
                return null; // The bytes have more than one known provenance.
            best ??= receipt;
        }
        return best;
    }

    private IEnumerable<ExportReceipt> ReadReceipts(string? hash = null)
    {
        if (!Directory.Exists(Exports)) yield break;
        foreach (var file in Directory.EnumerateFiles(Exports, hash is null ? "*.json" : $"{hash}-*.json"))
        {
            var receipt = ReadJson<ExportReceipt>(file);
            ValidateEvidence(receipt.Evidence, receipt.Lineage);
            yield return receipt;
        }
    }

    private (ArchiveEntry[] Entries, string[] Warnings) ReadCatalog()
    {
        if (!Directory.Exists(Archives)) return ([], []);
        var records = new List<ArchiveEntry>();
        var warnings = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(Archives))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id)) continue;
            try { records.Add(ReadEntry(id)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                warnings.Add($"档案 {id:N} 无法读取。{error.Message}");
            }
        }
        return (records.ToArray(), warnings.ToArray());
    }

    private ArchiveEntry ReadEntry(Guid id)
    {
        var directory = ArchivePath(id);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("档案目录指向库外位置。");
        var entry = ReadJson<ArchiveEntry>(Path.Combine(directory, MetadataName));
        if (entry.Id != id || string.IsNullOrWhiteSpace(entry.Name) || entry.Sources is null || entry.Fingerprint?.Length != 64)
            throw new IOException("档案元数据校验失败。");
        return entry;
    }

    private StoredLineage ReadLineage(ArchiveEntry entry)
    {
        var stored = ReadJson<StoredLineage>(Path.Combine(ArchivePath(entry.Id), LineageName));
        ValidateEvidence(stored.Evidence, stored.Lineage);
        if (entry.RowCount != stored.Lineage.Records.Length || !stored.Evidence.Records.SequenceEqual(stored.Lineage.Records))
            throw new IOException($"档案「{entry.Name}」的来源记录校验失败。");
        return stored with { Evidence = stored.Evidence with { Name = entry.Name } };
    }

    private static void ValidateEvidence(HistoryEvidence? evidence, HistoryLineage? lineage)
    {
        if (evidence is null || lineage?.Records is null || lineage.Origins is null || lineage.Links is null ||
            !IsEvidenceValid(evidence) || evidence.Records.Length != lineage.Records.Length ||
            lineage.Origins.Any(item => !IsEvidenceValid(item)))
            throw new IOException("档案来源信息不完整。");

        static bool IsEvidenceValid(HistoryEvidence? item) => item is not null && item.Id != Guid.Empty &&
            !string.IsNullOrWhiteSpace(item.Name) && item.Records is not null && item.Signatures?.Length == item.Records.Length;
    }

    private bool SnapshotMatches(ArchiveEntry entry)
    {
        var path = Path.Combine(ArchivePath(entry.Id), TsvName);
        return File.Exists(path) && ArchiveData.Fingerprint(File.ReadAllBytes(path)) == entry.Fingerprint;
    }

    private static ArchiveEntry CreateEntry(Guid id, string name, DateTimeOffset time, bool isMerged, string fingerprint,
        ReadingHistory history, Guid[] sources)
    {
        var summary = history.Summarize(DateOnly.MinValue, DateOnly.MaxValue);
        return new(id, name, time, time, isMerged, fingerprint, summary.Seconds, summary.BookCount, summary.ReadDays, history.RowCount, sources);
    }

    private static string DefaultName(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private FileStream Acquire()
    {
        Directory.CreateDirectory(Archives);
        return new FileStream(Path.Combine(root, "library.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private void WriteArchive(ArchiveEntry entry, StoredLineage stored, byte[] bytes)
    {
        var temporary = Path.Combine(Archives, $".staging-{entry.Id:N}");
        Directory.CreateDirectory(temporary);
        try
        {
            WriteNew(Path.Combine(temporary, TsvName), stream => stream.Write(bytes));
            WriteNew(Path.Combine(temporary, MetadataName), stream => JsonSerializer.Serialize(stream, entry, Json));
            WriteNew(Path.Combine(temporary, LineageName), stream => JsonSerializer.Serialize(stream, stored, Json));
            Directory.Move(temporary, ArchivePath(entry.Id));
        }
        finally
        {
            if (Directory.Exists(temporary)) RemoveArchiveFiles(temporary);
        }
    }

    private void WriteMetadata(ArchiveEntry entry) =>
        WriteJson(Path.Combine(ArchivePath(entry.Id), MetadataName), entry, overwrite: true);

    private static T ReadJson<T>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new IOException("空的档案元数据。");
    }

    private static void WriteJson<T>(string path, T value, bool overwrite)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            WriteNew(temporary, stream => JsonSerializer.Serialize(stream, value, Json));
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteNew(string path, Action<FileStream> write)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        write(stream);
        stream.Flush(flushToDisk: true);
    }

    private static void RemoveArchiveFiles(string directory)
    {
        File.Delete(Path.Combine(directory, TsvName));
        File.Delete(Path.Combine(directory, MetadataName));
        File.Delete(Path.Combine(directory, LineageName));
        Directory.Delete(directory, recursive: false);
    }
}
