using ReadingTimeManager.Core;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ReadingTimeManager;

public partial class ArchiveView : UserControl
{
    private enum Section { Daily, Books, Total }
    private enum TotalRange { Week, Year, All }
    private enum BookRange { All, Recent, Month, Year }
    private enum BookOrder { Duration, Days, Recent, Title }

    internal static readonly Brush Ink = ColorBrush(34, 38, 35);
    internal static readonly Brush Muted = ColorBrush(85, 93, 85);
    internal static readonly Brush Rule = ColorBrush(221, 224, 217);
    internal static readonly Brush Accent = ColorBrush(46, 106, 99);
    internal static readonly Brush Soft = ColorBrush(245, 245, 241);
    private readonly HistorySession session;
    private ArchiveData saved;
    private DateOnly today, month, selectedDay, week, bookMonth, bookDay;
    private DateOnly? monthDetailMonth;
    private int year;
    private Section section;
    private TotalRange totalRange;
    private BookRange bookRange;
    private BookOrder bookOrder;
    private bool fiveMinutes, recentWeeks;
    private string search = "";
    private Book? selectedBook;

    internal ArchiveView(ArchiveEntry entry, ArchiveData data, DateOnly current)
    {
        saved = data;
        session = new(data.History);
        Entry = entry;
        InitializeComponent();
        today = current;
        selectedDay = data.History.LastReadingAtOrBefore(today) ?? data.History.LastRecordedDay ?? today;
        month = ReadingHistory.MonthStart(selectedDay);
        week = ReadingHistory.Monday(today);
        year = today.Year;
        UpdateEntry(entry);
        SourceInfo.Text = data.History.RowCount == 0 ? "已读取 · 没有阅读记录" :
            $"{data.History.RowCount:N0} 条记录 · {data.History.FirstRecordedDay:yyyy-MM-dd} 至 {data.History.LastRecordedDay:yyyy-MM-dd}";
        if (data.History.LastRecordedDay > today)
            SetNotice("档案含未来日期：保留在月历和单书详情，不计入截至今天的累计或书籍列表。");
        RefreshEditControls();
        Render();
    }

    internal event Action<ArchiveView>? EditChanged;
    internal event Action<ArchiveView>? SaveRequested;
    internal event Action<ArchiveView>? ExportRequested;
    internal event Action<ArchiveView>? ReloadRequested;
    internal ArchiveEntry Entry { get; private set; }
    internal bool IsDirty => !ReferenceEquals(saved.History, session.History);
    internal ArchiveData WorkingData => saved with { History = session.History };
    internal ArchiveData SavedData => saved;

    internal void AcceptSave(ArchiveEntry entry, ArchiveData data)
    {
        saved = data with { History = session.History };
        UpdateEntry(entry);
        RefreshEditControls();
        EditChanged?.Invoke(this);
    }

    internal void UpdateEntry(ArchiveEntry entry)
    {
        Entry = entry;
        SourceName.Text = entry.Name;
        SourceName.ToolTip = entry.Name;
    }

    internal void SetReloadAvailable(bool available) =>
        ReloadButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;

    private void SaveHistory(object sender, RoutedEventArgs args) => SaveRequested?.Invoke(this);
    private void ExportHistory(object sender, RoutedEventArgs args) => ExportRequested?.Invoke(this);
    private void ReloadHistory(object sender, RoutedEventArgs args) => ReloadRequested?.Invoke(this);

    private void SetNotice(string message)
    {
        NoticeText.Text = message;
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NavigateDaily(object sender, RoutedEventArgs args) => Navigate(Section.Daily);
    private void NavigateBooks(object sender, RoutedEventArgs args) => Navigate(Section.Books);
    private void NavigateTotal(object sender, RoutedEventArgs args) => Navigate(Section.Total);

    private void Navigate(Section destination)
    {
        section = destination;
        selectedBook = null;
        monthDetailMonth = null;
        recentWeeks = false;
        EndMergeSelection();
        Render();
    }

    private void Render(bool resetScroll = true)
    {
        if (resetScroll) PageScroll.ScrollToTop();
        Page.Children.Clear();
        MarkSelected(DailyNav, section == Section.Daily);
        MarkSelected(BooksNav, section == Section.Books);
        MarkSelected(TotalNav, section == Section.Total);
        var history = session.History;
        if (monthDetailMonth is { } detailMonth)
        {
            RenderMonthDetail(history, detailMonth);
            return;
        }
        switch (section)
        {
            case Section.Daily: RenderDaily(history); break;
            case Section.Books: RenderBooks(history); break;
            case Section.Total: RenderTotal(history); break;
        }
    }

    internal static string Duration(long seconds) => seconds switch
    {
        >= 3600 => $"{seconds / 3600}小时{seconds % 3600 / 60}分{(seconds % 60 == 0 ? "" : $"{seconds % 60}秒")}",
        >= 60 => $"{seconds / 60}分{(seconds % 60 == 0 ? "" : $"{seconds % 60}秒")}",
        _ => $"{seconds}秒"
    };

    private static string MonthLabel(DateOnly date) => $"{date.Year} 年 {date.Month} 月";

    private void PageTitle(string title, string subtitle)
    {
        Page.Children.Add(Text(title, 30, bold: true, wrap: true));
        var description = Text(subtitle, 13, muted: true, top: 5, wrap: true);
        description.Margin = new(0, 5, 0, 18);
        Page.Children.Add(description);
    }

    internal static Brush ColorBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    internal static TextBlock Text(string text, double size = 14, bool bold = false, bool muted = false, double top = 0, bool wrap = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = muted ? Muted : Ink, Margin = new(0, top, 0, 0), TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    internal static StackPanel Card(Panel parent, double spacing = 0)
    {
        var panel = new StackPanel();
        parent.Children.Add(new Border { Background = Brushes.White, BorderBrush = Rule, BorderThickness = new(1),
            Padding = new(17), CornerRadius = new(11), Margin = new(0, spacing, 0, 0), Child = panel });
        return panel;
    }

    internal static Button ActionButton(string caption, Action action, bool enabled = true, bool selected = false)
    {
        var button = new Button { Content = caption, IsEnabled = enabled };
        button.Click += (_, _) => action();
        MarkSelected(button, selected);
        return button;
    }

    internal static void MarkSelected(Button button, bool selected)
    {
        button.Background = selected ? Ink : Brushes.White;
        button.BorderBrush = selected ? Ink : Rule;
        button.Foreground = selected ? Brushes.White : Ink;
        AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
    }

    internal static void Metrics(Panel parent, params (string Label, string Value)[] values)
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = values.Length };
        for (int index = 0; index < values.Length; index++)
        {
            var (label, value) = values[index];
            var stack = new StackPanel();
            stack.Children.Add(Text(label, 12, muted: true, wrap: true));
            stack.Children.Add(Text(value, 20, bold: true, top: 5, wrap: true));
            grid.Children.Add(new Border { Background = Soft, CornerRadius = new(7), Padding = new(11, 9, 11, 10),
                Margin = new(0, 0, index == values.Length - 1 ? 0 : 8, 0), Child = stack });
        }
        parent.Children.Add(grid);
    }

    internal static void Spacing(Panel parent, double height = 13) => parent.Children.Add(new Border { Height = height });
}
