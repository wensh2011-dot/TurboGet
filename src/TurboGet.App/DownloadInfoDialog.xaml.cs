using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.App;

/// <summary>
/// Shown when the browser hands over a download: where to save it, under which category, and whether to start
/// now or later. Nothing is added to the list until the user chooses.
/// </summary>
public partial class DownloadInfoDialog : Window
{
    private readonly AddRequest _req;
    private readonly DownloadKind _kind;
    private readonly CancellationTokenSource _probeCts = new();
    private bool _userEditedPath;
    private bool _userPickedCategory;
    private bool _settingPath;
    private bool _settingCategory;
    private bool _closed;

    /// <summary>Identifies the link, so a second hand-off of the same link reuses this window.</summary>
    public string Key { get; }

    public static string KeyFor(AddRequest req) => req.Url + "\n" + (req.Quality ?? "");

    public static string CategoryName(FileCategory c) => c switch
    {
        FileCategory.Video => "فيديو",
        FileCategory.Audio => "صوتيات",
        FileCategory.Documents => "مستندات",
        FileCategory.Programs => "برامج",
        FileCategory.Archives => "ملفات مضغوطة",
        FileCategory.Images => "صور",
        _ => "أخرى",
    };

    public DownloadInfoDialog(AddRequest req)
    {
        InitializeComponent();
        _req = req;
        Key = KeyFor(req);
        _kind = !string.IsNullOrWhiteSpace(req.Quality) || YtDlpDownloader.LooksLikeVideoSite(req.Url) ? DownloadKind.YtDlp
              : DownloadManager.LooksLikeHls(req.Url) ? DownloadKind.Hls : DownloadKind.Http;

        UrlBox.Text = req.Url;
        foreach (var c in Enum.GetValues<FileCategory>())
            CategoryBox.Items.Add(new ComboBoxItem { Content = CategoryName(c), Tag = c });

        ApplyName(InitialName());

        switch (_kind)
        {
            case DownloadKind.YtDlp:
                ResumeText.Text = req.Quality == "audio" ? "صوت MP3" : "فيديو بأعلى جودة متاحة";
                break;
            case DownloadKind.Hls:
                ResumeText.Text = "بث فيديو HLS";
                break;
            default:
                ResumeText.Text = "جارٍ فحص الرابط…";
                break;
        }

        Loaded += async (_, _) =>
        {
            Activate();
            StartBtn.Focus();
            try { await ProbeAsync(_probeCts.Token); }
            catch { /* the size is informative only */ }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _probeCts.Cancel();
        };
    }

    // ---------------------------------------------------------------- name, category, path

    private string InitialName()
    {
        var given = string.IsNullOrWhiteSpace(_req.FileName) ? null : _req.FileName.Trim();
        switch (_kind)
        {
            case DownloadKind.YtDlp:
            {
                var baseName = FileUtil.SanitizeFileName(Path.GetFileNameWithoutExtension(given ?? ""));
                if (string.IsNullOrWhiteSpace(baseName) || baseName.Equals("watch", StringComparison.OrdinalIgnoreCase))
                    baseName = "Video"; // YtDlpDownloader swaps this placeholder for the real title
                return baseName + (_req.Quality == "audio" ? ".mp3" : ".mp4");
            }
            case DownloadKind.Hls:
            {
                var baseName = FileUtil.SanitizeFileName(given ?? FileUtil.FileNameFromUrl(_req.Url));
                if (baseName.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^5];
                if (baseName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];
                return baseName + ".mp4";
            }
            default:
                return FileUtil.SanitizeFileName(given ?? FileUtil.FileNameFromUrl(_req.Url));
        }
    }

    private FileCategory SelectedCategory =>
        CategoryBox.SelectedItem is ComboBoxItem { Tag: FileCategory c } ? c : FileCategory.Other;

    private string CurrentFileName()
    {
        try { return Path.GetFileName(PathBox.Text.Trim()); } catch { return ""; }
    }

    /// <summary>Uses a newly detected file name, without overriding what the user changed.</summary>
    private void ApplyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_userPickedCategory) SelectCategory(FileUtil.Categorize(name));
        if (!_userEditedPath) SetPath(Path.Combine(App.Current.Settings.DirFor(SelectedCategory), name));
        UpdateDerived();
    }

    private void SelectCategory(FileCategory cat)
    {
        _settingCategory = true;
        try
        {
            foreach (ComboBoxItem it in CategoryBox.Items)
                if (it.Tag is FileCategory c && c == cat) { CategoryBox.SelectedItem = it; break; }
        }
        finally { _settingCategory = false; }
    }

    private void SetPath(string path)
    {
        _settingPath = true;
        try { PathBox.Text = path; }
        finally { _settingPath = false; }
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settingCategory || PathBox == null) return;
        _userPickedCategory = true;
        // A new category means that category's folder, unless the user already typed a path of their own.
        if (!_userEditedPath)
        {
            var name = CurrentFileName();
            if (name.Length > 0) SetPath(Path.Combine(App.Current.Settings.DirFor(SelectedCategory), name));
        }
        UpdateDerived();
    }

    private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_settingPath) _userEditedPath = true;
        UpdateDerived();
    }

    private void UpdateDerived()
    {
        if (RememberCheck == null || TypeIcon == null) return; // during InitializeComponent
        RememberCheck.Content = $"تذكّر هذا المسار لفئة «{CategoryName(SelectedCategory)}»";
        string? dir = null;
        try { dir = Path.GetDirectoryName(PathBox.Text.Trim()); } catch { }
        RememberHint.Text = dir ?? "";
        TypeIcon.Source = FileIcons.ForFileName(CurrentFileName());
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        string? dir = null;
        try { dir = Path.GetDirectoryName(PathBox.Text.Trim()); } catch { }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = CurrentFileName(),
            Filter = "كل الملفات|*.*",
            OverwritePrompt = false, // an existing name gets " (1)" added instead of being overwritten
        };
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        if (dlg.ShowDialog(this) == true)
            PathBox.Text = dlg.FileName; // through PathBox_TextChanged → marked as the user's choice
    }

    // ---------------------------------------------------------------- probe

    private async Task ProbeAsync(CancellationToken ct)
    {
        if (_kind == DownloadKind.YtDlp)
        {
            if (!string.IsNullOrWhiteSpace(_req.FileName)) return;
            var title = await YtDlpDownloader.ProbeTitleAsync(_req.Url, ct);
            if (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(title))
                ApplyName(FileUtil.SanitizeFileName(title) + (_req.Quality == "audio" ? ".mp3" : ".mp4"));
            return;
        }
        if (_kind != DownloadKind.Http) return;

        var item = new DownloadItem { Url = _req.Url, Referer = _req.Referer, UserAgent = _req.UserAgent, Cookies = _req.Cookies };
        try
        {
            var probe = await Http.ProbeAsync(item, ct);
            if (ct.IsCancellationRequested) return;
            SizeText.Text = probe.Length > 0 ? FileUtil.FormatSize(probe.Length) : "الحجم غير معروف";
            ResumeText.Text = probe.AcceptsRanges ? "يدعم الاستكمال والتسريع" : "لا يدعم الاستكمال";
            if (string.IsNullOrWhiteSpace(_req.FileName) && !string.IsNullOrWhiteSpace(probe.FileName))
                ApplyName(probe.FileName);
        }
        catch when (!ct.IsCancellationRequested)
        {
            ResumeText.Text = "سيُحدَّد الحجم عند البدء";
        }
    }

    // ---------------------------------------------------------------- submit

    private void Start_Click(object sender, RoutedEventArgs e) => Submit(start: true);
    private void Later_Click(object sender, RoutedEventArgs e) => Submit(start: false);

    private async void Submit(bool start)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var path = PathBox.Text.Trim();
        string? dir = null, name = null;
        try
        {
            if (Path.IsPathFullyQualified(path))
            {
                dir = Path.GetDirectoryName(path);
                name = Path.GetFileName(path);
            }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(name))
        {
            ShowError(@"اكتب مساراً كاملاً للحفظ، مثل D:\Downloads\file.zip");
            return;
        }
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex)
        {
            ShowError("تعذّر إنشاء مجلد الحفظ: " + ex.Message);
            return;
        }

        var cat = SelectedCategory;
        if (RememberCheck.IsChecked == true)
        {
            var s = App.Current.Settings;
            s.CategoryDirs[cat.ToString()] = dir;
            try { s.Save(); } catch { /* used for this session; saved again on exit */ }
        }

        SetBusy(true);
        try
        {
            var req = _req with
            {
                FileName = name,
                SaveDir = dir,
                Start = start,
                Description = DescriptionBox.Text,
                Category = _userPickedCategory ? cat : null,
            };
            var manager = App.Current.Manager;
            var item = await manager.AddAsync(req);
            if (start)
            {
                manager.Start(item); // "start now" also ignores a closed schedule window
                App.Current.ShowProgress(item);
            }
            if (!_closed) Close();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ShowError(ex.Message);
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy) => StartBtn.IsEnabled = LaterBtn.IsEnabled = CancelBtn.IsEnabled = !busy;

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }
}
