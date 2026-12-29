namespace ReadingTimeManager.Core;

// Slice by the matched positions, not by date. One day can straddle the end of a match.
public sealed class OverlapSide
{
    public sealed record BookPart(string Id, string Title, long Seconds, int Count, bool Matched);
    public string Name { get; }
    public IReadOnlyDictionary<DateOnly, BookPart[]> Days { get; }
    public DateOnly[] MatchedDates { get; }
    public long Seconds { get; }

    public OverlapSide(HistorySource source, int start, int count)
    {
        Name = source.Name;
        var totals = new Dictionary<(DateOnly Date, string Id, string Title, bool Matched), (long Seconds, int Count)>();
        var rows = source.Data.History.Rows;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            bool matched = i >= start && i < start + count;
            var key = (row.Date, row.Id, row.Title, matched);
            var part = totals.GetValueOrDefault(key);
            totals[key] = (part.Seconds + row.Seconds, part.Count + 1);
            if (matched) Seconds += row.Seconds;
        }
        Days = totals.GroupBy(item => item.Key.Date).ToDictionary(group => group.Key,
            group => group.Select(item => new BookPart(item.Key.Id, item.Key.Title,
                item.Value.Seconds, item.Value.Count, item.Key.Matched))
                .OrderByDescending(book => book.Matched).ThenByDescending(book => book.Seconds).ThenBy(book => book.Title).ToArray());
        MatchedDates = Days.Where(day => day.Value.Any(book => book.Matched)).Select(day => day.Key).Order().ToArray();
    }

    public static int CountIdentical(DataMergeAnalysis analysis, Overlap range)
    {
        var left = analysis.Sources[range.Left].Data.History.Rows.Slice(range.LeftStart, range.Count);
        var right = analysis.Sources[range.Right].Data.History.Rows.Slice(range.RightStart, range.Count);
        int same = 0;
        for (var i = 0; i < left.Length; i++)
            if (left[i].Date == right[i].Date && left[i].Seconds == right[i].Seconds &&
                left[i].Id == right[i].Id && left[i].Title == right[i].Title) same++;
        return same;
    }
}
