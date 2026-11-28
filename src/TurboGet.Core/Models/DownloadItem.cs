using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace TurboGet.Core.Models;

public enum DownloadStatus { Queued, Downloading, Paused, Completed, Failed }

public enum DownloadKind { Http, Hls, YtDlp }

public enum FileCategory { Video, Audio, Documents, Programs, Archives, Images, Other }

/// <summary>A byte range of the file that is downloaded by one connection.</summary>
public class Segment
{
    public long Start { get; set; }
    /// <summary>Inclusive end offset. -1 means "until the end" (unknown size).</summary>
    public long End { get; set; }
    public long Downloaded { get; set; }

    [JsonIgnore] public long Position => Start + Downloaded;
    [JsonIgnore] public long Remaining => End < 0 ? long.MaxValue : End - Position + 1;
    [JsonIgnore] public long TotalLength => End >= Start ? (End - Start + 1) : -1;
    [JsonIgnore] public double Percent => TotalLength > 0 ? Math.Clamp(Downloaded * 100.0 / TotalLength, 0, 100) : 0;
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class DownloadItem : ObservableObject
{
    private DownloadStatus _status = DownloadStatus.Queued;
    private string _fileName = "";
    private long _totalBytes = -1;
    private long _downloadedBytes;
    private double _speed;
    private string? _error;
    private int _hlsDone;
    private int _hlsTotal;
    private double _ytDlpPercent = -1;
    private DateTime? _scheduledAt;
    private string _saveDir = "";
    private int _speedLimitKBps;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public string? Referer { get; set; }
    public string? UserAgent { get; set; }
    public string? Cookies { get; set; }
    public string? Quality { get; set; }
    public DownloadKind Kind { get; set; } = DownloadKind.Http;
    public int Connections { get; set; } = 16;
    public bool SupportsResume { get; set; }
    public bool Probed { get; set; }
    public bool ForceStart { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }
    public FileCategory Category { get; set; } = FileCategory.Other;
    /// <summary>The user picked the category: keep it instead of re-detecting it from the final file name.</summary>
    public bool CategoryLocked { get; set; }
    public string? Description { get; set; }

    /// <summary>Speed limit for this download only, in KB/s (0 = none). Applies on top of the global limit.</summary>
    public int SpeedLimitKBps
    {
        get => _speedLimitKBps;
        set
        {
            var v = Math.Max(0, value);
            if (Set(ref _speedLimitKBps, v)) Limiter.BytesPerSecond = v * 1024L;
        }
    }

    [JsonIgnore] public Engine.SpeedLimiter Limiter { get; } = new();

    // What to do when this download finishes (set from its progress window; not saved).
    [JsonIgnore] public bool OpenFileWhenDone { get; set; }
    [JsonIgnore] public bool OpenFolderWhenDone { get; set; }
    public List<Segment> Segments { get; set; } = new();

    // yt-dlp multi-stream downloads (video + audio): which resolved stream <see cref="Segments"/> belong to,
    // so a paused download can resume that stream instead of starting over.
    public int YtStreamIndex { get; set; } = -1;
    public string? YtStreamExt { get; set; }
    public long YtStreamTotal { get; set; } = -1;

    public string SaveDir { get => _saveDir; set => Set(ref _saveDir, value); }

    public string FileName
    {
        get => _fileName;
        set { if (Set(ref _fileName, value)) { Raise(nameof(FullPath)); } }
    }

    public DownloadStatus Status
    {
        get => _status;
        set { if (Set(ref _status, value)) { Raise(nameof(IsActive)); Raise(nameof(IsCompleted)); Raise(nameof(CanPause)); Raise(nameof(CanStart)); } }
    }

    public long TotalBytes { get => _totalBytes; set { if (Set(ref _totalBytes, value)) Raise(nameof(Progress)); } }

    public long DownloadedBytes { get => _downloadedBytes; set { if (Set(ref _downloadedBytes, value)) Raise(nameof(Progress)); } }

    public int HlsDone { get => _hlsDone; set { if (Set(ref _hlsDone, value)) Raise(nameof(Progress)); } }
    public int HlsTotal { get => _hlsTotal; set { if (Set(ref _hlsTotal, value)) Raise(nameof(Progress)); } }

    [JsonIgnore]
    public double YtDlpPercent { get => _ytDlpPercent; set { if (Set(ref _ytDlpPercent, value)) Raise(nameof(Progress)); } }

    public string? Error { get => _error; set => Set(ref _error, value); }

    public DateTime? ScheduledAt { get => _scheduledAt; set => Set(ref _scheduledAt, value); }

    [JsonIgnore]
    public double Speed { get => _speed; set { if (Set(ref _speed, value)) Raise(nameof(Eta)); } }

    [JsonIgnore] public string FullPath => Path.Combine(SaveDir, FileName);
    [JsonIgnore] public bool IsActive => Status == DownloadStatus.Downloading;
    [JsonIgnore] public bool IsCompleted => Status == DownloadStatus.Completed;
    [JsonIgnore] public bool CanPause => Status is DownloadStatus.Downloading or DownloadStatus.Queued;
    [JsonIgnore] public bool CanStart => Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Queued;

    /// <summary>Progress in percent (0-100), or -1 when unknown.</summary>
    [JsonIgnore]
    public double Progress
    {
        get
        {
            if (Status == DownloadStatus.Completed) return 100;
            if (Kind == DownloadKind.Hls)
                return HlsTotal > 0 ? Math.Min(100, HlsDone * 100.0 / HlsTotal) : 0;
            if (Kind == DownloadKind.YtDlp && YtDlpPercent >= 0)
                return Math.Min(100, YtDlpPercent);
            if (TotalBytes <= 0) return -1;
            return Math.Min(100, DownloadedBytes * 100.0 / TotalBytes);
        }
    }

    [JsonIgnore]
    public TimeSpan? Eta
    {
        get
        {
            if (Status != DownloadStatus.Downloading || Speed < 1 || TotalBytes <= 0) return null;
            var left = TotalBytes - DownloadedBytes;
            return left <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(left / Speed);
        }
    }

    public void NotifyProgress() { Raise(nameof(Progress)); Raise(nameof(Eta)); }
}
