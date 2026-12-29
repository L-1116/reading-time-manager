namespace ReadingTimeManager.Core;

public sealed record Overlap(int Number, int Left, int Right, int LeftStart, int RightStart, int Count,
    long Seconds, DateOnly FirstDate, DateOnly LastDate, string Evidence);

public sealed record MergeContribution(long Total, long Confirmed, long ConfirmedByUser, long Added, int AddedRows);

public sealed record DataMergePreview(ArchiveData Data, Summary Summary, decimal DirectSeconds, decimal KnownSeconds,
    decimal UserConfirmedSeconds, MergeContribution[] Contributions, int Pending)
{
    public ArchiveData Finish() => Pending == 0 ? Data :
        throw new HistoryEditException("请先处理全部疑似共同历史。");
}

public sealed class DataMergeAnalysis
{
    private readonly HistorySource[] sources;
    private readonly HistoryEvidence[] origins;
    private readonly RecordLink[] knownLinks;
    private readonly RecordId[][] roots;
    private readonly Dictionary<RecordId, int>[] positions;
    private readonly (RecordId Id, RecordId Root)[] originPositions;
    private readonly Overlap[] overlaps;

    private readonly record struct Range(int EvidenceStart, int SourceStart, int Count, bool Known)
    {
        public int End => EvidenceStart + Count;
    }

    private sealed record Match(int Left, int Right, int LeftStart, int RightStart, int Count, string Reason);

    public IReadOnlyList<HistorySource> Sources => sources;
    public IReadOnlyList<Overlap> Overlaps => overlaps;

    public DataMergeAnalysis(IEnumerable<HistorySource> selected, MergeEvidence library)
    {
        sources = selected.ToArray();
        if (sources.Length < 2 || sources.Select(source => source.ArchiveId).Distinct().Count() != sources.Length)
            throw new HistoryEditException("请从不同档案中选择至少两份阅读数据。");
        var identical = sources.Where(source => source.Fingerprint is not null)
            .GroupBy(source => source.Fingerprint).FirstOrDefault(group => group.Count() > 1);
        if (identical is not null)
            throw new HistoryEditException($"「{identical.First().Name}」与「{identical.Skip(1).First().Name}」的 TSV 指纹完全相同。请只保留其中一份。");

        origins = sources.SelectMany(source => source.Data.Lineage.Origins).DistinctBy(item => item.Id).ToArray();
        knownLinks = sources.SelectMany(source => source.Data.Lineage.Links).Concat(library.Links).Distinct().ToArray();
        var identities = new Identities(knownLinks);
        roots = sources.Select(source => source.Data.Lineage.Records.Select(identities.Find).ToArray()).ToArray();
        positions = roots.Select(records =>
        {
            var index = new Dictionary<RecordId, int>();
            for (var position = 0; position < records.Length; position++) index.TryAdd(records[position], position);
            return index;
        }).ToArray();
        var selectedRoots = roots.SelectMany(records => records).ToHashSet();
        originPositions = sources.SelectMany(source => source.Data.Lineage.Records)
            .Concat(knownLinks.SelectMany(link => new[] { link.First, link.Second }))
            .Distinct().Select(id => (Id: id, Root: identities.Find(id))).Where(item => selectedRoots.Contains(item.Root)).ToArray();

        var current = sources.Select(source => source.Data.Evidence(Guid.NewGuid(), source.Name)).ToArray();
        var evidence = current.Concat(origins.Concat(library.Histories).DistinctBy(item => item.Id));
        overlaps = FindMatches(current, evidence, identities).Select((match, number) =>
        {
            var rows = sources[match.Left].Data.History.Rows.Slice(match.LeftStart, match.Count);
            var first = rows[0].Date;
            var last = first;
            long seconds = 0;
            foreach (var row in rows)
            {
                seconds += row.Seconds;
                if (row.Date < first) first = row.Date;
                if (row.Date > last) last = row.Date;
            }
            return new Overlap(number, match.Left, match.Right, match.LeftStart, match.RightStart, match.Count,
                seconds, first, last, match.Reason);
        }).ToArray();
    }

    public DataMergePreview Preview(IReadOnlyDictionary<int, bool> decisions)
    {
        var identities = new Identities(knownLinks);
        var accepted = new List<RecordLink>();
        foreach (var overlap in overlaps)
        {
            if (!decisions.TryGetValue(overlap.Number, out var common) || !common) continue;
            for (var offset = 0; offset < overlap.Count; offset++)
            {
                var left = roots[overlap.Left][overlap.LeftStart + offset];
                var right = roots[overlap.Right][overlap.RightStart + offset];
                if (identities.Join(left, right)) accepted.Add(new(left, right));
            }
        }
        ValidateDecisions(decisions, identities);

        var rows = new List<ReadingHistory.HistoryRow>();
        var recordIds = new List<RecordId>();
        var known = new HashSet<RecordId>();
        var included = new Dictionary<RecordId, (DateOnly Date, long Seconds)>();
        var contributions = new MergeContribution[sources.Length];
        decimal direct = 0, knownSeconds = 0, manualSeconds = 0, total = 0;
        for (var index = 0; index < sources.Length; index++)
        {
            var data = sources[index].Data;
            long sourceTotal = 0, sourceKnown = 0, sourceManual = 0, sourceAdded = 0;
            var before = rows.Count;
            for (var position = 0; position < data.History.RowCount; position++)
            {
                var row = data.History.Rows[position];
                var root = roots[index][position];
                var firstKnown = known.Add(root);
                var representative = identities.Find(root);
                var firstIncluded = included.TryAdd(representative, (row.Date, row.Seconds));
                if (!firstIncluded && included[representative] != (row.Date, row.Seconds))
                    throw new HistoryEditException("对应记录的日期或秒数不同，无法将其视为同一次阅读。");
                sourceTotal += row.Seconds;
                if (!firstKnown) sourceKnown += row.Seconds;
                else if (!firstIncluded) sourceManual += row.Seconds;

                if (!firstIncluded) continue;
                rows.Add(row);
                recordIds.Add(data.Lineage.Records[position]);
                sourceAdded += row.Seconds;
            }
            contributions[index] = new(sourceTotal, sourceKnown, sourceManual, sourceAdded, rows.Count - before);
            direct += sourceTotal;
            knownSeconds += sourceKnown;
            manualSeconds += sourceManual;
            total += sourceAdded;
        }
        ReadingHistory.EnsureKindleTotal(total);

        // Carry the entire equivalence component for each included record.
        // Old archives can then be deleted without orphaning a descendant's matches.
        var lineageLinks = knownLinks.Concat(accepted)
            .Where(link => included.ContainsKey(identities.Find(link.First))).Distinct().ToArray();
        var history = ReadingHistory.FromRows(rows.ToArray());
        return new(new(history, new(recordIds.ToArray(), origins, lineageLinks)),
            history.Summarize(DateOnly.MinValue, DateOnly.MaxValue), direct, knownSeconds, manualSeconds,
            contributions, overlaps.Count(overlap => !decisions.ContainsKey(overlap.Number)));
    }

    private void ValidateDecisions(IReadOnlyDictionary<int, bool> decisions, Identities identities)
    {
        foreach (var records in roots)
        {
            var representatives = new Dictionary<RecordId, RecordId>();
            foreach (var root in records)
            {
                var merged = identities.Find(root);
                if (!representatives.TryAdd(merged, root) && representatives[merged] != root)
                    throw new HistoryEditException("这些范围相互冲突，会合并同一份档案中的独立记录。请选择对应的范围。");
            }
        }
        // A native snapshot can contain identical rows at distinct positions.
        // Keep these positions distinct even if that snapshot is not selected.
        var originalPositions = new Dictionary<(Guid, RecordId), RecordId>();
        foreach (var (id, root) in originPositions)
        {
            var key = (id.Origin, identities.Find(root));
            if (!originalPositions.TryAdd(key, root) && originalPositions[key] != root)
                throw new HistoryEditException("这些范围会把同一原始快照中的多个位置合为一条。请选择对应的范围。");
        }
        foreach (var overlap in overlaps)
        {
            if (!decisions.TryGetValue(overlap.Number, out var common) || common) continue;
            for (var offset = 0; offset < overlap.Count; offset++)
            {
                if (identities.Find(roots[overlap.Left][overlap.LeftStart + offset]) ==
                    identities.Find(roots[overlap.Right][overlap.RightStart + offset]))
                    throw new HistoryEditException("部分已确认范围与标为独立的范围重叠。请调整这些判断。");
            }
        }
    }

    private IEnumerable<Match> FindMatches(HistoryEvidence[] current, IEnumerable<HistoryEvidence> evidence, Identities identities)
    {
        var candidates = new Dictionary<(int, int, int, int, int), Match>();
        foreach (var anchor in evidence)
        {
            if (anchor.Records.Length == 0) continue;
            var ids = anchor.Records.Select(identities.Find).ToArray();
            var alignments = current.Select((source, index) =>
                Align(anchor, ids, source, index)).ToArray();
            for (var left = 0; left < sources.Length; left++)
            for (var right = left + 1; right < sources.Length; right++)
            foreach (var leftRange in alignments[left])
            foreach (var rightRange in alignments[right])
            {
                if (leftRange.Known && rightRange.Known) continue;
                var start = Math.Max(leftRange.EvidenceStart, rightRange.EvidenceStart);
                var end = Math.Min(leftRange.End, rightRange.End);
                if (start >= end) continue;
                var leftStart = leftRange.SourceStart + start - leftRange.EvidenceStart;
                var rightStart = rightRange.SourceStart + start - rightRange.EvidenceStart;
                if (!CanAlign(left, right, leftStart, rightStart, end - start)) continue;

                var reason = $"「{anchor.Name}」第 {start + 1:N0}–{end:N0} 条连续记录（含日期、ID、秒数、标题）";
                var offset = 0;
                while (offset < end - start)
                {
                    if (roots[left][leftStart + offset] == roots[right][rightStart + offset])
                    {
                        offset++;
                        continue;
                    }
                    var first = offset++;
                    while (offset < end - start && roots[left][leftStart + offset] != roots[right][rightStart + offset]) offset++;
                    var count = offset - first;
                    candidates.TryAdd((left, right, leftStart + first, rightStart + first, count),
                        new(left, right, leftStart + first, rightStart + first, count, reason));
                }
            }
        }

        // The same alignment may be found via several versions of one snapshot.
        // Offer the containing range once, with one concrete source of evidence.
        var matches = new List<Match>();
        foreach (var group in candidates.Values.GroupBy(item => (item.Left, item.Right, Shift: item.RightStart - item.LeftStart)))
        {
            var end = 0;
            foreach (var match in group.OrderBy(item => item.LeftStart).ThenByDescending(item => item.Count))
            {
                if (match.LeftStart + match.Count <= end) continue;
                matches.Add(match);
                end = match.LeftStart + match.Count;
            }
        }
        return matches.OrderBy(item => item.Left).ThenBy(item => item.Right).ThenBy(item => item.LeftStart)
            .ThenBy(item => item.RightStart).ThenByDescending(item => item.Count);
    }

    private bool CanAlign(int left, int right, int leftStart, int rightStart, int count)
    {
        for (var offset = 0; offset < count; offset++)
        {
            var leftId = roots[left][leftStart + offset];
            var rightId = roots[right][rightStart + offset];
            if (leftId == rightId) continue;
            if (leftId.Origin == rightId.Origin || positions[left].ContainsKey(rightId) || positions[right].ContainsKey(leftId))
                return false;
        }
        return true;
    }

    private Range[] Align(HistoryEvidence evidence, RecordId[] evidenceIds, HistoryEvidence source, int index)
    {
        if (evidence.Id == source.Id) return [new(0, 0, evidenceIds.Length, true)];
        var locations = positions[index];
        var aligned = new List<Range>();
        var offset = 0;
        var shared = 0;
        while (offset < evidenceIds.Length)
        {
            if (!locations.TryGetValue(evidenceIds[offset], out var start))
            {
                offset++;
                continue;
            }
            var first = offset++;
            while (offset < evidenceIds.Length && locations.TryGetValue(evidenceIds[offset], out var position) &&
                   position == start + offset - first) offset++;
            shared += offset - first;
            aligned.Add(new(first, start, offset - first, true));
        }
        if (shared == evidenceIds.Length || source.Signatures.Length == 0) return aligned.ToArray();

        var prefix = 0;
        while (prefix < evidence.Signatures.Length && prefix < source.Signatures.Length &&
               evidence.Signatures[prefix] == source.Signatures[prefix]) prefix++;
        if (prefix > 0) AddContent(0, 0, prefix);
        if (evidence.Signatures.Length <= source.Signatures.Length)
        {
            foreach (var start in Occurrences(source.Signatures, evidence.Signatures))
                if (start != 0) AddContent(0, start, evidence.Signatures.Length);
        }
        else
        {
            foreach (var start in Occurrences(evidence.Signatures, source.Signatures))
                if (start != 0) AddContent(start, 0, source.Signatures.Length);
        }
        return aligned.ToArray();

        void AddContent(int evidenceStart, int sourceStart, int count)
        {
            var allKnown = true;
            for (var position = 0; position < count; position++)
            {
                var id = evidenceIds[evidenceStart + position];
                if (id == roots[index][sourceStart + position]) continue;
                if (locations.ContainsKey(id)) return;
                allKnown = false;
            }
            if (!allKnown) aligned.Add(new(evidenceStart, sourceStart, count, false));
        }
    }

    // KMP keeps full-snapshot searches linear, including repeated identical rows.
    private static IEnumerable<int> Occurrences(string[] text, string[] pattern)
    {
        var table = new int[pattern.Length];
        for (int index = 1, length = 0; index < pattern.Length; index++)
        {
            while (length > 0 && pattern[index] != pattern[length]) length = table[length - 1];
            if (pattern[index] == pattern[length]) length++;
            table[index] = length;
        }
        for (int index = 0, length = 0; index < text.Length; index++)
        {
            while (length > 0 && text[index] != pattern[length]) length = table[length - 1];
            if (text[index] == pattern[length]) length++;
            if (length != pattern.Length) continue;
            yield return index - length + 1;
            length = table[length - 1];
        }
    }

    private sealed class Identities
    {
        private readonly Dictionary<RecordId, RecordId> parents = new();
        private readonly Dictionary<RecordId, int> sizes = new();

        public Identities(IEnumerable<RecordLink> links)
        {
            foreach (var link in links) Join(link.First, link.Second);
        }

        public RecordId Find(RecordId id)
        {
            if (!parents.TryGetValue(id, out var parent)) return id;
            return parents[id] = Find(parent);
        }

        public bool Join(RecordId first, RecordId second)
        {
            first = Find(first);
            second = Find(second);
            if (first == second) return false;
            var firstSize = sizes.GetValueOrDefault(first, 1);
            var secondSize = sizes.GetValueOrDefault(second, 1);
            if (firstSize < secondSize) (first, second) = (second, first);
            parents[second] = first;
            sizes[first] = firstSize + secondSize;
            sizes.Remove(second);
            return true;
        }
    }
}
