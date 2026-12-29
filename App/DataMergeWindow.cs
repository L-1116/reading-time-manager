using ReadingTimeManager.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using static ReadingTimeManager.ArchiveView;

namespace ReadingTimeManager;

public partial class MainWindow
{
    private async void MergeData(object sender, RoutedEventArgs args)
    {
        var candidates = catalog.Entries.Select(entry =>
        {
            var view = tabs.Find(tab => tab.View.Entry.Id == entry.Id)?.View;
            return new DataMergeWindow.Candidate(entry, view?.SavedData, view?.IsDirty == true ? view.WorkingData : null);
        }).ToArray();
        var dialog = new DataMergeWindow(candidates, library, (Style)FindResource(typeof(Button))) { Owner = this, Icon = Icon };
        if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
        var sources = dialog.SourceIds.SelectMany(id => new[] { id }.Concat(catalog.Entries.Single(entry => entry.Id == id).Sources)).Distinct().ToArray();
        await RunAsync("无法保存合并档案", async () =>
        {
            var entry = await Task.Run(() => library.Save(result, isMerged: true, sources));
            await OpenArchiveCoreAsync(entry);
            SetNotice($"已创建合并档案「{entry.Name}」。");
        });
    }
}

internal sealed partial class DataMergeWindow : Window
{
    internal sealed record Candidate(ArchiveEntry Entry, ArchiveData? Saved, ArchiveData? Working);
    private sealed record Input(Candidate Candidate, ComboBox? Version);
    private readonly ArchiveLibrary library;
    private readonly List<Input> selected = [];
    private readonly Dictionary<int, bool> decisions = new();
    private readonly StackPanel page = new();
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
    private readonly ScrollViewer scroll;
    private readonly TextBlock status = Text("", 13, top: 8, wrap: true);
    private DataMergeAnalysis? analysis;
    private Button? confirm;
    private DataMergePreview? ready;
    private StackPanel? preview;
    private int generation;
    private bool withPreview, closed;

    internal ArchiveData? Result { get; private set; }
    internal Guid[] SourceIds => selected.Select(source => source.Candidate.Entry.Id).ToArray();

    internal DataMergeWindow(Candidate[] candidates, ArchiveLibrary library, Style buttonStyle)
    {
        this.library = library;
        Title = "合并阅读数据";
        Width = 830;
        Height = 770;
        MinWidth = 600;
        MinHeight = 460;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        Background = Soft;
        Foreground = Ink;
        UseLayoutRounding = true;
        Resources[typeof(Button)] = buttonStyle;
        Closed += (_, _) => { closed = true; generation++; };
        scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };

        var layout = new DockPanel();
        DockPanel.SetDock(actions, Dock.Bottom);
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(status);
        layout.Children.Add(scroll);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Content = new Border { Background = Soft, Padding = new(20, 15, 20, 15), Child = layout };

        var picker = new StackPanel();
        picker.Children.Add(Text("选择阅读档案", 24, bold: true));
        picker.Children.Add(Text("按勾选顺序保留记录。共同记录的标题或 ID 有差异时，以排在前面的档案为准。", 13, muted: true, top: 5, wrap: true));
        var selection = Text("", 13, muted: true, top: 8, wrap: true);
        picker.Children.Add(selection);
        var analyze = ActionButton("分析重复历史", () => { }, enabled: false, selected: true);
        analyze.Click += async (_, _) => await AnalyzeAsync();
        foreach (var candidate in candidates)
        {
            var card = Card(picker, 8);
            var check = new CheckBox { Content = Text(candidate.Entry.Name, 15, bold: true, wrap: true) };
            AutomationProperties.SetName(check, candidate.Entry.Name);
            card.Children.Add(check);
            var stats = Text("", 13, muted: true, top: 5, wrap: true);
            card.Children.Add(stats);
            ComboBox? version = null;
            if (candidate.Working is not null)
            {
                card.Children.Add(Text("此标签页有未保存修改。请选择参与合并的数据。", 13, top: 5, wrap: true));
                version = new ComboBox { ItemsSource = new[] { "已保存档案", "当前标签页工作数据" }, MinHeight = 31, Margin = new(0, 5, 0, 0) };
                AutomationProperties.SetName(version, $"{candidate.Entry.Name} 的数据版本");
                card.Children.Add(version);
                version.SelectionChanged += (_, _) => { UpdateStats(); UpdateSelection(); };
            }
            var item = new Input(candidate, version);
            check.Checked += (_, _) => { selected.Add(item); UpdateSelection(); };
            check.Unchecked += (_, _) => { selected.Remove(item); UpdateSelection(); };
            UpdateStats();

            void UpdateStats()
            {
                var entry = candidate.Entry;
                var working = version?.SelectedIndex == 1
                    ? candidate.Working!.History.Summarize(DateOnly.MinValue, DateOnly.MaxValue) : null;
                stats.Text = $"{Duration(working?.Seconds ?? entry.Seconds)}  ·  {working?.ReadDays ?? entry.ReadDays} 天  ·  {working?.BookCount ?? entry.BookCount} 本书" +
                    (entry.IsMerged ? "  ·  合并档案" : "") + (candidate.Saved is not null ? "  ·  已打开" : "");
            }
        }
        ShowPicker();

        void UpdateSelection()
        {
            analyze.IsEnabled = selected.Count >= 2 && selected.All(item => item.Version is null || item.Version.SelectedIndex >= 0);
            selection.Text = selected.Count == 0 ? "" : "合并顺序  " + string.Join(" → ", selected.Select(item => item.Candidate.Entry.Name));
        }

        void ShowPicker()
        {
            generation++;
            withPreview = false;
            ready = null;
            status.Text = "";
            page.Children.Clear();
            page.Children.Add(picker);
            scroll.ScrollToTop();
            actions.Children.Clear();
            actions.Children.Add(CancelButton());
            actions.Children.Add(analyze);
        }

        async Task AnalyzeAsync()
        {
            analyze.IsEnabled = false;
            picker.IsEnabled = false;
            status.Text = "正在比较选中档案与本地历史…";
            var inputs = selected.Select(input => (input.Candidate, UseWorking: input.Version?.SelectedIndex == 1)).ToArray();
            try
            {
                analysis = await Task.Run(() => new DataMergeAnalysis(inputs.Select(input =>
                {
                    var (candidate, useWorking) = input;
                    var entry = candidate.Entry;
                    return new HistorySource(entry.Id, entry.Name + (useWorking ? "（工作数据）" : ""),
                        useWorking ? candidate.Working! : candidate.Saved ?? library.Read(entry.Id),
                        useWorking ? null : entry.Fingerprint);
                }), library.ReadMergeEvidence()));
                if (closed) return;
                decisions.Clear();
                withPreview = true;
                status.Text = "";
                page.Children.Clear();
                actions.Children.Clear();
                var back = ActionButton("返回选择", ShowPicker);
                back.Margin = new(0, 0, 8, 0);
                actions.Children.Add(back);
                actions.Children.Add(CancelButton());
                confirm = ActionButton("确认并保存新档案", () =>
                {
                    Result = ready!.Finish();
                    DialogResult = true;
                }, enabled: false, selected: true);
                actions.Children.Add(confirm);
                BuildPreview();
                scroll.ScrollToTop();
                await UpdatePreviewAsync();
            }
            catch (Exception error) when (MainWindow.IsFileError(error)) { status.Text = error.Message; }
            finally { picker.IsEnabled = true; UpdateSelection(); }
        }
    }

    private static Button CancelButton() => new() { Content = "取消", IsCancel = true, Margin = new(0, 0, 8, 0) };

    private void BuildPreview()
    {
        var current = analysis!;
        page.Children.Add(Text("合并分析", 24, bold: true));
        preview = Card(page, 9);
        if (current.Overlaps.Count == 0) return;
        var explanation = Card(page, 10);
        explanation.Children.Add(Text($"疑似共同历史 · {current.Overlaps.Count:N0} 个范围", 17, bold: true));
        explanation.Children.Add(Text("如果两份档案来自同一段阅读，只计一次。如果是分开读的，两份都保留。可先对照日历和书籍，再判断整段记录。", 13, muted: true, top: 6, wrap: true));
        var options = new List<ComboBox>();
        foreach (var overlap in current.Overlaps)
        {
            var card = Card(page, 8);
            var endLeft = overlap.LeftStart + overlap.Count;
            var endRight = overlap.RightStart + overlap.Count;
            var left = current.Sources[overlap.Left].Name;
            var right = current.Sources[overlap.Right].Name;
            card.Children.Add(Text($"{overlap.FirstDate:yyyy-MM-dd} 至 {overlap.LastDate:yyyy-MM-dd}    ·    {Duration(overlap.Seconds)}", 16, bold: true, wrap: true));
            card.Children.Add(Text($"A   {left}    ↔    B   {right}", 14, top: 5, wrap: true));
            var tools = new WrapPanel { Margin = new(0, 10, 0, 0) };
            var choice = new ComboBox { ItemsSource = new[] { "待判断", "共同历史 · 只计一次", "独立记录 · 两份都保留" },
                SelectedIndex = 0, Width = 195, MinHeight = 35, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(choice, $"疑似范围 {overlap.Number + 1} 的判断");
            var compare = ActionButton("对照日历与书籍", () => ShowComparison(current, overlap, choice), selected: true);
            compare.Margin = new(0, 0, 10, 0);
            tools.Children.Add(compare);
            tools.Children.Add(choice);
            card.Children.Add(tools);
            card.Children.Add(new Expander { Header = $"查看 {overlap.Count:N0} 条记录的匹配依据", Margin = new(0, 9, 0, 0),
                Content = Text($"A 第 {overlap.LeftStart + 1:N0}–{endLeft:N0} 条 ↔ B 第 {overlap.RightStart + 1:N0}–{endRight:N0} 条\n{overlap.Evidence}",
                    13, muted: true, top: 5, wrap: true) });
            options.Add(choice);
            choice.SelectionChanged += async (_, _) =>
            {
                if (choice.SelectedIndex == 0) decisions.Remove(overlap.Number);
                else decisions[overlap.Number] = choice.SelectedIndex == 1;
                await UpdatePreviewAsync();
            };
        }
        if (options.Count > 1)
        {
            var keep = ActionButton("保留全部未判断范围", async () =>
            {
                // Update the model together before rebuilding the preview.
                withPreview = false;
                foreach (var choice in options.Where(item => item.SelectedIndex == 0)) choice.SelectedIndex = 2;
                withPreview = true;
                await UpdatePreviewAsync();
            });
            keep.HorizontalAlignment = HorizontalAlignment.Left;
            keep.Margin = new(0, 7, 0, 0);
            explanation.Children.Add(keep);
        }
    }

    private async Task UpdatePreviewAsync()
    {
        if (!withPreview) return;
        var version = ++generation;
        var current = analysis!;
        var answers = new Dictionary<int, bool>(decisions);
        ready = null;
        confirm!.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => current.Preview(answers));
            if (version != generation) return;
            preview!.Children.Clear();
            Metrics(preview, ("直接相加", FormatDuration(result.DirectSeconds)), ("来源已确认排除", FormatDuration(result.KnownSeconds)),
                (result.Pending > 0 ? "暂计合并时长" : "预计合并时长", Duration(result.Summary.Seconds)));
            preview.Children.Add(Text($"累计 {result.Summary.ReadDays:N0} 个阅读日 · {result.Summary.BookCount:N0} 本书 · 手动确认排除 {FormatDuration(result.UserConfirmedSeconds)}",
                13, top: 9, wrap: true));
            for (var index = 0; index < current.Sources.Count; index++)
            {
                var item = result.Contributions[index];
                preview.Children.Add(Text(current.Sources[index].Name, 14, bold: true, top: 8, wrap: true));
                var excluded = current.Sources[index].Data.History.RowCount - item.AddedRows;
                preview.Children.Add(Text($"原有 {Duration(item.Total)}  ·  排除 {Duration(item.Confirmed + item.ConfirmedByUser)}（{excluded:N0} 条）  ·  新增 {Duration(item.Added)}（{item.AddedRows:N0} 条）",
                    13, muted: true, top: 3, wrap: true));
                var bar = new Grid { Height = 6, Background = Rule, Margin = new(0, 4, 0, 3) };
                if (item.Total > 0)
                {
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - (double)item.Added / item.Total, GridUnitType.Star) });
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)item.Added / item.Total, GridUnitType.Star) });
                    var added = new Border { Background = Accent };
                    Grid.SetColumn(added, 1);
                    bar.Children.Add(added);
                }
                preview.Children.Add(bar);
            }
            if (result.KnownSeconds > 0 || result.Contributions.Sum(item => (long)item.AddedRows) <
                current.Sources.Sum(source => (long)source.Data.History.RowCount))
                preview.Children.Add(Text("来源判断依据  已保存的记录身份、本机导出指纹或此前确认的对应关系。",
                    13, muted: true, top: 7, wrap: true));

            status.Text = result.Pending > 0 ? $"还有 {result.Pending:N0} 个疑似范围待判断。" : "";
            if (result.Pending != 0) return;
            ready = result;
            confirm.IsEnabled = true;
        }
        catch (HistoryEditException error)
        {
            if (version != generation) return;
            preview!.Children.Clear();
            preview.Children.Add(Text("当前判断无法生成结果", 16, bold: true));
            status.Text = error.Message;
        }
    }

    private static string FormatDuration(decimal seconds) => seconds <= long.MaxValue
        ? Duration((long)seconds) : $"{(seconds / 3600).ToString("N0", CultureInfo.CurrentCulture)} 小时";
}
