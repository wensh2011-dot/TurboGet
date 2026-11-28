using System.Text.Json;
using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

public sealed record AddRequest(
    string Url,
    string? Referer = null,
    string? UserAgent = null,
    string? Cookies = null,
    string? FileName = null,
    string? SaveDir = null,
    int? Connections = null,
    bool Start = true,
    DateTime? ScheduledAt = null,
    string? Quality = null,
    string? Description = null,
    FileCategory? Category = null);

/// <summary>Owns the download list: queueing, scheduling, concurrency, persistence.</summary>
public sealed class DownloadManager : IDisposable
{
    private readonly string _dataDir;
    private readonly object _lock = new();
    private readonly List<DownloadItem> _items = new();
    private readonly Dictionary<Guid, (CancellationTokenSource Cts, Task Task)> _running = new();
    private readonly Dictionary<string, Task<DownloadItem>> _pendingAdds = new();
    private readonly SpeedLimiter _limiter = new();
    private readonly HttpDownloader _http;
    private readonly HlsDownloader _hls;
    private readonly YtDlpDownloader _ytdlp;
    private readonly Timer _timer;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private volatile bool _dirty;
    private int _ticks;
    private int _tickBusy;
    private bool _disposed;

    public AppSettings Settings { get; }

    public event Action<DownloadItem>? ItemAdded;
    public event Action<DownloadItem>? ItemRemoved;
    public event Action<DownloadItem>? ItemCompleted;
    public event Action<DownloadItem>? ItemFailed;

    public DownloadManager(AppSettings settings, string? dataDir = null, bool autoTick = true)
    {
        Settings = settings;
        _dataDir = dataDir ?? AppSettings.DataDir;
        _http = new HttpDownloader(_limiter);
        _hls = new HlsDownloader(_limiter);
        _ytdlp = new YtDlpDownloader(_limiter);
        ApplySettings();
        Load();
        _timer = new Timer(_ => { if (autoTick) Tick(); }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public IReadOnlyList<DownloadItem> Snapshot()
    {
        lock (_lock) return _items.ToList();
    }

    /// <summary>The unfinished download of this link, if it is already in the list.</summary>
    public DownloadItem? FindUnfinished(string url, string? quality)
    {
        lock (_lock)
            return _items.FirstOrDefault(i => i.Url == url && i.Quality == quality && i.Status != DownloadStatus.Completed);
    }

    public double TotalSpeed
    {
        get { lock (_lock) return _items.Where(i => i.IsActive).Sum(i => i.Speed); }
    }

    public int ActiveCount => _running.Count;

    public void ApplySettings()
    {
        _limiter.BytesPerSecond = (long)Settings.SpeedLimitKBps * 1024;
    }

    // ---------------------------------------------------------------- add / control

    public static bool LooksLikeHls(string url)
    {
        try { return new Uri(url).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase); }
        catch { return url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase); }
    }

    public async Task<DownloadItem> AddAsync(AddRequest req, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(req.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Only http/https links are supported.", nameof(req));

        var key = req.Url + "\n" + (req.Quality ?? "");
        TaskCompletionSource<DownloadItem> adding = null!;
        Task<DownloadItem>? pending;
        lock (_lock)
        {
            var dup = _items.FirstOrDefault(i => i.Url == req.Url && i.Quality == req.Quality && i.Status != DownloadStatus.Completed);
            if (dup != null)
            {
                if (req.ScheduledAt != null)
                {
                    // Re-adding with a schedule: move the existing item to that time instead of starting it now.
                    dup.ScheduledAt = req.ScheduledAt;
                    if (dup.Status is not DownloadStatus.Downloading)
                    {
                        dup.ForceStart = false;
                        dup.Error = null;
                        dup.Status = DownloadStatus.Queued;
                    }
                    _dirty = true;
                }
                else if (req.Start) Start(dup);
                return dup;
            }

            // The same link is already being added (the item only joins _items after the probe, which can take
            // seconds). A second request in that window — the browser sending the hand-off twice, a retried
            // request, two extension copies — used to pass the check above and create "name (1).ext".
            if (!_pendingAdds.TryGetValue(key, out pending))
            {
                adding = new TaskCompletionSource<DownloadItem>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingAdds[key] = adding.Task;
            }
        }
        if (pending != null) return await pending.ConfigureAwait(false);

        try
        {
            var added = await AddNewAsync(req, ct).ConfigureAwait(false);
            adding.TrySetResult(added);
            return added;
        }
        catch (Exception ex)
        {
            adding.TrySetException(ex);
            _ = adding.Task.Exception; // observed: a waiting duplicate gets it, otherwise nobody needs it
            throw;
        }
        finally
        {
            // AddNewAsync put the item in _items (under the lock) before this runs, so there is no gap
            // in which a new request finds neither the pending add nor the item.
            lock (_lock) _pendingAdds.Remove(key);
        }
    }

    private async Task<DownloadItem> AddNewAsync(AddRequest req, CancellationToken ct)
    {
        var kind =(!string.IsNullOrWhiteSpace(req.Quality) || YtDlpDownloader.LooksLikeVideoSite(req.Url)) ? DownloadKind.YtDlp
                 : LooksLikeHls(req.Url) ? DownloadKind.Hls : DownloadKind.Http;

        var item = new DownloadItem
        {
            Url = req.Url,
            Referer = req.Referer,
            UserAgent = req.UserAgent,
            Cookies = req.Cookies,
            Quality = req.Quality,
            Connections = Math.Clamp(req.Connections ?? Settings.Connections, 1, 32),
            ScheduledAt = req.ScheduledAt,
            Kind = kind,
            Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim(),
        };

        string name;
        if (item.Kind == DownloadKind.YtDlp)
        {
            var ext = string.Equals(req.Quality, "audio", StringComparison.OrdinalIgnoreCase) ? ".mp3" : ".mp4";
            var baseName = !string.IsNullOrWhiteSpace(req.FileName) ? req.FileName : FileUtil.FileNameFromUrl(req.Url);
            baseName = FileUtil.SanitizeFileName(Path.GetFileNameWithoutExtension(baseName));
            if (string.IsNullOrWhiteSpace(baseName) || baseName.Equals("watch", StringComparison.OrdinalIgnoreCase))
                baseName = "Video";
            if (!string.IsNullOrWhiteSpace(req.Quality) && req.Quality != "best" && req.Quality != "audio")
                baseName += $" ({req.Quality})";
            name = baseName + ext;
            item.SupportsResume = true;
        }
        else if (item.Kind == DownloadKind.Hls)
        {
            var baseName = !string.IsNullOrWhiteSpace(req.FileName) ? req.FileName : FileUtil.FileNameFromUrl(req.Url);
            baseName = FileUtil.SanitizeFileName(baseName);
            if (baseName.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^5];
            if (baseName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];
            name = baseName + ".mp4";
        }
        else
        {
            name = !string.IsNullOrWhiteSpace(req.FileName) ? FileUtil.SanitizeFileName(req.FileName) : "";
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (name.Length > 0) probeCts.CancelAfter(TimeSpan.FromSeconds(3));
                var probe = await Http.ProbeAsync(item, probeCts.Token).ConfigureAwait(false);
                item.TotalBytes = probe.Length;
                item.SupportsResume = probe.AcceptsRanges;
                item.Probed = true;
                if (name.Length == 0) name = probe.FileName;
                else if (string.IsNullOrEmpty(Path.GetExtension(name))) name += Path.GetExtension(probe.FileName);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // Probe timed out or failed: HttpDownloader probes again when the worker starts.
                if (name.Length == 0) name = FileUtil.FileNameFromUrl(req.Url);
            }
        }

        item.Category = req.Category ?? FileUtil.Categorize(name);
        item.CategoryLocked = req.Category != null;
        item.SaveDir = req.SaveDir ?? Settings.DirFor(item.Category);

        lock (_lock)
        {
            item.FileName = FileUtil.UniqueName(item.SaveDir, name,
                p => _items.Any(i => i.Status != DownloadStatus.Completed && string.Equals(i.FullPath, p, StringComparison.OrdinalIgnoreCase)));
            item.Status = req.Start ? DownloadStatus.Queued : DownloadStatus.Paused;
            if (req.Start) item.ForceStart = false;
            _items.Add(item);
            _dirty = true;
        }

        ItemAdded?.Invoke(item);
        Tick();
        return item;
    }

    /// <summary>Start now (ignores the schedule window).</summary>
    public void Start(DownloadItem item)
    {
        if (item.Status is DownloadStatus.Completed or DownloadStatus.Downloading) return;
        item.Error = null;
        item.ForceStart = true;
        item.ScheduledAt = null; // "start now" overrides a per-item schedule too, not just the global window
        item.Status = DownloadStatus.Queued;
        _dirty = true;
        Tick();
    }

    public void Pause(DownloadItem item)
    {
        if (item.Status is not (DownloadStatus.Downloading or DownloadStatus.Queued)) return;
        item.ForceStart = false;
        StopInternal(item, DownloadStatus.Paused);
    }

    public void StartAll()
    {
        foreach (var i in Snapshot()) Start(i);
    }

    public void PauseAll()
    {
        foreach (var i in Snapshot()) Pause(i);
    }

    private void StopInternal(DownloadItem item, DownloadStatus newStatus)
    {
        item.Status = newStatus;
        item.Speed = 0;
        lock (_lock)
        {
            if (_running.TryGetValue(item.Id, out var r)) r.Cts.Cancel();
        }
        _dirty = true;
    }

    public async Task RemoveAsync(DownloadItem item, bool deleteFile)
    {
        Task? task = null;
        bool wasCompleted;
        lock (_lock)
        {
            // Read before changing the status; also done under the lock so Tick can't start it in between.
            wasCompleted = item.IsCompleted;
            if (!wasCompleted) item.Status = DownloadStatus.Paused;
            if (_running.TryGetValue(item.Id, out var r)) { r.Cts.Cancel(); task = r.Task; }
        }
        if (task != null) { try { await task.ConfigureAwait(false); } catch { } }

        lock (_lock) { _items.Remove(item); _dirty = true; }

        try
        {
            if (File.Exists(item.FullPath + ".tgpart")) File.Delete(item.FullPath + ".tgpart");
            if (Directory.Exists(item.FullPath + ".tgparts")) Directory.Delete(item.FullPath + ".tgparts", true);
            if (item.Kind == DownloadKind.YtDlp) YtDlpDownloader.CleanupStreamParts(item); // hidden ".<id>.s0.mp4" parts
            if (deleteFile && wasCompleted && File.Exists(item.FullPath)) File.Delete(item.FullPath);
        }
        catch { /* file in use: leave it */ }

        ItemRemoved?.Invoke(item);
        Save();
    }

    public async Task ClearCompletedAsync()
    {
        foreach (var i in Snapshot().Where(i => i.IsCompleted)) await RemoveAsync(i, false).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- scheduler

    public bool InScheduleWindow(DateTime now)
    {
        if (!Settings.ScheduleEnabled) return true;
        if (!Settings.TryGetWindow(out var start, out var end)) return true;
        if (start == end) return true; // e.g. 00:00–00:00 = all day
        var t = now.TimeOfDay;
        return start < end ? t >= start && t < end : t >= start || t < end;
    }

    public void Tick()
    {
        if (_disposed || Interlocked.Exchange(ref _tickBusy, 1) == 1) return;
        try
        {
            var now = DateTime.Now;
            var windowOpen = InScheduleWindow(now);
            List<DownloadItem> items;
            lock (_lock) items = _items.ToList();

            if (!windowOpen)
            {
                // Schedule window closed: send non-forced downloads back to the queue.
                foreach (var i in items.Where(i => i.Status == DownloadStatus.Downloading && !i.ForceStart))
                    StopInternal(i, DownloadStatus.Queued);
            }

            var max = Math.Max(1, Settings.MaxConcurrent);
            foreach (var item in items.Where(i => i.Status == DownloadStatus.Queued).OrderBy(i => i.CreatedAt))
            {
                lock (_lock)
                {
                    if (_running.Count >= max) break;
                    if (_running.ContainsKey(item.Id)) continue;
                }
                if (item.ScheduledAt.HasValue && item.ScheduledAt.Value > now) continue;
                if (!windowOpen && !item.ForceStart) continue;
                StartInternal(item);
            }

            // Segment progress changes without setting _dirty, so keep saving while anything runs;
            // otherwise a crash mid-download resumes from the last status change (often 0 bytes).
            bool anyRunning;
            lock (_lock) anyRunning = _running.Count > 0;
            if (++_ticks % 3 == 0 && (_dirty || anyRunning)) Save();
        }
        finally { Volatile.Write(ref _tickBusy, 0); }
    }

    private void StartInternal(DownloadItem item)
    {
        // Re-checked under the lock: Tick's Queued check ran without it, and Pause/Remove may have won the race.
        // Registered under the lock too: the task's `finally` needs the same lock to unregister itself.
        lock (_lock)
        {
            if (item.Status != DownloadStatus.Queued || _running.ContainsKey(item.Id) || !_items.Contains(item)) return;
            var cts = new CancellationTokenSource();
            item.Status = DownloadStatus.Downloading;
            item.Error = null;
            var task = Task.Run(() => RunItemAsync(item, cts));
            _running[item.Id] = (cts, task);
        }
        _dirty = true;
    }

    private async Task RunItemAsync(DownloadItem item, CancellationTokenSource cts)
    {
        // Raised after all bookkeeping, outside the try: a throwing UI handler must not turn a finished download into "Failed".
        Action<DownloadItem>? outcome = null;
        try
        {
            if (item.Kind == DownloadKind.YtDlp) await _ytdlp.DownloadAsync(item, cts.Token).ConfigureAwait(false);
            else if (item.Kind == DownloadKind.Hls) await _hls.DownloadAsync(item, cts.Token).ConfigureAwait(false);
            else await _http.DownloadAsync(item, cts.Token).ConfigureAwait(false);

            item.Segments = new List<Segment>();
            if (!item.CategoryLocked) item.Category = FileUtil.Categorize(item.FileName);
            item.CompletedAt = DateTime.Now;
            item.Speed = 0;
            item.ForceStart = false;
            item.Status = DownloadStatus.Completed;
            item.NotifyProgress();
            outcome = ItemCompleted;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (item.Status == DownloadStatus.Downloading) item.Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            item.Error = ex.Message;
            item.Status = DownloadStatus.Failed;
            outcome = ItemFailed;
        }
        finally
        {
            item.Speed = 0;
            lock (_lock) _running.Remove(item.Id);
            cts.Dispose();
            _dirty = true;
            Save();
            Tick();
        }

        try { outcome?.Invoke(item); } catch { /* notification failures are not download failures */ }
    }

    // ---------------------------------------------------------------- persistence

    private string DbPath => Path.Combine(_dataDir, "downloads.json");

    private void Load()
    {
        var list = TryRead(DbPath) ?? TryRead(DbPath + ".tmp");
        if (list == null)
        {
            // Unreadable list: keep the file aside instead of letting the next Save() overwrite the user's history.
            try
            {
                if (File.Exists(DbPath))
                    File.Move(DbPath, DbPath + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            }
            catch { }
            return;
        }

        foreach (var i in list)
        {
            if (i.Status == DownloadStatus.Downloading) i.Status = DownloadStatus.Paused;
            // Plain queue items wait for the user after a restart, but scheduled ones must still fire on time.
            else if (i.Status == DownloadStatus.Queued && i.ScheduledAt == null && !Settings.ScheduleEnabled)
                i.Status = DownloadStatus.Paused;
            i.ForceStart = false;
            // The app may have been killed mid-write: step back a little so no unwritten bytes are trusted.
            foreach (var s in i.Segments) s.Downloaded = Math.Max(0, s.Downloaded - 256 * 1024);
            i.DownloadedBytes = i.Segments.Sum(s => s.Downloaded);
            _items.Add(i);
        }
    }

    private static List<DownloadItem>? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return path.EndsWith(".tmp") ? null : new List<DownloadItem>();
            return JsonSerializer.Deserialize<List<DownloadItem>>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    public void Save()
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(_dataDir);
                var tmp = DbPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_items, _json));
                File.Move(tmp, DbPath, true);
                _dirty = false;
            }
        }
        catch { /* retry on the next tick */ }
    }

    public async Task WaitForIdleAsync(TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            bool idle;
            lock (_lock) idle = _running.Count == 0 && _items.All(i => i.Status is not (DownloadStatus.Queued or DownloadStatus.Downloading));
            if (idle) return;
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        List<Task> tasks;
        lock (_lock)
        {
            foreach (var r in _running.Values) r.Cts.Cancel();
            tasks = _running.Values.Select(r => r.Task).ToList();
        }
        try { Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(5)); } catch { }
        foreach (var i in Snapshot().Where(i => i.Status == DownloadStatus.Downloading)) i.Status = DownloadStatus.Paused;
        Save();
    }
}
