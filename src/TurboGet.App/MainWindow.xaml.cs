using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<DownloadRow> _rows = new();
    private readonly ICollectionView _view;
    private readonly DispatcherTimer _uiTimer;
    private string _navFilter = "all";
    private string _search = "";

    private DownloadManager Manager => App.Current.Manager;
    private AppSettings Settings => App.Current.Settings;

    public MainWindow()
    {
        InitializeComponent();

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        DownloadList.ItemsSource = _view;

        foreach (var item in Manager.Snapshot().OrderByDescending(i => i.CreatedAt))
            _rows.Add(new DownloadRow(item));

        Manager.ItemAdded += item => Dispatcher.BeginInvoke(() =>
        {
            if (_rows.All(r => r.Item.Id != item.Id))
                _rows.Insert(0, new DownloadRow(item));
            UpdateCountsAndStatus();
        });
        Manager.ItemRemoved += item => Dispatcher.BeginInvoke(() =>
        {
            var row = _rows.FirstOrDefault(r => r.Item.Id == item.Id);
            if (row != null) _rows.Remove(row);
            UpdateCountsAndStatus();
        });
        Manager.ItemCompleted += _ => Dispatcher.BeginInvoke(UpdateCountsAndStatus);
        Manager.ItemFailed += _ => Dispatcher.BeginInvoke(UpdateCountsAndStatus);

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _uiTimer.Tick += (_, _) => UpdateCountsAndStatus();
        _uiTimer.Start();

        PreviewKeyDown += Window_PreviewKeyDown;
        Drop += Window_Drop;
        DragOver += Window_DragOver;
        Closing += Window_Closing;

        UpdateCountsAndStatus();
    }

    private bool FilterRow(object obj)
    {
        if (obj is not DownloadRow row) return false;
        var item = row.Item;

        var catMatch = _navFilter switch
        {
            "all" => true,
            "active" => item.Status != DownloadStatus.Completed,
            "done" => item.Status == DownloadStatus.Completed,
            _ => Enum.TryParse<FileCategory>(_navFilter, out var c) && item.Category == c
        };
        if (!catMatch) return false;

        if (!string.IsNullOrWhiteSpace(_search))
        {
            var q = _search.Trim();
            if (!item.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Url.Contains(q, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private int _filterSignature;

    /// <summary>Hash of every value <see cref="FilterRow"/> depends on.</summary>
    private static int FilterSignature(List<DownloadItem> items)
    {
        var h = new HashCode();
        h.Add(items.Count);
        foreach (var i in items)
        {
            h.Add(i.Id);
            h.Add(i.Status == DownloadStatus.Completed);
            h.Add(i.Category);
            h.Add(i.FileName);
        }
        return h.ToHashCode();
    }

    private void UpdateCountsAndStatus()
    {
        var all = _rows.Select(r => r.Item).ToList();
        CountAll.Text = all.Count.ToString();
        CountVideo.Text = all.Count(i => i.Category == FileCategory.Video).ToString();
        CountAudio.Text = all.Count(i => i.Category == FileCategory.Audio).ToString();
        CountDocuments.Text = all.Count(i => i.Category == FileCategory.Documents).ToString();
        CountPrograms.Text = all.Count(i => i.Category == FileCategory.Programs).ToString();
        CountArchives.Text = all.Count(i => i.Category == FileCategory.Archives).ToString();
        CountImages.Text = all.Count(i => i.Category == FileCategory.Images).ToString();
        CountOther.Text = all.Count(i => i.Category == FileCategory.Other).ToString();
        CountActive.Text = all.Count(i => i.Status != DownloadStatus.Completed).ToString();
        CountDone.Text = all.Count(i => i.Status == DownloadStatus.Completed).ToString();

        // Refresh() rebuilds every row container; doing it on each 500 ms tick swallowed clicks on row buttons
        // (mouse-down and mouse-up landing on different containers). Only refresh when something the filter
        // reads has actually changed.
        var signature = FilterSignature(all);
        if (signature != _filterSignature)
        {
            _filterSignature = signature;
            _view.Refresh();
        }
        EmptyState.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;

        var active = all.Count(i => i.IsActive);
        ActiveText.Text = active > 0 ? $"نشط: {active}" : "لا توجد تحميلات نشطة";
        TotalSpeedText.Text = FileUtil.FormatSize((long)Manager.TotalSpeed) + "/ث";

        SpeedLimitText.Text = Settings.SpeedLimitKBps > 0
            ? $"حد السرعة: {Settings.SpeedLimitKBps} KB/ث"
            : "حد السرعة: غير محدود";

        if (Settings.ScheduleEnabled)
        {
            var open = Manager.InScheduleWindow(DateTime.Now);
            ScheduleText.Text = open
                ? $"الجدولة مفعلة ({Settings.ScheduleStart}–{Settings.ScheduleEnd} • مفتوح الآن)"
                : $"الجدولة مفعلة ({Settings.ScheduleStart}–{Settings.ScheduleEnd} • بالانتظار)";
        }
        else ScheduleText.Text = "";

        BridgeDot.Fill = (Brush)FindResource(App.Current.BridgeRunning ? "SuccessBrush" : "DangerBrush");
        BridgeText.Text = App.Current.BridgeRunning
            ? $"متصل بالمتصفح (منفذ {Settings.ServerPort})"
            : "تعذر تشغيل خادم المتصفح";
    }

    // ------------------------------------------------------------------ navigation & search

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && _view != null)
        {
            _navFilter = tag;
            _view.Refresh();
            UpdateCountsAndStatus();
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text;
        SearchHint.Visibility = string.IsNullOrEmpty(_search) ? Visibility.Visible : Visibility.Collapsed;
        _view?.Refresh();
        UpdateCountsAndStatus();
    }

    // ------------------------------------------------------------------ dialogs & actions

    public void ShowAddDialog(AddRequest? preset = null)
    {
        var dlg = new AddDownloadDialog(preset) { Owner = this };
        dlg.ShowDialog();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        string? clip = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var t = Clipboard.GetText().Trim();
                if (Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https"))
                    clip = t;
            }
        }
        catch { }
        ShowAddDialog(clip != null ? new AddRequest(clip) : null);
    }

    private List<DownloadItem> SelectedItems()
        => DownloadList.SelectedItems.OfType<DownloadRow>().Select(r => r.Item).ToList();

    private void ResumeSel_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedItems();
        if (sel.Count == 0) Manager.StartAll();
        else foreach (var i in sel) Manager.Start(i);
    }

    private void PauseSel_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedItems();
        if (sel.Count == 0) Manager.PauseAll();
        else foreach (var i in sel) Manager.Pause(i);
    }

    private async void DeleteSel_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedItems();
        foreach (var i in sel) await Manager.RemoveAsync(i, false);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog { Owner = this };
        if (dlg.ShowDialog() == true)
            UpdateCountsAndStatus();
    }

    private void BrowserCard_Click(object sender, MouseButtonEventArgs e)
    {
        var dlg = new BrowserGuideDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void SpeedLimit_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SpeedLimitButton };
        int[] presets = { 0, 256, 512, 1024, 2048, 5120, 10240 };
        foreach (var kb in presets)
        {
            var header = kb == 0 ? "غير محدود" : kb >= 1024 ? $"{kb / 1024} MB/ث" : $"{kb} KB/ث";
            var mi = new MenuItem { Header = header };
            var val = kb;
            mi.Click += (_, _) =>
            {
                Settings.SpeedLimitKBps = val;
                try { Settings.Save(); } catch { /* applied for this session; saved again on exit */ }
                Manager.ApplySettings();
                UpdateCountsAndStatus();
            };
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ row buttons & context menu

    private static DownloadItem? ItemFromSender(object sender)
        => (sender as FrameworkElement)?.DataContext is DownloadRow r ? r.Item : null;

    private void RowPause_Click(object sender, RoutedEventArgs e)
    {
        if (ItemFromSender(sender) is { } item) Manager.Pause(item);
    }

    private void RowResume_Click(object sender, RoutedEventArgs e)
    {
        if (ItemFromSender(sender) is { } item) Manager.Start(item);
    }

    private void RowOpen_Click(object sender, RoutedEventArgs e)
    {
        if (ItemFromSender(sender) is { } item) OpenFile(item);
    }

    private void RowFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ItemFromSender(sender) is { } item) ShowInFolder(item);
    }

    private async void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ItemFromSender(sender) is { } item) await Manager.RemoveAsync(item, false);
    }

    private void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DownloadList.SelectedItem is not DownloadRow row) return;
        if (row.Item.IsCompleted) OpenFile(row.Item);
        else App.Current.ShowProgress(row.Item, force: true);
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) DeleteSel_Click(sender, e);
        else if (e.Key == Key.Enter && DownloadList.SelectedItem is DownloadRow r && r.Item.IsCompleted)
            OpenFile(r.Item);
    }

    private void Ctx_Open(object sender, RoutedEventArgs e)
    {
        if (DownloadList.SelectedItem is DownloadRow r) OpenFile(r.Item);
    }

    private void Ctx_Folder(object sender, RoutedEventArgs e)
    {
        if (DownloadList.SelectedItem is DownloadRow r) ShowInFolder(r.Item);
    }

    private void Ctx_Progress(object sender, RoutedEventArgs e)
    {
        if (DownloadList.SelectedItem is DownloadRow r) App.Current.ShowProgress(r.Item, force: true);
    }

    private void Ctx_CopyUrl(object sender, RoutedEventArgs e)
    {
        if (DownloadList.SelectedItem is DownloadRow r)
        {
            try { Clipboard.SetText(r.Item.Url); } catch { }
        }
    }

    private async void Ctx_Redownload(object sender, RoutedEventArgs e)
    {
        if (DownloadList.SelectedItem is not DownloadRow r) return;
        var old = r.Item;
        // AddAsync re-appends " (720p)" etc. for yt-dlp items, so drop the old suffix to avoid "x (720p) (720p).mp4".
        var name = old.FileName;
        if (old.Quality is { } q && q != "best" && q != "audio")
            name = name.Replace($" ({q})", "");
        await Manager.RemoveAsync(old, true);
        await Manager.AddAsync(new AddRequest(old.Url, old.Referer, old.UserAgent, old.Cookies, name, old.SaveDir,
            old.Connections, true, Quality: old.Quality));
    }

    private async void Ctx_DeleteFile(object sender, RoutedEventArgs e)
    {
        var sel = SelectedItems();
        if (sel.Count == 0) return;
        if (MessageBox.Show(this, "هل تريد حذف الملفات المحددة نهائياً من القرص؟", "تأكيد الحذف",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        foreach (var i in sel) await Manager.RemoveAsync(i, true);
    }

    internal static void OpenFile(DownloadItem item)
    {
        if (!File.Exists(item.FullPath)) return;
        try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); } catch { }
    }

    internal static void ShowInFolder(DownloadItem item)
    {
        try
        {
            if (File.Exists(item.FullPath))
                Process.Start("explorer.exe", $"/select,\"{item.FullPath}\"");
            else if (Directory.Exists(item.SaveDir))
                Process.Start("explorer.exe", $"\"{item.SaveDir}\"");
        }
        catch { }
    }

    // ------------------------------------------------------------------ shortcuts, drag/drop, close

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            Add_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V && Keyboard.FocusedElement is not TextBox)
        {
            Add_Click(sender, e);
            e.Handled = true;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent(DataFormats.UnicodeText)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        var text = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) as string;
        if (string.IsNullOrWhiteSpace(text)) return;
        var first = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (first != null && Uri.TryCreate(first, UriKind.Absolute, out _))
            ShowAddDialog(new AddRequest(first));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!App.Current.IsExiting && Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
        }
        else
        {
            App.Current.ExitApp();
        }
    }
}
