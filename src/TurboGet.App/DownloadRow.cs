using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.App;

/// <summary>View-model wrapper that turns a <see cref="DownloadItem"/> into display strings.</summary>
public sealed class DownloadRow : ObservableObject
{
    public DownloadItem Item { get; }

    public DownloadRow(DownloadItem item)
    {
        Item = item;
        item.PropertyChanged += (_, _) => Raise(string.Empty);
    }

    public string Name => Item.FileName;

    public string StatusText => Item.Status switch
    {
        DownloadStatus.Downloading => Item.Progress >= 0
            ? $"{Item.Progress:0.0}%"
            : (Item.Kind == DownloadKind.YtDlp ? "جارٍ التحضير…" : "جارٍ الاتصال…"),
        DownloadStatus.Queued when Item.ScheduledAt > DateTime.Now => "مجدول  " + Item.ScheduledAt!.Value.ToString("HH:mm"),
        DownloadStatus.Queued => "في الانتظار",
        DownloadStatus.Paused => $"متوقف  {Math.Max(0, Item.Progress):0}%",
        DownloadStatus.Completed => "مكتمل",
        DownloadStatus.Failed => ShortError(Item.Error),
        _ => "",
    };

    /// <summary>Full text for the status tooltip (the full error message on failure).</summary>
    public string StatusDetail => Item.Status == DownloadStatus.Failed
        ? "فشل: " + (Item.Error ?? "خطأ غير معروف")
        : StatusText;

    private static string ShortError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "فشل";
        var code = Regex.Match(error, @"\b([45]\d\d)\b");
        return code.Success ? $"فشل ({code.Groups[1].Value})" : "فشل";
    }

    // Status colour is used only for states that need attention; normal states stay neutral.
    public Brush StatusBrush => Item.Status switch
    {
        DownloadStatus.Failed => Danger,
        DownloadStatus.Downloading => Text,
        _ => Muted,
    };

    public Brush ProgressBrush => Item.Status == DownloadStatus.Paused ? Muted : Accent;

    public string SizeText
    {
        get
        {
            if (Item.Status == DownloadStatus.Completed) return FileUtil.FormatSize(Item.TotalBytes);
            if (Item.Kind == DownloadKind.Hls && Item.HlsTotal > 0)
                return $"المقاطع {Item.HlsDone} / {Item.HlsTotal}";
            if (Item.TotalBytes > 0)
                return $"{FileUtil.FormatSize(Item.DownloadedBytes)} من {FileUtil.FormatSize(Item.TotalBytes)}";
            if (Item.DownloadedBytes > 0) return FileUtil.FormatSize(Item.DownloadedBytes);
            // Only say "calculating" while we are actually talking to the server.
            return Item.Status == DownloadStatus.Downloading ? "جارٍ حساب الحجم…" : "—";
        }
    }

    public string SpeedText => Item.Status == DownloadStatus.Downloading && Item.Speed > 1
        ? FileUtil.FormatSize((long)Item.Speed) + "/ث" : "";

    public string EtaText
    {
        get
        {
            var eta = Item.Eta;
            if (eta == null) return "";
            return eta.Value.TotalHours >= 1
                ? $"متبقي {(int)eta.Value.TotalHours}:{eta.Value.Minutes:00}:{eta.Value.Seconds:00}"
                : $"متبقي {eta.Value.Minutes:00}:{eta.Value.Seconds:00}";
        }
    }

    public string ConnectionsText => Item.Status == DownloadStatus.Downloading
        ? (Item.Kind == DownloadKind.YtDlp
            ? $"{Math.Max(Item.Segments.Count, Item.Connections)} قناة • فيديو ({Item.Quality ?? "أفضل جودة"})"
            : Item.Kind == DownloadKind.Hls ? "HLS متعدد القنوات"
            : Item.SupportsResume ? $"{Math.Max(Item.Segments.Count, Item.Connections)} قناة متوازية" : "اتصال واحد") : "";

    public bool HasConnections => ConnectionsText.Length > 0;

    public double ProgressValue => Math.Max(0, Item.Progress);

    public bool IsIndeterminate => Item.Status == DownloadStatus.Downloading &&
        (Item.Progress < 0 || (Item.Kind == DownloadKind.Hls && Item.HlsTotal == 0));

    // No bar for finished or failed rows, and none for queued items that never started.
    public bool ShowProgress => Item.Status == DownloadStatus.Downloading
        || (Item.Status == DownloadStatus.Paused && Item.Progress > 0);

    public bool ShowSegments => Item.Status == DownloadStatus.Downloading && Item.Segments.Count > 1;

    public double[] SegmentPercents
    {
        get
        {
            var segs = Item.Segments;
            if (segs.Count <= 1) return Array.Empty<double>();
            var count = Math.Min(segs.Count, 16);
            var arr = new double[count];
            for (int i = 0; i < count; i++) arr[i] = segs[i].Percent;
            return arr;
        }
    }

    public bool CanPause => Item.Status is DownloadStatus.Downloading or DownloadStatus.Queued;
    public bool CanResume => Item.Status is DownloadStatus.Paused or DownloadStatus.Failed;
    public bool IsCompleted => Item.Status == DownloadStatus.Completed;

    private string Ext => Path.GetExtension(Item.FileName).ToLowerInvariant();

    public string Glyph => Ext switch
    {
        ".pdf" => "\uEA90",
        ".csv" or ".xls" or ".xlsx" => "\uE8A5",
        ".txt" or ".log" or ".md" => "\uE8A5",
        _ => Item.Category switch
        {
            FileCategory.Video => "\uE714",
            FileCategory.Audio => "\uE8D6",
            FileCategory.Documents => "\uE8A5",
            FileCategory.Programs => "\uECAA",
            FileCategory.Archives => "\uF012",
            FileCategory.Images => "\uEB9F",
            _ => "\uE7C3",
        },
    };

    // Muted, distinguishable tints per type instead of neon.
    public Brush GlyphBrush => Ext switch
    {
        ".pdf" => Frozen("#E8837A"),
        ".csv" or ".xls" or ".xlsx" => Frozen("#7BC47F"),
        _ => Item.Category switch
        {
            FileCategory.Video => Frozen("#B39DDB"),
            FileCategory.Audio => Frozen("#E8A0BF"),
            FileCategory.Documents => Frozen("#8AB4F8"),
            FileCategory.Programs => Frozen("#9AA0A6"),
            FileCategory.Archives => Frozen("#E6C27A"),
            FileCategory.Images => Frozen("#7FCFCF"),
            _ => Muted,
        },
    };

    private static readonly Brush Text = Frozen("#F2F2F2");
    private static readonly Brush Muted = Frozen("#9D9D9D");
    private static readonly Brush Accent = Frozen("#4CC2FF");
    private static readonly Brush Danger = Frozen("#FF99A4");

    private static Brush Frozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}
