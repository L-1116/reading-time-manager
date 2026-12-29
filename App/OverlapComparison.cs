using ReadingTimeManager.Core;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using static ReadingTimeManager.ArchiveView;

namespace ReadingTimeManager;

internal sealed partial class DataMergeWindow
{
    private static readonly Brush Mint = ColorBrush(207, 235, 225);
    private static readonly Brush Other = ColorBrush(231, 232, 229);

    private void ShowComparison(DataMergeAnalysis current, Overlap range, ComboBox choice)
    {
        var original = Content;
        var offset = scroll.VerticalOffset;
        var left = new OverlapSide(current.Sources[range.Left], range.LeftStart, range.Count);
        var right = new OverlapSide(current.Sources[range.Right], range.RightStart, range.Count);
        var dates = left.MatchedDates.Union(right.MatchedDates).Order().ToArray();
        var identical = OverlapSide.CountIdentical(current, range);
        var layout = new DockPanel { Margin = new(16, 12, 16, 12) };
        var footer = new StackPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        footer.Children.Add(Text($"判断适用于整段 {range.Count:N0} 条记录。返回分析后可修改，确认保存前不会写入档案。", 13, muted: true, top: 8, wrap: true));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0) };
        footer.Children.Add(buttons);
        AddButton("返回分析", -1);
        AddButton("同一次阅读 · 只计一次", 1);
        AddButton("独立阅读 · 都保留", 2);
        var body = new StackPanel();
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(Text("对照日历与书籍", 22, bold: true));
        body.Children.Add(Text($"{dates[0]:yyyy-MM-dd} 至 {dates[^1]:yyyy-MM-dd}  ·  {dates.Length:N0} 天  ·  " +
            (identical == range.Count ? $"全部 {identical:N0} 条的日期、书名、ID 和时长一致" :
            $"有 {range.Count - identical:N0} 条的书名、ID、日期或时长不同"), 14, top: 4, wrap: true));

        var overview = new Expander { Header = "按书对照整段时长", Margin = new(0, 8, 0, 0) };
        overview.Expanded += (_, _) => overview.Content ??= BookTotals(left, right);
        body.Children.Add(overview);
        var toolbar = new WrapPanel { Margin = new(0, 10, 0, 0) };
        body.Children.Add(toolbar);
        var months = dates.GroupBy(d => new DateOnly(d.Year, d.Month, 1)).ToArray();
        var picker = new ComboBox { ItemsSource = months.Select(m => $"{m.Key:yyyy 年 M 月}   ·   {m.Count()} 天").ToArray(),
            MinWidth = 170, Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(picker, "含疑似记录的月份");
        var previous = new Button { Content = "上一天" };
        var next = new Button { Content = "下一天" };
        previous.ToolTip = "上一个有疑似记录的日期";
        next.ToolTip = "下一个有疑似记录的日期";
        foreach (var control in new Control[] { picker, previous, next })
        {
            control.Margin = new(0, 0, 7, 0);
            toolbar.Children.Add(control);
        }
        body.Children.Add(Text("绿色为疑似重复，灰色为其他阅读，＋ 表示当天两者都有。点击日期查看明细。", 13, muted: true, top: 7, wrap: true));
        var calendars = Pair(body);
        var caption = Text("", 16, bold: true, top: 10, wrap: true);
        body.Children.Add(caption);
        var details = Pair(body);
        var selected = dates[^1];
        previous.Click += (_, _) => Move(-1);
        next.Click += (_, _) => Move(1);
        bool syncing = false;
        picker.SelectionChanged += (_, _) =>
        {
            if (!syncing && picker.SelectedIndex >= 0) SelectDay(months[picker.SelectedIndex].First());
        };
        SelectDay(selected);
        Content = new Border { Background = Soft, Child = layout };

        void AddButton(string label, int answer)
        {
            var button = ActionButton(label, () =>
            {
                Content = original;
                scroll.ScrollToVerticalOffset(offset);
                if (answer > 0) choice.SelectedIndex = answer;
            }, selected: choice.SelectedIndex == answer);
            button.Margin = new(6, 0, 0, 0);
            buttons.Children.Add(button);
        }

        void Move(int step)
        {
            int index = Array.BinarySearch(dates, selected);
            int target = index >= 0 ? index + step : ~index + (step < 0 ? -1 : 0);
            if (target >= 0 && target < dates.Length) SelectDay(dates[target]);
        }

        void SelectDay(DateOnly day)
        {
            selected = day;
            syncing = true;
            picker.SelectedIndex = Array.FindIndex(months, m => m.Key.Year == day.Year && m.Key.Month == day.Month);
            syncing = false;
            previous.IsEnabled = day > dates[0];
            next.IsEnabled = day < dates[^1];
            calendars.Children.Clear();
            details.Children.Clear();
            DrawSide(left, "A", calendars, details, day, SelectDay);
            DrawSide(right, "B", calendars, details, day, SelectDay);
            var a = left.Days.GetValueOrDefault(day) ?? [];
            var b = right.Days.GetValueOrDefault(day) ?? [];
            var match = a.Where(p => p.Matched).SequenceEqual(b.Where(p => p.Matched));
            var note = !match ? "疑似部分的书籍或时长有差异" :
                !a.Any(p => p.Matched) ? "当天不在疑似范围内" :
                !a.SequenceEqual(b) ? "疑似部分分书汇总相同，其他阅读有差异" : "两边的分书汇总相同";
            caption.Text = $"{day:yyyy 年 M 月 d 日}   ·   {note}";
        }
    }

    private static StackPanel BookTotals(OverlapSide left, OverlapSide right)
    {
        static Dictionary<(string Id, string Title), long> Totals(OverlapSide side) =>
            side.Days.Values.SelectMany(parts => parts).Where(p => p.Matched)
                .GroupBy(p => (p.Id, p.Title)).ToDictionary(g => g.Key, g => g.Sum(p => p.Seconds));

        var a = Totals(left);
        var b = Totals(right);
        var table = new StackPanel();
        var panel = Card(table, 5);
        panel.Children.Add(Text("仅统计这段疑似记录。书名或 ID 不同会分行显示。", 13, muted: true, wrap: true));
        var heads = Pair(panel);
        heads.Children.Add(Text($"A    {left.Name}", 14, bold: true, wrap: true));
        heads.Children.Add(Text($"B    {right.Name}", 14, bold: true, wrap: true));
        var keys = a.Keys.Union(b.Keys).OrderByDescending(k => Math.Max(a.GetValueOrDefault(k), b.GetValueOrDefault(k))).ToArray();
        var peak = Math.Max(1, Math.Max(a.GetValueOrDefault(keys[0]), b.GetValueOrDefault(keys[0])));
        foreach (var key in keys)
        {
            panel.Children.Add(Text($"{(key.Title.Length == 0 ? "未命名书籍" : key.Title)}    ·    ID  {key.Id}", 14, bold: true, top: 10, wrap: true));
            var pair = Pair(panel);
            AddBar(a, "A");
            AddBar(b, "B");

            void AddBar(Dictionary<(string Id, string Title), long> totals, string label)
            {
                var column = new StackPanel { Margin = new(4, 0, 4, 0) };
                pair.Children.Add(column);
                var found = totals.TryGetValue(key, out var seconds);
                column.Children.Add(Text($"{label}    {(found ? Duration(seconds) : "无记录")}", 13, wrap: true));
                var bar = new Grid { Background = Soft, Height = 5, Margin = new(0, 4, 0, 0) };
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)seconds / peak, GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - (double)seconds / peak, GridUnitType.Star) });
                bar.Children.Add(new Border { Background = Accent });
                column.Children.Add(bar);
            }
        }
        return table;
    }

    private static UniformGrid Pair(Panel parent)
    {
        var pair = new UniformGrid { Columns = 2, Rows = 1, Margin = new(-4, 6, -4, 0) };
        parent.Children.Add(pair);
        return pair;
    }

    private static StackPanel Column(Panel parent)
    {
        var panel = new StackPanel();
        parent.Children.Add(new Border { Background = Brushes.White, BorderBrush = Rule, BorderThickness = new(1),
            CornerRadius = new(10), Padding = new(10), Margin = new(4, 0, 4, 0), Child = panel });
        return panel;
    }

    private static void DrawSide(OverlapSide source, string label, Panel calendars, Panel details, DateOnly day, Action<DateOnly> select)
    {
        var calendar = Column(calendars);
        var title = Text($"{label}    {source.Name}", 15, bold: true);
        title.ToolTip = source.Name;
        calendar.Children.Add(title);
        calendar.Children.Add(Text($"整段疑似  {Duration(source.Seconds)}", 13, muted: true, top: 2, wrap: true));
        var cells = new UniformGrid { Columns = 7, Margin = new(0, 5, 0, 0) };
        calendar.Children.Add(cells);
        foreach (char weekday in "一二三四五六日")
        {
            var header = Text(weekday.ToString(), 12, muted: true);
            header.HorizontalAlignment = HorizontalAlignment.Center;
            header.VerticalAlignment = VerticalAlignment.Center;
            cells.Children.Add(header);
        }
        var first = new DateOnly(day.Year, day.Month, 1);
        for (int i = 0; i < ((int)first.DayOfWeek + 6) % 7; i++) cells.Children.Add(new Border());
        for (int i = 0; i < DateTime.DaysInMonth(day.Year, day.Month); i++)
        {
            var date = first.AddDays(i);
            var parts = source.Days.GetValueOrDefault(date) ?? [];
            var matched = parts.Any(p => p.Matched);
            var mixed = matched && parts.Any(p => !p.Matched);
            var cell = ActionButton(date.Day.ToString() + (mixed ? "+" : ""), () => select(date));
            cell.MinHeight = 26;
            cell.Padding = new(0);
            cell.Margin = new(1);
            cell.FontSize = 13;
            cell.Background = matched ? Mint : parts.Length > 0 ? Other : Brushes.White;
            cell.Foreground = matched ? Accent : Muted;
            cell.FontWeight = matched ? FontWeights.Bold : FontWeights.Normal;
            cell.BorderBrush = date == day ? Ink : Brushes.Transparent;
            cell.BorderThickness = new(2);
            cell.ToolTip = $"{date:yyyy-MM-dd}   疑似 {Duration(parts.Where(p => p.Matched).Sum(p => p.Seconds))}   全天 {Duration(parts.Sum(p => p.Seconds))}";
            AutomationProperties.SetName(cell, $"{label} {cell.ToolTip}");
            cells.Children.Add(cell);
        }

        var panel = Column(details);
        var books = source.Days.GetValueOrDefault(day) ?? [];
        panel.Children.Add(Text($"{label}    全天 {Duration(books.Sum(p => p.Seconds))}", 14, bold: true, wrap: true));
        if (books.Length == 0) panel.Children.Add(Text("当天无记录", 13, muted: true, top: 6));
        foreach (var group in books.GroupBy(p => p.Matched))
        {
            var heading = Text($"{(group.Key ? "疑似重复" : "其他阅读")}    {Duration(group.Sum(p => p.Seconds))}", 13, bold: true, wrap: true);
            heading.Foreground = group.Key ? Accent : Muted;
            panel.Children.Add(new Border { Background = group.Key ? Mint : Other, CornerRadius = new(5),
                Margin = new(0, 6, 0, 0), Padding = new(7, 4, 7, 4), Child = heading });
            foreach (var book in group)
            {
                panel.Children.Add(Text(book.Title.Length == 0 ? "未命名书籍" : book.Title, 15, bold: true, top: 7, wrap: true));
                panel.Children.Add(Text($"{Duration(book.Seconds)}  ·  {book.Count:N0} 条  ·  ID  {book.Id}", 13, muted: true, top: 2, wrap: true));
            }
        }
    }
}
