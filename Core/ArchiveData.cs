using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ReadingTimeManager.Core;

public readonly record struct RecordId(Guid Origin, int Position);
public readonly record struct RecordLink(RecordId First, RecordId Second);

public sealed record HistoryEvidence(Guid Id, string Name, RecordId[] Records, string[] Signatures);
public sealed record HistoryLineage(RecordId[] Records, HistoryEvidence[] Origins, RecordLink[] Links);
public sealed record ArchiveData(ReadingHistory History, HistoryLineage Lineage)
{
    internal HistoryEvidence Evidence(Guid id, string name)
    {
        var signatures = new string[History.RowCount];
        for (var index = 0; index < signatures.Length; index++)
        {
            var row = History.Rows[index];
            var normalized = string.Create(CultureInfo.InvariantCulture, $"{row.Date:yyyy-MM-dd}\t{row.Id}\t{row.Seconds}\t{row.Title}");
            signatures[index] = Fingerprint(Encoding.UTF8.GetBytes(normalized));
        }
        return new(id, name, Lineage.Records, signatures);
    }

    internal static string Fingerprint(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

public sealed record ArchiveEntry(Guid Id, string Name, DateTimeOffset Created, DateTimeOffset LastOpened, bool IsMerged,
    string Fingerprint, long Seconds, int BookCount, int ReadDays, int RowCount, Guid[] Sources);

public sealed record ArchiveImport(ArchiveEntry Entry, bool AlreadyExists);
public sealed record ArchiveExport(string? ReceiptError);
public sealed record ArchiveCatalog(IReadOnlyList<ArchiveEntry> Entries, IReadOnlyList<string> Warnings);
public sealed record HistorySource(Guid ArchiveId, string Name, ArchiveData Data, string? Fingerprint);
public sealed record MergeEvidence(HistoryEvidence[] Histories, RecordLink[] Links);
