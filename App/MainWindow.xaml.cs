using Microsoft.Win32;
using ReadingTimeManager.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static ReadingTimeManager.ArchiveView;

namespace ReadingTimeManager;

public partial class MainWindow : Window
{
    internal enum DirtyChoice { Save, Discard, Cancel }
    private sealed record Tab(ArchiveView View, Border Header, Button Select, TextBlock Title, Button Close);
    private readonly List<Tab> tabs = [];
    private readonly Dictionary<Guid, string> importedPaths = new();
    private readonly ArchiveLibrary library;
    private readonly Func<DateOnly> clock;
    private ArchiveCatalog catalog = new([], []);
    private bool busy, exitApproved;
    private string? exportFolder;

    public MainWindow() : this(() => DateOnly.FromDateTime(DateTime.Today), new(PortableDataPath())) { }

    internal MainWindow(Func<DateOnly> clock, ArchiveLibrary library)
    {
        this.library = library;
        this.clock = clock;
        InitializeComponent();
        Activate(null);
        RefreshLibrary();
        UpdateArchiveActions();
    }

    internal static string PortableDataPath()
    {
        var process = Environment.ProcessPath;
        var directory = process is not null &&
            Path.GetFileNameWithoutExtension(process).Equals("ReadingTimeManager", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(process)! : AppContext.BaseDirectory;
        return Path.Combine(directory, "data");
    }

    internal FrameworkElement TestSurface => Shell;
    internal ArchiveView? ActiveView { get; private set; }
    internal int OpenTabCount => tabs.Count;

    private sealed record HomeRow(ArchiveEntry Entry)
    {
        public string Name => Entry.Name;
        public string Duration => ArchiveView.Duration(Entry.Seconds);
        public int BookCount => Entry.BookCount;
        public string Created => Entry.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string LastOpened => Entry.LastOpened.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Kind => Entry.IsMerged ? "合并" : Entry.Sources.Length > 0 ? "编辑" : "导入";
    }

    private void RefreshLibrary()
    {
        try
        {
            var previous = (Archives.SelectedItem as HomeRow)?.Entry.Id;
            catalog = library.List();
            var rows = catalog.Entries.Select(entry => new HomeRow(entry)).ToArray();
            Archives.ItemsSource = rows;
            Archives.SelectedItem = rows.FirstOrDefault(row => row.Entry.Id == previous);
            EmptyLibrary.Visibility = rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            MergeButton.IsEnabled = rows.Length >= 2;
            if (catalog.Warnings.Count > 0)
                SetNotice($"有 {catalog.Warnings.Count} 份档案无法读取。{catalog.Warnings[0]}");
        }
        catch (Exception error) when (IsFileError(error)) { SetNotice($"无法读取本地档案库。{error.Message}"); }
    }

    private void ArchiveSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateArchiveActions();

    private void UpdateArchiveActions()
    {
        OpenArchiveButton.IsEnabled = RenameButton.IsEnabled = ExportArchiveButton.IsEnabled = DeleteButton.IsEnabled =
            Archives.SelectedItem is HomeRow;
    }

    private async void PickFile(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Title = "导入 Kindle 阅读记录", Filter = "TSV 阅读记录 (*.tsv)|*.tsv", Multiselect = false };
        if (picker.ShowDialog(this) == true) await OpenAsync(picker.FileName);
    }

    internal Task OpenAsync(string path) => RunAsync("导入失败", async () =>
    {
        path = Path.GetFullPath(path);
        var result = await Task.Run(() => library.Import(path));
        importedPaths[result.Entry.Id] = path;
        await OpenArchiveCoreAsync(result.Entry);
        if (result.AlreadyExists)
            SetNotice($"已有内容完全相同的档案「{result.Entry.Name}」。已打开现有档案。" + NoticeText.Text);
    });

    private async void OpenSelected(object sender, RoutedEventArgs args)
    {
        if (Archives.SelectedItem is HomeRow row) await OpenArchiveAsync(row.Entry);
    }

    private void OpenDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Archives, source) is DataGridRow)
            OpenSelected(sender, args);
    }

    internal Task OpenArchiveAsync(ArchiveEntry entry) => RunAsync("无法打开档案", () => OpenArchiveCoreAsync(entry));

    private async Task OpenArchiveCoreAsync(ArchiveEntry entry)
    {
        var tab = tabs.Find(item => item.View.Entry.Id == entry.Id);
        var data = tab is null ? await Task.Run(() => library.Read(entry.Id)) : null;
        string? issue = null;
        try { entry = await Task.Run(() => library.Touch(entry.Id)); }
        catch (Exception error) when (IsFileError(error)) { issue = $"无法保存最近打开时间。{error.Message}"; }
        if (tab is null)
        {
            var view = new ArchiveView(entry, data!, clock());
            var title = Text("", 13);
            var select = ActionButton("", async () => await OpenArchiveAsync(view.Entry));
            select.Content = title;
            select.Padding = new(10, 4, 8, 4);
            select.BorderThickness = new(0);
            var close = ActionButton("×", async () => await CloseArchiveAsync(view, AskDirty));
            close.Padding = new(7, 4, 7, 4);
            close.BorderThickness = new(0);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { select, close } };
            var header = new Border { Child = buttons, CornerRadius = new(7), BorderThickness = new(1), Margin = new(0, 0, 5, 0) };
            tab = new(view, header, select, title, close);
            var openTab = tab;
            view.EditChanged += _ => UpdateTab(openTab);
            view.SaveRequested += SaveView;
            view.ExportRequested += ExportView;
            view.ReloadRequested += ReloadSource;
            tabs.Add(tab);
            Workspace.Children.Add(view);
            Tabs.Children.Add(header);
        }
        else tab.View.UpdateEntry(entry);

        Activate(tab.View);
        tab.View.SetReloadAvailable(importedPaths.ContainsKey(entry.Id));
        tab.Header.BringIntoView();
        RefreshLibrary();
        if (issue is not null) SetNotice(issue);
    }

    internal void SelectHome()
    {
        Activate(null);
        SetNotice("");
        RefreshLibrary();
    }

    private void GoHome(object sender, RoutedEventArgs args) => SelectHome();

    private async void ReloadSource(ArchiveView view)
    {
        if (importedPaths.TryGetValue(view.Entry.Id, out var path)) await OpenAsync(path);
    }

    private void OnShortcut(object sender, KeyEventArgs args)
    {
        if (busy || args.Key != Key.O || Keyboard.Modifiers != ModifierKeys.Control) return;
        args.Handled = true;
        PickFile(sender, args);
    }

    private void Activate(ArchiveView? view)
    {
        ActiveView = view;
        Home.Visibility = view is null ? Visibility.Visible : Visibility.Collapsed;
        MarkSelected(HomeButton, view is null);
        foreach (var tab in tabs)
        {
            tab.View.Visibility = ReferenceEquals(tab.View, view) ? Visibility.Visible : Visibility.Collapsed;
            UpdateTab(tab);
        }
    }

    private void UpdateTab(Tab tab)
    {
        var selected = ReferenceEquals(tab.View, ActiveView);
        var name = tab.View.Entry.Name;
        tab.Header.Background = selected ? Accent : Brushes.White;
        tab.Header.BorderBrush = selected ? Accent : Rule;
        tab.Select.Background = tab.Close.Background = tab.Header.Background;
        tab.Title.Foreground = tab.Close.Foreground = selected ? Brushes.White : Ink;
        tab.Title.Text = tab.View.IsDirty ? name + "  •" : name;
        tab.Title.MaxWidth = 190;
        tab.Select.ToolTip = tab.Title.Text;
        tab.Close.ToolTip = $"关闭「{name}」";
        AutomationProperties.SetName(tab.Select, tab.Title.Text);
        AutomationProperties.SetItemStatus(tab.Select, selected ? "已选中" : "");
        AutomationProperties.SetName(tab.Close, (string)tab.Close.ToolTip);
    }

    private async void RenameSelected(object sender, RoutedEventArgs args)
    {
        if (Archives.SelectedItem is not HomeRow row) return;
        var dialog = CreateDialog("重命名档案", 460);
        var panel = new StackPanel { Margin = new(20) };
        dialog.Content = panel;
        panel.Children.Add(Text("档案名称", 14, bold: true));
        var input = new TextBox { Text = row.Name, MaxLength = 120, MinHeight = 33, Margin = new(0, 8, 0, 14) };
        AutomationProperties.SetName(input, "档案名称");
        panel.Children.Add(input);
        var buttons = DialogActions(panel);
        var confirm = ActionButton("保存", () => dialog.DialogResult = true, enabled: row.Name.Length > 0, selected: true);
        confirm.IsDefault = true;
        input.TextChanged += (_, _) => confirm.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        buttons.Children.Add(confirm);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (dialog.ShowDialog() != true) return;
        await RenameArchiveAsync(row.Entry.Id, input.Text);
    }

    internal Task RenameArchiveAsync(Guid id, string name) =>
        RunAsync("重命名失败", async () =>
        {
            var entry = await Task.Run(() => library.Rename(id, name));
            var tab = tabs.Find(item => item.View.Entry.Id == entry.Id);
            if (tab is not null)
            {
                tab.View.UpdateEntry(entry);
                UpdateTab(tab);
            }
            RefreshLibrary();
        });

    private async void DeleteSelected(object sender, RoutedEventArgs args)
    {
        if (Archives.SelectedItem is not HomeRow row) return;
        if (MessageBox.Show(this, $"删除本地档案「{row.Name}」？导入时使用的外部原始 TSV 会保留。",
            "删除档案", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var tab = tabs.Find(item => item.View.Entry.Id == row.Entry.Id);
        var decision = tab?.View.IsDirty == true ? AskDirty(tab.View) : DirtyChoice.Discard;
        if (decision == DirtyChoice.Cancel) return;
        await RunAsync("删除档案失败", async () =>
        {
            if (decision == DirtyChoice.Save) await PersistViewAsync(tab!.View);
            await Task.Run(() => library.Delete(row.Entry.Id));
            importedPaths.Remove(row.Entry.Id);
            if (tab is not null) RemoveTab(tab);
            RefreshLibrary();
        });
    }

    private async void SaveView(ArchiveView view)
    {
        await RunAsync("无法保存新档案", async () =>
        {
            var entry = await PersistViewAsync(view);
            var saved = await Task.Run(() => library.Read(entry.Id));
            view.AcceptSave(entry, saved);
            view.SetReloadAvailable(false);
            RefreshLibrary();
            SetNotice($"已另存为「{entry.Name}」。");
        });
    }

    private Task<ArchiveEntry> PersistViewAsync(ArchiveView view)
    {
        var entry = view.Entry;
        var data = view.WorkingData;
        return Task.Run(() => library.Save(data, entry.IsMerged, [entry.Id, .. entry.Sources]));
    }

    internal Task CloseArchiveAsync(ArchiveView view, Func<ArchiveView, DirtyChoice> choose) =>
        RunAsync("无法关闭档案", async () =>
        {
            var decision = view.IsDirty ? choose(view) : DirtyChoice.Discard;
            if (decision == DirtyChoice.Cancel) return;
            if (decision == DirtyChoice.Save) await PersistViewAsync(view);
            RemoveTab(tabs.Single(tab => ReferenceEquals(tab.View, view)));
            RefreshLibrary();
        });

    private void RemoveTab(Tab tab)
    {
        var index = tabs.IndexOf(tab);
        tabs.RemoveAt(index);
        Tabs.Children.Remove(tab.Header);
        Workspace.Children.Remove(tab.View);
        if (ReferenceEquals(ActiveView, tab.View))
            Activate(index == 0 ? null : tabs[index - 1].View);
    }

    internal async Task<bool> ConfirmExitAsync(Func<ArchiveView, DirtyChoice> choose)
    {
        var save = new List<ArchiveView>();
        foreach (var tab in tabs.Where(tab => tab.View.IsDirty))
        {
            var decision = choose(tab.View);
            if (decision == DirtyChoice.Cancel) return false;
            if (decision == DirtyChoice.Save) save.Add(tab.View);
        }
        foreach (var view in save)
        {
            var entry = await PersistViewAsync(view);
            var data = await Task.Run(() => library.Read(entry.Id));
            view.AcceptSave(entry, data);
            view.SetReloadAvailable(false);
        }
        return true;
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (exitApproved || (!busy && tabs.All(tab => !tab.View.IsDirty))) return;
        args.Cancel = true;
        if (!busy) Dispatcher.BeginInvoke(ExitAsync);
    }

    private async void ExitAsync()
    {
        await RunAsync("无法保存修改", async () =>
        {
            exitApproved = await ConfirmExitAsync(AskDirty);
            if (exitApproved) Close();
        });
    }

    private DirtyChoice AskDirty(ArchiveView view)
    {
        var result = DirtyChoice.Cancel;
        var dialog = CreateDialog("保存档案修改", 540);
        var panel = new StackPanel { Margin = new(20) };
        dialog.Content = panel;
        panel.Children.Add(Text($"「{view.Entry.Name}」有未保存的修改。", 16, bold: true, wrap: true));
        panel.Children.Add(Text("可将当前工作数据保存到一份新的本地档案。", 13, muted: true, top: 8, wrap: true));
        var buttons = DialogActions(panel);
        buttons.Children.Add(ActionButton("保存为新档案", () => Choose(DirtyChoice.Save), selected: true));
        buttons.Children.Add(ActionButton("放弃修改", () => Choose(DirtyChoice.Discard)));
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        dialog.ShowDialog();
        return result;

        void Choose(DirtyChoice choice) { result = choice; dialog.DialogResult = true; }
    }

    private async void ExportSelected(object sender, RoutedEventArgs args)
    {
        if (Archives.SelectedItem is HomeRow row) await ExportAsync(() => library.Read(row.Entry.Id));
    }

    private async void ExportView(ArchiveView view)
    {
        var data = view.WorkingData;
        await ExportAsync(() => data);
    }

    private async Task ExportAsync(Func<ArchiveData> read)
    {
        var picker = new SaveFileDialog { Title = "导出 Kindle 阅读记录", FileName = "reading-time.tsv", DefaultExt = ".tsv",
            Filter = "TSV 阅读记录 (*.tsv)|*.tsv", AddExtension = true, OverwritePrompt = false,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (picker.ShowDialog(this) != true) return;
        var destination = picker.FileName;
        await RunAsync("导出失败", async () =>
        {
            var result = await Task.Run(() => library.Export(read(), destination));
            SetNotice($"已导出完整 TSV · {picker.FileName}" +
                (result.ReceiptError is null ? "" : $"。无法保存本次导出的来源指纹。{result.ReceiptError}"));
            exportFolder = Path.GetDirectoryName(picker.FileName);
            OpenExportFolderButton.Visibility = Visibility.Visible;
        });
    }

    private void OpenExportFolder(object sender, RoutedEventArgs args)
    {
        if (exportFolder is null) return;
        try { Process.Start(new ProcessStartInfo(exportFolder) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            SetNotice($"{NoticeText.Text}。无法打开导出文件夹。");
        }
    }

    private void OnDragOver(object sender, DragEventArgs args)
    {
        args.Effects = !busy && DropPath(args) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!busy && DropPath(args) is { } path) await OpenAsync(path);
    }

    private static string? DropPath(DragEventArgs args) => args.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        Path.GetExtension(files[0]).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    private async Task RunAsync(string failure, Func<Task> operation)
    {
        if (busy) return;
        busy = true;
        Shell.IsEnabled = false;
        SetNotice("");
        try { await operation(); }
        catch (Exception error) when (IsFileError(error))
        {
            var message = error is FileNotFoundException or DirectoryNotFoundException ? $"找不到文件或目录。{error.Message}" : error.Message;
            SetNotice($"{failure}。{message}");
        }
        finally { Shell.IsEnabled = true; busy = false; }
    }

    private void SetNotice(string message)
    {
        exportFolder = null;
        OpenExportFolderButton.Visibility = Visibility.Collapsed;
        NoticeText.Text = message;
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or HistoryFormatException
        or HistoryEditException or ArgumentException or NotSupportedException or JsonException;

    internal static StackPanel DialogActions(Panel panel)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
        panel.Children.Add(buttons);
        return buttons;
    }

    private Window CreateDialog(string title, double width) => new()
    {
        Owner = this, Title = title, Icon = Icon, Width = width, SizeToContent = SizeToContent.Height,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        ResizeMode = ResizeMode.NoResize, Background = Soft, Foreground = Ink, FontFamily = FontFamily, FontSize = FontSize,
        Resources = { [typeof(Button)] = FindResource(typeof(Button)) }
    };
}
