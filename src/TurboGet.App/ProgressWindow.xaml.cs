using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.App;

/// <summary>Live view of one download: status, speed, per-download limit, completion actions and connections.</summary>
public partial class ProgressWindow : Window
{
    public DownloadItem Item { get; }

    private readonly DispatcherTimer _timer;
    private readonly ObservableCollection<ConnectionRow> _connections = new();
    private readonly bool _ready;
    private DownloadStatus _lastStatus;

    private DownloadManager Manager => App.Current.Manager;

    public ProgressWindow(DownloadItem item)
    {
        InitializeComponent();
        Item = item;
        _lastStatus = item.Status;
        ConnList.ItemsSource = _connections;
        UrlText.Text = item.Url;

        LimitCheck.IsChecked = item.SpeedLimitKBps > 0;
        if (item.SpeedLimitKBps > 0) LimitBox.Text = item.SpeedLimitKBps.ToString();
        OpenFileCheck.IsChecked = item.OpenFileWhenDone;
        OpenFolderCheck.IsChecked = item.OpenFolderWhenDone;
        _ready = true;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    // ---------------------------------------------------------------- refresh

    private void Refresh()
    {
        var item = Item;
        var status = item.Status;
        var pct = item.Progress;

        Title = status == DownloadStatus.Completed ? "اكتمل • " + item.FileName
              : pct >= 0 ? $"{pct:0}% {item.FileName}" : item.FileName;

        StatusValue.Text = StatusText(item);
        StatusValue.Foreground = (Brush)FindResource(status == DownloadStatus.Failed ? "DangerBrush" : "TextBrush");
        StatusValue.ToolTip = status == DownloadStatus.Failed ? item.Error : null;

        SizeValue.Text = item.TotalBytes > 0 ? FileUtil.FormatSize(item.TotalBytes)
                       : item.Kind == DownloadKind.Hls && item.HlsTotal > 0 ? $"{item.HlsTotal} مقطع"
                       : "غير معروف";
        DoneValue.Text = item.Kind == DownloadKind.Hls
            ? $"{item.HlsDone} / {item.HlsTotal} مقطع" + (pct >= 0 ? $"  ({pct:0.0}%)" : "")
            : FileUtil.FormatSize(status == DownloadStatus.Completed && item.TotalBytes > 0 ? item.TotalBytes : item.DownloadedBytes)
              + (pct >= 0 ? $"  ({pct:0.00}%)" : "");
        SpeedValue.Text = status == DownloadStatus.Downloading && item.Speed > 1 ? FileUtil.FormatSize((long)item.Speed) + "/ث" : "—";
        EtaValue.Text = FormatEta(item.Eta);
        ResumeValue.Text = item.SupportsResume || item.Kind == DownloadKind.Hls ? "نعم" : "لا";

        Bar.IsIndeterminate = status == DownloadStatus.Downloading && pct < 0;
        Bar.Value = Math.Max(0, pct);
        Bar.Foreground = (Brush)FindResource(status switch
        {
            DownloadStatus.Completed => "SuccessBrush",
            DownloadStatus.Failed => "DangerBrush",
            DownloadStatus.Paused => "MutedBrush",
            _ => "AccentBrush",
        });

        PauseBtn.Content = status switch
        {
            DownloadStatus.Paused => "استئناف",
            DownloadStatus.Failed => "إعادة المحاولة",
            DownloadStatus.Completed => "فتح الملف",
            _ => "إيقاف مؤقت",
        };
        FolderBtn.Visibility = status == DownloadStatus.Completed ? Visibility.Visible : Visibility.Collapsed;
        CloseBtn.Content = status == DownloadStatus.Completed ? "إغلاق" : "إلغاء";
        CloseBtn.ToolTip = status == DownloadStatus.Completed ? null : "يوقف التحميل ويغلق النافذة؛ يبقى في القائمة لتستأنفه لاحقاً";

        var limit = App.Current.Settings.SpeedLimitKBps;
        GlobalLimitText.Text = limit > 0
            ? $"الحد العام لكل التحميلات: {limit} KB/ث. يُطبَّق الأقل بين الحدّين."
            : "لا يوجد حد عام للسرعة. يمكنك ضبطه من زر حد السرعة في النافذة الرئيسية.";

        RefreshConnections(item, status);

        if (status != _lastStatus)
        {
            _lastStatus = status;
            // The "download complete" window takes over from here when it is enabled.
            if (status == DownloadStatus.Completed &&
                (AutoCloseCheck.IsChecked == true || App.Current.Settings.ShowCompletedDialog)) Close();
        }
    }

    private static string StatusText(DownloadItem item) => item.Status switch
    {
        DownloadStatus.Downloading when item.Kind == DownloadKind.YtDlp && item.Progress < 0 => "جارٍ تحضير الفيديو…",
        DownloadStatus.Downloading => item.Speed > 1 ? "يستقبل البيانات…" : "جارٍ الاتصال…",
        DownloadStatus.Queued when item.ScheduledAt > DateTime.Now => "مجدول للساعة " + item.ScheduledAt!.Value.ToString("HH:mm"),
        DownloadStatus.Queued => "في الانتظار",
        DownloadStatus.Paused => "متوقف مؤقتاً",
        DownloadStatus.Completed => "اكتمل التحميل",
        DownloadStatus.Failed => "فشل: " + (item.Error ?? "خطأ غير معروف"),
        _ => "",
    };

    private static string FormatEta(TimeSpan? eta)
    {
        if (eta == null) return "—";
        var t = eta.Value;
        if (t.TotalSeconds < 1) return "أقل من ثانية";
        var parts = new List<string>();
        if (t.TotalHours >= 1) parts.Add($"{(int)t.TotalHours} ساعة");
        if (t.Minutes > 0) parts.Add($"{t.Minutes} دقيقة");
        if (t.TotalHours < 1 && t.Seconds > 0) parts.Add($"{t.Seconds} ثانية");
        return string.Join(" و", parts);
    }

    private void RefreshConnections(DownloadItem item, DownloadStatus status)
    {
        var segments = item.Segments; // replaced, never mutated in place, while a download runs
        string? note = null;
        if (item.Kind == DownloadKind.Hls)
            note = "بث HLS: تُحمَّل المقاطع بالتوازي ثم تُدمج في ملف واحد.";
        else if (status == DownloadStatus.Completed)
            note = "اكتمل التحميل.";
        else if (segments.Count == 0)
            note = item.SupportsResume || status != DownloadStatus.Downloading
                ? "يظهر توزيع الاتصالات عند بدء التحميل."
                : "الخادم لا يدعم التقسيم: اتصال واحد.";

        Map.Update(segments, status == DownloadStatus.Completed);
        NoConnText.Text = note ?? "";
        NoConnText.Visibility = note != null ? Visibility.Visible : Visibility.Collapsed;
        if (note != null)
        {
            _connections.Clear();
            return;
        }

        while (_connections.Count > segments.Count) _connections.RemoveAt(_connections.Count - 1);
        for (int i = 0; i < segments.Count; i++)
        {
            if (i >= _connections.Count) _connections.Add(new ConnectionRow(i + 1));
            _connections[i].Update(segments[i], status);
        }
    }

    // ---------------------------------------------------------------- tabs & options

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (StatusPanel == null) return; // during InitializeComponent
        StatusPanel.Visibility = TabStatus.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SpeedPanel.Visibility = TabSpeed.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DonePanel.Visibility = TabDone.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Limit_Changed(object sender, RoutedEventArgs e) => ApplyLimit();

    private void LimitBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (LimitCheck?.IsChecked == true) ApplyLimit();
    }

    private void ApplyLimit()
    {
        if (!_ready) return;
        if (LimitCheck.IsChecked != true)
        {
            Item.SpeedLimitKBps = 0;
            LimitError.Visibility = Visibility.Collapsed;
            return;
        }
        if (int.TryParse(LimitBox.Text.Trim(), out var kb) && kb > 0)
        {
            Item.SpeedLimitKBps = kb;
            LimitError.Visibility = Visibility.Collapsed;
        }
        else LimitError.Visibility = Visibility.Visible;
    }

    private void DoneOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        Item.OpenFileWhenDone = OpenFileCheck.IsChecked == true;
        Item.OpenFolderWhenDone = OpenFolderCheck.IsChecked == true;
    }

    // ---------------------------------------------------------------- buttons

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        var show = DetailsPanel.Visibility != Visibility.Visible;
        DetailsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailsBtn.Content = show ? "إخفاء التفاصيل" : "عرض التفاصيل";
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        switch (Item.Status)
        {
            case DownloadStatus.Completed: MainWindow.OpenFile(Item); break;
            case DownloadStatus.Paused or DownloadStatus.Failed: Manager.Start(Item); break;
            default: Manager.Pause(Item); break;
        }
        Refresh();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (Item.Status != DownloadStatus.Completed) Manager.Pause(Item);
        Close();
    }

    private void Folder_Click(object sender, RoutedEventArgs e) => MainWindow.ShowInFolder(Item);
}

/// <summary>One line of the connections list.</summary>
public sealed class ConnectionRow : ObservableObject
{
    private static readonly Brush Text = (Brush)Application.Current.FindResource("TextBrush");
    private static readonly Brush Muted = (Brush)Application.Current.FindResource("MutedBrush");

    private string _doneText = "";
    private string _info = "";
    private Brush _infoBrush = Muted;

    public ConnectionRow(int number) => Number = number;

    public int Number { get; }
    public string DoneText { get => _doneText; private set => Set(ref _doneText, value); }
    public string Info { get => _info; private set => Set(ref _info, value); }
    public Brush InfoBrush { get => _infoBrush; private set => Set(ref _infoBrush, value); }

    public void Update(Segment seg, DownloadStatus status)
    {
        DoneText = FileUtil.FormatSize(seg.Downloaded);
        var finished = seg.TotalLength > 0 && seg.Downloaded >= seg.TotalLength;
        (Info, InfoBrush) = finished ? ("اكتمل جزؤه", Muted) : status switch
        {
            DownloadStatus.Downloading => ("يستقبل البيانات…", Text),
            DownloadStatus.Queued => ("في الانتظار", Muted),
            DownloadStatus.Failed => ("توقف بسبب خطأ", Muted),
            _ => ("متوقف", Muted),
        };
    }
}
