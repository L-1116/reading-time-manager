using ReadingTimeManager;
using ReadingTimeManager.Core;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

internal static partial class Program
{
    private static string TestArchives(string root)
    {
        const long hour = 3600;
        var input = Directory.CreateDirectory(Path.Combine(root, "kindle-usb")).FullName;
        var data = Path.Combine(root, "desktop", "data");
        var instant = new DateTimeOffset(2026, 11, 25, 20, 46, 35, TimeSpan.FromHours(8));
        var library = new ArchiveLibrary(data, () => instant);
        var aRow = "2026-09-26\tA\t180000\t同名阅读";
        var b1 = "2026-09-27\tB\t72000\t同名阅读";
        var b2 = "2026-09-29\tOTHER\t108000\t第三本书";
        var increment = "2026-09-30\tB\t36000\t同名阅读";
        var aFile = Write("A", aRow, aRow);
        var bFile = Write("B", b1, b2);
        var aliasFile = Path.Combine(input, "USB-copy.tsv");
        File.Copy(aFile, aliasFile);
        var aHash = Hash(aFile);
        var a = Import(aFile);
        Equal("2026-11-25 20:46:35", a.Name);
        Equal(2, a.RowCount);
        Equal(100 * hour, a.Seconds);
        Equal(aHash, Hash(Path.Combine(data, "archives", a.Id.ToString("N"), "reading-time.tsv")));
        Equal(3, Directory.EnumerateFiles(input).Count());
        var duplicate = library.Import(aliasFile);
        Assert(duplicate.AlreadyExists, "same bytes did not match a moved file");
        Equal(a.Id, duplicate.Entry.Id);
        File.Move(aFile, aFile + ".offline");
        var b = Import(bFile);
        library = new ArchiveLibrary(data, () => instant);
        Equal(2, library.List().Entries.Count);
        Equal(100 * hour, Total(library.Read(a.Id)));
        instant = instant.AddMinutes(2);
        a = library.Touch(a.Id);
        Equal(a.Id, library.List().Entries[0].Id);
        Equal(instant, a.LastOpened);
        a = library.Rename(a.Id, "两次相同的合法阅读");
        Equal(a.Id, new ArchiveLibrary(data).List().Entries[0].Id);

        var independent = Analyze(a, b);
        Equal(0, independent.Overlaps.Count);
        var first = independent.Preview(new Dictionary<int, bool>());
        Equal(150 * hour, first.Summary.Seconds);
        Equal(4, first.Data.History.RowCount);
        Equal(3, first.Summary.ReadDays);
        Equal(3, first.Summary.BookCount); // Same title, different valid IDs.
        var c = Save(first, a, b);
        Assert(c.Name.EndsWith("（合并）"), "merged default name");
        c = library.Rename(c.Id, "联合档案 C");
        Assert(c.IsMerged, "renaming lost merge flag");
        Equal(150 * hour, Analyze(c, b).Preview(new Dictionary<int, bool>()).Summary.Seconds);
        var cDuplicate = Save(first, a, b);
        RejectEdit(() => Analyze(c, cDuplicate), "指纹完全相同");
        library.Delete(cDuplicate.Id);
        var cFile = Path.Combine(data, "archives", c.Id.ToString("N"), "reading-time.tsv");
        var cHash = Hash(cFile);

        var bNewFile = Write("B2", b1, b2, increment);
        var bNew = Import(bNewFile);
        Equal(60 * hour, bNew.Seconds);
        var newOld = Analyze(b, bNew);
        Equal(1, newOld.Overlaps.Count);
        var pending = newOld.Preview(new Dictionary<int, bool>());
        Equal(1, pending.Pending);
        RejectEdit(() => pending.Finish(), "疑似共同历史");
        Equal(110 * hour, newOld.Preview(Answers(newOld, false)).Finish().History.Summarize(First, Last).Seconds);
        Equal(60 * hour, newOld.Preview(Answers(newOld, true)).Summary.Seconds);
        Equal(4, library.List().Entries.Count); // Closing a preview leaves the archive library intact.

        library.Delete(b.Id);
        Assert(File.Exists(bFile), "deletion touched the external TSV");
        library = new ArchiveLibrary(data, () => instant);
        var delta = Analyze(c, bNew);
        Equal(1, delta.Overlaps.Count);
        Equal(2, delta.Overlaps[0].LeftStart); // B is in the middle of C, after the two A entries.
        var direct = delta.Preview(new Dictionary<int, bool>());
        Equal(210 * hour, direct.Summary.Seconds);
        var confirmed = delta.Preview(Answers(delta, true));
        Equal(160 * hour, confirmed.Summary.Seconds);
        Equal(50m * hour, confirmed.UserConfirmedSeconds);
        Equal(10 * hour, confirmed.Contributions[1].Added);
        var d = Save(confirmed, c, bNew);
        library = new ArchiveLibrary(data, () => instant);
        var again = Analyze(d, bNew).Preview(new Dictionary<int, bool>());
        Equal(0, again.Pending);
        Equal(160 * hour, again.Summary.Seconds);
        Equal(50m * hour + 10m * hour, again.KnownSeconds);
        Equal(0L, again.Contributions[1].Added);
        Equal(cHash, Hash(cFile));
        Equal(aHash, Hash(aFile + ".offline"));

        var dData = library.Read(d.Id);
        var selected = dData.History.ReadBooks(First, Last).Where(reading => reading.Book.Id is "A" or "OTHER").Select(r => r.Book).ToArray();
        var edited = dData with { History = dData.History.MergeBooks(selected, "第三本书", "A") };
        var editedSource = new HistorySource(d.Id, "编辑后的 D", edited, null);
        var afterEdit = new DataMergeAnalysis([editedSource, Source(c), Source(a)], library.ReadMergeEvidence())
            .Preview(new Dictionary<int, bool>());
        Equal(160 * hour, afterEdit.Summary.Seconds);
        Equal(250m * hour, afterEdit.KnownSeconds);
        Equal(2, afterEdit.Summary.BookCount);
        var savedEdit = Save(afterEdit, d, c, a);

        var exportFolder = Directory.CreateDirectory(Path.Combine(root, "exported-composite")).FullName;
        var exported = Path.Combine(exportFolder, "reading-time.tsv");
        Equal<string?>(null, library.Export(edited, exported).ReceiptError);
        var exportedHash = Hash(exported);
        var unchanged = Import(exported);
        Assert(unchanged.IsMerged || unchanged.Id != d.Id, "edited export must not replace the original archive");
        var returned = Write("returned", File.ReadAllLines(exported).Skip(1).Append(increment).ToArray());
        var importedAgain = Import(returned);
        Equal(170 * hour, importedAgain.Seconds);
        // The added line exactly equals an earlier line in the export. It is a new occurrence.
        var reused = Analyze(savedEdit, importedAgain).Preview(new Dictionary<int, bool>());
        Equal(0, reused.Pending);
        Equal(170 * hour, reused.Summary.Seconds);
        Equal(10 * hour, reused.Contributions[1].Added);
        RejectEdit(() => library.Export(edited, exported), "已有同名");
        Equal(exportedHash, Hash(exported));

        var common = "2026-09-26\tCOMMON\t600\t公共前缀";
        var multi1 = Import(Write("multi1", common, "2026-09-26\tX\t120\t一"));
        var multi2 = Import(Write("multi2", common, "2026-09-26\tY\t180\t二"));
        var multi3 = Import(Write("multi3", common, "2026-09-27\tZ\t240\t三"));
        var multi = Analyze(multi1, multi2, multi3);
        Equal(3, multi.Overlaps.Count);
        var all = multi.Preview(Answers(multi, true));
        Equal(1140L, all.Summary.Seconds);
        Equal(2, all.Summary.ReadDays);
        Equal(4, all.Summary.BookCount);
        Equal(1200m, all.UserConfirmedSeconds);
        var contradictory = Answers(multi, true);
        contradictory[0] = false;
        RejectEdit(() => multi.Preview(contradictory), "重叠");
        Equal(2340L, multi.Preview(Answers(multi, false)).Finish().History.Summarize(First, Last).Seconds);

        // Two imported composites share an internal historical span, with
        // neither composite starting with the shared history.
        Import(Write("anchor", b1, b2));
        var left = Import(Write("left-composite", aRow, b1, b2, common));
        var right = Import(Write("right-composite", common, b1, b2, increment));
        var anchored = Analyze(left, right);
        Assert(anchored.Overlaps.Any(item => item.LeftStart == 1 && item.RightStart == 1 && item.Count == 2),
            "a saved intermediate history did not bridge two interior spans: " + string.Join("; ", anchored.Overlaps));

        var singleton = Import(Write("one-read", common));
        var repeated = Import(Write("two-reads", common, common));
        var ambiguous = Analyze(singleton, repeated);
        Equal(2, ambiguous.Overlaps.Count);
        Equal(1800L, ambiguous.Preview(Answers(ambiguous, false)).Summary.Seconds);
        RejectEdit(() => ambiguous.Preview(Answers(ambiguous, true)), "冲突");
        var oneMatch = Answers(ambiguous, false);
        oneMatch[0] = true;
        Equal(1200L, ambiguous.Preview(oneMatch).Summary.Seconds);

        var unavailable = Path.Combine(root, "blocked-data");
        File.WriteAllText(unavailable, "blocked");
        try
        {
            new ArchiveLibrary(unavailable).Import(bFile);
            throw new InvalidOperationException("unwritable data folder reported success");
        }
        catch (IOException) { }

        var skipped = Path.Combine(data, "archives", ".staging-test");
        Directory.CreateDirectory(skipped);
        File.WriteAllText(Path.Combine(skipped, "metadata.json"), "{");
        Assert(library.List().Warnings.Count == 0, "interrupted staging surfaced as a published archive");
        Console.WriteLine("PASS: portable archives, atomic staging, restart, file fingerprint, C+B2=160h, history in the middle, multi-source choices, record multiplicity, lineage after edits/deletion, and export-return-append.");
        return exported;

        string Write(string name, params string[] rows)
        {
            var path = Path.Combine(input, name + ".tsv");
            File.WriteAllText(path, Header + string.Join('\n', rows) + "\n", new UTF8Encoding(false));
            return path;
        }
        ArchiveEntry Import(string path) => library.Import(path).Entry;
        ArchiveEntry Save(DataMergePreview preview, params ArchiveEntry[] sources) =>
            library.Save(preview.Finish(), true, sources.Select(entry => entry.Id));
        HistorySource Source(ArchiveEntry entry) => new(entry.Id, entry.Name, library.Read(entry.Id), entry.Fingerprint);
        DataMergeAnalysis Analyze(params ArchiveEntry[] entries) => new(entries.Select(Source), library.ReadMergeEvidence());
        long Total(ArchiveData value) => value.History.Summarize(First, Last).Seconds;
    }

    private static Dictionary<int, bool> Answers(DataMergeAnalysis analysis, bool value) =>
        analysis.Overlaps.ToDictionary(overlap => overlap.Number, _ => value);

    private static void TestKindleMerged(string exported, string root, string awk, string script, string[] daemonArgs)
    {
        var initial = ReadingHistory.Load(exported);
        CompareAwk(initial, exported, Path.Combine(root, "composite-awk"), awk, script);
        foreach (var (daemon, index) in daemonArgs.Skip(1).Select((file, index) => (file, index)))
        {
            var sandbox = Directory.CreateDirectory(Path.Combine(root, $"composite-daemon-{index}")).FullName;
            var candidate = Path.Combine(sandbox, "reading-time.tsv");
            File.Copy(exported, candidate);
            RunDaemonAppend(Path.GetFullPath(daemonArgs[0]), daemon, sandbox);
            Assert(File.ReadAllBytes(candidate).AsSpan().StartsWith(File.ReadAllBytes(exported)), "daemon rewrote composite history");
            var appended = ReadingHistory.Load(candidate);
            Equal(initial.RowCount + 2, appended.RowCount);
            Equal(initial.Summarize(First, Last).Seconds + 135L, appended.Summarize(First, Last).Seconds);
            CompareAwk(appended, candidate, Path.Combine(sandbox, "composite-append-awk"), awk, script);
        }
        Console.WriteLine("PASS: multi-file output and daemon-appended output agree with original Kindle aggregation.");
    }

    private static void TestWpfArchives(MainWindow window, ArchiveLibrary library, ArchiveView first, ArchiveView second, string fixture, string? snapshots)
    {
        var firstEntry = first.Entry;
        var secondEntry = second.Entry;
        Equal(3, window.OpenTabCount);
        window.SelectHome();
        Equal<ArchiveView?>(null, window.ActiveView);
        Has(window.TestSurface, "最近打开");
        Snap(window.TestSurface, snapshots, "archive-home");
        var nameBox = new TextBox { Text = "旅行时的阅读" };
        Pump(window.RenameArchiveAsync(first.Entry.Id, nameBox.Text));
        Equal(nameBox.Text, first.Entry.Name);
        Equal(nameBox.Text, library.List().Entries.Single(e => e.Id == first.Entry.Id).Name);
        firstEntry = first.Entry;
        Pump(window.OpenArchiveAsync(firstEntry));
        Assert(ReferenceEquals(first, window.ActiveView), "opening an existing archive duplicated its tab");
        Has(first, "1小时58分", "全部历史");
        Click(first, button => Caption(button) == "按年");
        var page = (ScrollViewer)first.FindName("PageScroll");
        Snap(window.TestSurface, null, "tabs-small", 890, 615);
        page.ScrollToVerticalOffset(110);
        Snap(window.TestSurface, null, "tabs-scroll", 890, 615);
        var savedOffset = page.VerticalOffset;
        Pump(window.OpenArchiveAsync(secondEntry));
        Equal(true, Elements(second).OfType<CheckBox>().Single().IsChecked);
        Equal(1, Elements(second).OfType<ListBox>().Single().Items.Count);
        Pump(window.OpenArchiveAsync(firstEntry));
        Snap(window.TestSurface, null, "tabs-return", 890, 615);
        Equal(savedOffset, page.VerticalOffset);

        Click(first, button => Caption(button).Contains("阅读书籍"));
        Click(first, button => Caption(button) == "合并书籍");
        Snap(window.TestSurface, null, "edit-before-switch");
        var books = first.WorkingData.History.ReadBooks(First, Last).ToArray();
        var list = Elements(first).OfType<ListBox>().Single();
        var choices = VisualChildren(list).OfType<CheckBox>().Where(box => box.Visibility == Visibility.Visible).ToArray();
        Equal(2, choices.Length);
        foreach (var box in choices) box.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Pump(window.OpenArchiveAsync(secondEntry));
        Assert(!second.IsDirty, "edit state leaked to another tab");
        Pump(window.OpenArchiveAsync(firstEntry));
        first.ApplySelectedMerge(books[0].Book.Title, books[0].Book.Id);
        Assert(first.IsDirty && !second.IsDirty, "working data not isolated");
        Equal(1, first.WorkingData.History.Summarize(First, Last).BookCount);
        var exit = window.ConfirmExitAsync(_ => MainWindow.DirtyChoice.Cancel);
        Pump(exit);
        Equal(false, exit.Result);
        Pump(window.CloseArchiveAsync(first, _ => MainWindow.DirtyChoice.Cancel));
        Equal(3, window.OpenTabCount);
        Pump(window.OpenArchiveAsync(secondEntry));
        Assert(!Elements(second).OfType<Button>().Single(button => Caption(button) == "撤销").IsEnabled, "undo leaked to other tab");
        Pump(window.OpenArchiveAsync(firstEntry));
        Click(first, button => Caption(button) == "撤销");
        Assert(!first.IsDirty, "undo after switching did not restore baseline");

        Click(first, button => Caption(button) == "合并书籍");
        Snap(window.TestSurface, null, "second-edit");
        foreach (var box in VisualChildren(Elements(first).OfType<ListBox>().Single()).OfType<CheckBox>()
            .Where(box => box.Visibility == Visibility.Visible))
            box.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        first.ApplySelectedMerge(books[0].Book.Title, books[0].Book.Id);
        Assert(first.IsDirty, "failed to make a second edit for the close prompt test");
        var count = library.List().Entries.Count;
        TestWpfMergeDialog(library, first, second, snapshots);
        Pump(window.CloseArchiveAsync(first, _ => MainWindow.DirtyChoice.Save));
        Equal(2, window.OpenTabCount);
        Equal(count + 1, library.List().Entries.Count);
        Equal(2, library.Read(firstEntry.Id).History.Summarize(First, Last).BookCount);
        var savedEdit = library.List().Entries.Single(entry => entry.Sources.Contains(firstEntry.Id));
        Equal(1, library.Read(savedEdit.Id).History.Summarize(First, Last).BookCount);
        Pump(window.CloseArchiveAsync(second, _ => MainWindow.DirtyChoice.Discard));
        Equal(1, window.OpenTabCount);
        Equal(count + 1, library.List().Entries.Count);

        var restarted = new MainWindow(() => Today, library);
        Equal(0, restarted.OpenTabCount);
        Has(restarted.TestSurface, "最近打开");
        Pump(restarted.OpenArchiveAsync(firstEntry));
        Has(restarted.ActiveView!, "每日时长");
        Equal("旅行时的阅读", restarted.ActiveView!.Entry.Name);
        Equal(1, restarted.OpenTabCount);
        Equal(ReadingHistory.Load(fixture).RowCount, restarted.ActiveView!.WorkingData.History.RowCount);

        var reloadOrigin = Path.Combine(Path.GetDirectoryName(fixture)!, "reload-origin.tsv");
        File.Copy(fixture, reloadOrigin);
        Pump(window.OpenAsync(reloadOrigin));
        var imported = window.ActiveView!;
        File.AppendAllText(reloadOrigin, "2026-09-30\tBOOK1\t50\t合成样本：月球漫步\n");
        Click(imported, button => Caption(button) == "重读源 TSV");
        WaitUntil(() => window.ActiveView is { } current && current.Entry.Id != imported.Entry.Id, "source reload never opened a new snapshot");
        Equal(2, imported.WorkingData.History.RowCount);
        Equal(3, window.ActiveView!.WorkingData.History.RowCount);
        TestWpfSuspicions(library, imported, window.ActiveView, snapshots);
        TestLongOverlap(Path.GetDirectoryName(fixture)!, (Style)first.FindResource(typeof(Button)), snapshots);
        foreach (var partial in new[] { false, true })
            TestQuarterMerge(Path.GetDirectoryName(fixture)!, (Style)first.FindResource(typeof(Button)), snapshots, partial);
        Console.WriteLine("PASS: WPF home/restart, tab deduplication, filters and scroll, isolated working data/undo, and save/discard/cancel handling.");
    }

    private static void TestQuarterMerge(string root, Style style, string? snapshots, bool partial)
    {
        var prefix = partial ? "transfer" : "quarter";
        var library = new ArchiveLibrary(Path.Combine(root, prefix));
        string[] titles = ["山川地理", "海洋图鉴", "月球漫步", "城市与河流"];
        string Series(int start, int count) => string.Concat(Enumerable.Range(start, count).Select(i =>
            $"{new DateOnly(2026, 1, 1).AddDays(i):yyyy-MM-dd}\tB{i % 4}\t{900 + i % 3 * 300}\t{titles[i % 4]}\n"));
        ArchiveEntry Create(string name, string rows)
        {
            var file = Path.Combine(root, prefix + ".tsv");
            File.WriteAllText(file, Header + rows);
            return library.Rename(library.Import(file).Entry.Id, name);
        }
        var early = Series(0, 75);
        var bridge = Series(75, 15);
        var later = Series(90, 90);
        if (partial) Create("换机前两周的快照", bridge);
        var a = Create(partial ? "旧设备 · 第一季度" : "第一季度 · 3 月底备份", early + bridge);
        var b = partial ? Create("新设备 · 第二季度及迁移记录", bridge + "2026-03-31\tB3\t600\t城市与河流\n" + later)
                        : Create("第二季度末 · 上半年累计", early + bridge + later);
        var dialog = new DataMergeWindow([new(a, null, null), new(b, null, null)], library, style);
        var surface = (FrameworkElement)dialog.Content;
        foreach (var box in Elements(surface).OfType<CheckBox>()) box.IsChecked = true;
        Click(surface, button => Caption(button) == "分析重复历史");
        WaitUntil(() => Elements(surface).OfType<TextBlock>().Any(t => t.Text.Contains("个疑似范围待判断")), prefix);
        Snap(surface, snapshots, prefix + "-analysis", 820, 690);
        Click(surface, button => Caption(button) == "对照日历与书籍");
        var detail = (FrameworkElement)dialog.Content;
        Snap(detail, snapshots, prefix + "-calendar", 820, 820);
        Has(detail, partial ? "全部 15 条" : "全部 90 条");
        if (partial) Has(detail, "其他阅读", "城市与河流");
        Elements(detail).OfType<Expander>().Single().IsExpanded = true;
        Snap(detail, snapshots, prefix + "-books", 820, 990);
        Click(detail, button => Caption(button) == "同一次阅读 · 只计一次");
        WaitUntil(() => Elements(surface).OfType<Button>().Any(btn => Caption(btn) == "确认并保存新档案" && btn.IsEnabled), prefix);
        Has(surface, partial ? "60小时10分" : "60小时0分", partial ? "手动确认排除 5小时0分" : "手动确认排除 30小时0分");
        Snap(surface, snapshots, prefix + "-result", 820, 690);
    }

    private static void TestLongOverlap(string root, Style style, string? snapshots)
    {
        var library = new ArchiveLibrary(Path.Combine(root, "long-archive"));
        var common = Header + string.Concat(Enumerable.Range(0, 2327).Select(i =>
            $"{new DateOnly(2025, 7, 13).AddDays(i / 25 * 4):yyyy-MM-dd}\tB{i % 3}\t60\t{new[] { "月球漫步", "海洋图鉴", "山川地理" }[i % 3]}\n"));
        var file = Path.Combine(root, "history.tsv");
        ArchiveEntry Create(string name, string more)
        {
            File.WriteAllText(file, common + more);
            return library.Rename(library.Import(file).Entry.Id, name);
        }
        var a = Create("旧设备", "2026-07-20\tB0\t50\t月球漫步\n");
        var b = Create("新设备", "2026-07-20\tB0\t80\t月球漫步\n");
        var dialog = new DataMergeWindow([new(a, null, null), new(b, null, null)], library, style);
        var surface = (FrameworkElement)dialog.Content;
        foreach (var box in Elements(surface).OfType<CheckBox>()) box.IsChecked = true;
        Click(surface, button => Caption(button) == "分析重复历史");
        WaitUntil(() => Elements(surface).OfType<TextBlock>().Any(t => t.Text.Contains("个疑似范围待判断")), "long comparison");
        Click(surface, button => Caption(button) == "对照日历与书籍");
        var detail = (FrameworkElement)dialog.Content;
        Snap(detail, snapshots, "compare-long", 810, 735);
        Has(detail, "疑似部分分书汇总相同，其他阅读有差异", "50秒", "1分20秒", "38小时47分");
        var months = Elements(detail).OfType<ComboBox>().Single();
        months.SelectedIndex = 0;
        Has(detail, "2025 年 7 月 13 日");
        Click(detail, button => Caption(button) == "下一天");
        Has(detail, "2025 年 7 月 17 日");
        Click(detail, button => Caption(button) == "独立阅读 · 都保留");
        Equal(2, Elements(surface).OfType<ComboBox>().Single().SelectedIndex);
        WaitUntil(() => Elements(surface).OfType<Button>().Any(btn => Caption(btn) == "确认并保存新档案" && btn.IsEnabled), "long preview");
        Equal(2, library.List().Entries.Count);
    }

    private static void TestWpfMergeDialog(ArchiveLibrary library, ArchiveView first, ArchiveView second, string? snapshots)
    {
        var dialog = new DataMergeWindow([
            new(first.Entry, first.SavedData, first.WorkingData),
            new(second.Entry, second.SavedData, null)
        ], library, (Style)first.FindResource(typeof(Button)));
        var surface = (FrameworkElement)dialog.Content;
        var boxes = Elements(surface).OfType<CheckBox>().ToArray();
        boxes[0].IsChecked = boxes[1].IsChecked = true;
        var analyze = Elements(surface).OfType<Button>().Single(button => Caption(button) == "分析重复历史");
        Assert(!analyze.IsEnabled, "dirty source version was selected implicitly");
        Elements(surface).OfType<ComboBox>().Single().SelectedIndex = 1;
        Assert(analyze.IsEnabled, "working data option didn't enable analysis");
        Snap(surface, snapshots, "merge-data-select", 800, 700);
        Click(surface, button => Caption(button) == "分析重复历史");
        WaitUntil(() => Elements(surface).OfType<Button>().Any(button => Caption(button) == "确认并保存新档案" && button.IsEnabled),
            "merge preview confirmation did not unlock");
        Has(surface, "合并分析", "工作数据", "直接相加", "预计合并时长");
        Snap(surface, snapshots, "merge-data-preview", 800, 700);
        Assert(dialog.Result is null, "preview published without confirmation");
    }

    private static void TestWpfSuspicions(ArchiveLibrary library, ArchiveView first, ArchiveView second, string? snapshots)
    {
        var count = library.List().Entries.Count;
        var dialog = new DataMergeWindow([new(first.Entry, first.SavedData, null), new(second.Entry, second.SavedData, null)],
            library, (Style)first.FindResource(typeof(Button)));
        var surface = (FrameworkElement)dialog.Content;
        foreach (var choice in Elements(surface).OfType<CheckBox>()) choice.IsChecked = true;
        Click(surface, button => Caption(button) == "分析重复历史");
        WaitUntil(() => Elements(surface).OfType<TextBlock>().Any(element => element.Text.Contains("个疑似范围待判断")),
            "uncertain preview did not require judgment");
        var confirm = Elements(surface).OfType<Button>().Single(button => Caption(button) == "确认并保存新档案");
        Assert(!confirm.IsEnabled, "uncertain preview allowed saving before judgment");
        var decision = Elements(surface).OfType<ComboBox>().Single();
        Snap(surface, snapshots, "merge-data-suspected", 800, 700);
        Click(surface, button => Caption(button) == "对照日历与书籍");
        var detail = (FrameworkElement)dialog.Content;
        Snap(detail, snapshots, "compare-days", 810, 735);
        Has(detail, "全部 2 条", "合成样本：月球漫步", "1小时12分", "BOOK1");
        var overview = Elements(detail).OfType<Expander>().Single();
        overview.IsExpanded = true;
        Snap(detail, snapshots, "compare-books", 810, 735);
        Has(detail, "BOOK2", "海洋图鉴", "A    46分", "B    46分");
        overview.IsExpanded = false;
        Click(detail, button => Caption(button) == "上一天");
        Has(detail, "合成样本：海洋图鉴", "46分");
        Click(detail, button => Caption(button) == "30");
        Has(detail, "当天无记录", "其他阅读", "50秒");
        Snap(detail, snapshots, "compare-narrow", 580, 425);
        Click(detail, button => Caption(button) == "返回分析");
        Equal(0, decision.SelectedIndex);
        Click(surface, button => Caption(button) == "对照日历与书籍");
        Click((FrameworkElement)dialog.Content, button => Caption(button) == "同一次阅读 · 只计一次");
        Equal(1, decision.SelectedIndex);
        WaitUntil(() => confirm.IsEnabled, "confirmed overlap did not unlock saving");
        Has(surface, "手动确认排除 1小时58分");
        decision.SelectedIndex = 2;
        WaitUntil(() => confirm.IsEnabled, "retaining independent records did not unlock saving");
        Has(surface, "手动确认排除 0秒");
        Click(surface, button => Caption(button) == "返回选择");
        Assert(dialog.Result is null, "returning from preview committed an output");
        Equal(count, library.List().Entries.Count);
    }

    private static void WaitUntil(Func<bool> condition, string message)
    {
        var timeout = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeout) throw new InvalidOperationException(message);
            Pump(Task.Delay(10));
        }
    }

    private static IEnumerable<DependencyObject> VisualChildren(DependencyObject item)
    {
        yield return item;
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(item); index++)
        foreach (var child in VisualChildren(System.Windows.Media.VisualTreeHelper.GetChild(item, index))) yield return child;
    }
}
