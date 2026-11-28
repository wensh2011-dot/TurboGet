using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;
using Forms = System.Windows.Forms;

namespace TurboGet.App;

public partial class AddDownloadDialog : Window
{
    // YtDlpDownloader replaces a base name of "Video" with the real title when the download starts,
    // so the placeholder must stay exactly this.
    private const string VideoPlaceholderName = "Video.mp4";

    private readonly AddRequest? _preset;
    private CancellationTokenSource? _probeCts;
    private bool _userEditedName;
    private bool _userEditedDir;
    private bool _settingName;
    private bool _settingDir;
    private bool _closed;

    public AddDownloadDialog(AddRequest? preset = null)
    {
        InitializeComponent();
        _preset = preset;

        var s = App.Current.Settings;
        ConnectionsBox.Text = s.Connections.ToString();
        SetSaveDir(s.DownloadDir);

        if (preset != null)
        {
            // Name and folder first (the TextChanged handlers mark them as user-chosen),
            // then the URL, so the probe it triggers respects them.
            if (!string.IsNullOrWhiteSpace(preset.SaveDir))
                SaveDirBox.Text = preset.SaveDir;
            if (!string.IsNullOrWhiteSpace(preset.FileName))
                FileNameBox.Text = preset.FileName;
            UrlBox.Text = preset.Url;
        }

        Loaded += (_, _) => UrlBox.Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            _probeCts?.Cancel();
        };
    }

    // ---------------------------------------------------------------- URL probing

    private async void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _probeCts?.Cancel();
        var url = UrlBox.Text.Trim();
        if (!IsHttpUrl(url))
        {
            ProbeInfo.Text = "";
            return;
        }

        var isVideo = YtDlpDownloader.LooksLikeVideoSite(url);
        if (!isVideo && DownloadManager.LooksLikeHls(url))
        {
            ProbeInfo.Text = "بث فيديو HLS (m3u8) — سيتم تحميل المقاطع ودمجها تلقائياً";
            if (!_userEditedName)
                SetFileName(Path.ChangeExtension(FileUtil.FileNameFromUrl(url), ".mp4"));
            return;
        }

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        try
        {
            if (isVideo) await ProbeVideoAsync(url, cts.Token);
            else await ProbeHttpAsync(url, cts.Token);
        }
        catch
        {
            // async void: never let anything escape and take the app down.
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts)) _probeCts = null;
            cts.Dispose();
        }
    }

    private async Task ProbeVideoAsync(string url, CancellationToken ct)
    {
        ProbeInfo.Text = "رابط فيديو (يوتيوب / منصة فيديو) — جارٍ جلب عنوان الفيديو…";
        if (!_userEditedName)
            SetFileName(VideoPlaceholderName);

        string? title;
        try
        {
            await Task.Delay(300, ct);
            title = await YtDlpDownloader.ProbeTitleAsync(url, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            title = null;
        }
        if (ct.IsCancellationRequested) return;

        if (!string.IsNullOrWhiteSpace(title))
        {
            if (!_userEditedName)
                SetFileName(title + ".mp4");
            ProbeInfo.Text = $"فيديو جاهز للتحميل بأعلى جودة • {title}";
        }
        else
        {
            ProbeInfo.Text = "فيديو جاهز للتحميل ودمج الصوت والصورة تلقائياً";
        }
    }

    private async Task ProbeHttpAsync(string url, CancellationToken ct)
    {
        if (!_userEditedName)
            SetFileName(FileUtil.FileNameFromUrl(url));
        ProbeInfo.Text = "جارٍ فحص الرابط…";

        try
        {
            await Task.Delay(350, ct);
            var item = new DownloadItem
            {
                Url = url,
                Referer = _preset?.Referer,
                UserAgent = _preset?.UserAgent,
                Cookies = _preset?.Cookies
            };
            var probe = await Http.ProbeAsync(item, ct);
            if (ct.IsCancellationRequested) return;

            if (!_userEditedName && !string.IsNullOrWhiteSpace(probe.FileName))
                SetFileName(probe.FileName);
            var size = probe.Length > 0 ? FileUtil.FormatSize(probe.Length) : "الحجم غير معروف";
            var resume = probe.AcceptsRanges ? "يدعم الاستكمال والتسريع" : "اتصال واحد";
            ProbeInfo.Text = $"{size} • {resume}";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Includes HTTP timeouts, which surface as TaskCanceledException without our token being cancelled.
            ProbeInfo.Text = "سيتم التحقق من حجم الملف عند بدء التحميل";
        }
    }

    // ---------------------------------------------------------------- name / folder

    private void FileNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingName) return;
        // Clearing the box hands the name back to automatic detection.
        _userEditedName = !string.IsNullOrWhiteSpace(FileNameBox.Text);
        UpdateDefaultFolder();
    }

    private void SaveDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingDir) return;
        _userEditedDir = !string.IsNullOrWhiteSpace(SaveDirBox.Text);
    }

    private void SetFileName(string name)
    {
        _settingName = true;
        try { FileNameBox.Text = name; }
        finally { _settingName = false; }
        UpdateDefaultFolder();
    }

    private void SetSaveDir(string dir)
    {
        _settingDir = true;
        try { SaveDirBox.Text = dir; }
        finally { _settingDir = false; }
    }

    private void UpdateDefaultFolder()
    {
        if (_userEditedDir) return;
        var s = App.Current.Settings;
        var name = FileNameBox.Text.Trim();
        SetSaveDir(s.CategorizeFiles && name.Length > 0
            ? Path.Combine(s.DownloadDir, FileUtil.FolderNames[FileUtil.Categorize(name)])
            : s.DownloadDir);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = SaveDirBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
            SaveDirBox.Text = dlg.SelectedPath; // goes through SaveDirBox_TextChanged → marked as user-chosen
    }

    // ---------------------------------------------------------------- schedule / submit

    private void Schedule_Toggled(object sender, RoutedEventArgs e)
    {
        if (ScheduleTimeBox == null || QueueBtn == null || StartBtn == null) return; // during InitializeComponent
        var on = ScheduleCheck.IsChecked == true;
        ScheduleTimeBox.IsEnabled = on;
        // A scheduled download is queued until its time, so "add to queue" would mean the same thing.
        QueueBtn.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        StartBtn.Content = on ? "جدولة التحميل" : "بدء التحميل الآن";
    }

    private void Start_Click(object sender, RoutedEventArgs e) => Submit(start: true);
    private void Queue_Click(object sender, RoutedEventArgs e) => Submit(start: false);

    private async void Submit(bool start)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var url = UrlBox.Text.Trim();
        if (!IsHttpUrl(url))
        {
            ShowError("الرجاء إدخال رابط صالح يبدأ بـ http:// أو https://");
            return;
        }

        if (!int.TryParse(ConnectionsBox.Text.Trim(), out var conn) || conn < 1 || conn > 32)
        {
            ShowError("عدد الاتصالات يجب أن يكون رقماً من 1 إلى 32");
            return;
        }

        DateTime? scheduled = null;
        if (ScheduleCheck.IsChecked == true)
        {
            if (!AppSettings.TryParseClock(ScheduleTimeBox.Text, out var ts))
            {
                ShowError("صيغة الوقت غير صحيحة. استخدم الصيغة HH:mm مثل 02:30");
                return;
            }
            var dt = DateTime.Today.Add(ts);
            if (dt <= DateTime.Now) dt = dt.AddDays(1);
            scheduled = dt;
        }

        SetBusy(true);
        try
        {
            var req = new AddRequest(
                Url: url,
                Referer: _preset?.Referer,
                UserAgent: _preset?.UserAgent,
                Cookies: _preset?.Cookies,
                FileName: string.IsNullOrWhiteSpace(FileNameBox.Text) ? null : FileNameBox.Text.Trim(),
                SaveDir: string.IsNullOrWhiteSpace(SaveDirBox.Text) ? null : SaveDirBox.Text.Trim(),
                Connections: conn,
                // Only Queued items are picked up by the scheduler; Paused ones never start on their own.
                Start: start || scheduled != null,
                ScheduledAt: scheduled);

            var item = await App.Current.Manager.AddAsync(req);
            if (start && scheduled == null)
                App.Current.Manager.Start(item);
            if (!_closed) DialogResult = true;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ShowError(ex.Message);
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        StartBtn.IsEnabled = QueueBtn.IsEnabled = CancelBtn.IsEnabled = !busy;
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
