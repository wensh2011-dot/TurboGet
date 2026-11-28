using System.Buffers;
using System.Net;
using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

public sealed class FileWriteException : Exception
{
    public FileWriteException(Exception inner) : base("Could not write to disk: " + inner.Message, inner) { }
}

/// <summary>
/// Multi-connection downloader. The file is split into segments that are fetched in parallel with HTTP Range
/// requests; when a connection finishes early it steals half of the biggest remaining segment (dynamic splitting),
/// which keeps every connection busy until the very end.
/// </summary>
public sealed class HttpDownloader
{
    public const int MinSegmentSize = 512 * 1024;
    private const int MinStealSize = 1024 * 1024;
    private const int BufferSize = 128 * 1024;
    private const int MaxRetries = 6;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly SpeedLimiter _limiter;

    public HttpDownloader(SpeedLimiter limiter) => _limiter = limiter;

    private sealed class Ctx
    {
        public required DownloadItem Item { get; init; }
        public required DownloadItem ProgressTarget { get; init; }
        public required string TempPath { get; init; }
        public long BaseDownloadedOffset { get; init; }
        public long OverrideTotalBytes { get; init; } = -1;
        public readonly object Lock = new();
    }

    public async Task DownloadAsync(DownloadItem item, CancellationToken ct)
    {
        Directory.CreateDirectory(item.SaveDir);
        var temp = item.FullPath + ".tgpart";

        if (!item.Probed)
        {
            var probe = await Http.ProbeAsync(item, ct).ConfigureAwait(false);
            item.TotalBytes = probe.Length;
            item.SupportsResume = probe.AcceptsRanges;
            item.Probed = true;
        }

        try
        {
            await RunAsync(item, item, temp, 0, -1, ct).ConfigureAwait(false);
        }
        catch (RangeNotSupportedException)
        {
            // Server lied about range support: restart as a single plain stream.
            item.SupportsResume = false;
            item.Segments = new List<Segment>();
            await RunAsync(item, item, temp, 0, -1, ct).ConfigureAwait(false);
        }
        catch (RemoteSizeChangedException ex)
        {
            // Old segments/bytes belong to a different file version: replan from scratch with the real size.
            item.TotalBytes = ex.ActualLength;
            item.Segments = new List<Segment>();
            await RunAsync(item, item, temp, 0, -1, ct).ConfigureAwait(false);
        }

        FinalizeFile(item, temp);
    }

    /// <summary>
    /// Downloads a resolved media stream URL to <paramref name="destPath"/> using full multi-segment
    /// HTTP Range acceleration while reporting live progress, speed, and segments onto <paramref name="parentItem"/>.
    /// </summary>
    public async Task<long> DownloadSubStreamAsync(
        DownloadItem parentItem,
        string streamUrl,
        string destPath,
        long knownLength,
        long baseDownloadedOffset,
        long grandTotalBytes,
        string? userAgent,
        CancellationToken ct,
        List<Segment>? resumeSegments = null,
        Action<long>? onLengthKnown = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        var temp = destPath + ".tgpart";

        var sub = new DownloadItem
        {
            Url = streamUrl,
            Referer = parentItem.Referer,
            UserAgent = string.IsNullOrWhiteSpace(userAgent) ? parentItem.UserAgent : userAgent,
            Cookies = parentItem.Cookies,
            Connections = Math.Clamp(Math.Max(parentItem.Connections, 16), 1, 32),
            TotalBytes = knownLength,
            SupportsResume = knownLength > 0,
            Probed = knownLength > 0,
        };
        // Segments saved from a paused run of this same stream: RunAsync resumes them if the .tgpart is still there.
        if (resumeSegments is { Count: > 0 } && knownLength > 0) sub.Segments = resumeSegments;

        if (!sub.Probed)
        {
            var probe = await Http.ProbeAsync(sub, ct).ConfigureAwait(false);
            sub.TotalBytes = probe.Length;
            sub.SupportsResume = probe.AcceptsRanges;
            sub.Probed = true;
        }
        onLengthKnown?.Invoke(sub.TotalBytes);

        if (grandTotalBytes <= 0 && sub.TotalBytes > 0)
            grandTotalBytes = baseDownloadedOffset + sub.TotalBytes;
        if (grandTotalBytes > 0)
            parentItem.TotalBytes = grandTotalBytes;

        parentItem.SupportsResume = sub.SupportsResume;

        try
        {
            await RunAsync(sub, parentItem, temp, baseDownloadedOffset, grandTotalBytes, ct).ConfigureAwait(false);
        }
        catch (RangeNotSupportedException)
        {
            sub.SupportsResume = false;
            sub.Segments = new List<Segment>();
            await RunAsync(sub, parentItem, temp, baseDownloadedOffset, grandTotalBytes, ct).ConfigureAwait(false);
        }
        catch (RemoteSizeChangedException ex)
        {
            if (grandTotalBytes > 0)
            {
                grandTotalBytes += ex.ActualLength - sub.TotalBytes;
                parentItem.TotalBytes = grandTotalBytes;
            }
            sub.TotalBytes = ex.ActualLength;
            onLengthKnown?.Invoke(sub.TotalBytes);
            sub.Segments = new List<Segment>();
            await RunAsync(sub, parentItem, temp, baseDownloadedOffset, grandTotalBytes, ct).ConfigureAwait(false);
        }

        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(temp, destPath);
        return new FileInfo(destPath).Length;
    }

    private async Task RunAsync(DownloadItem item, DownloadItem progressTarget, string temp, long baseOffset, long overrideTotal, CancellationToken ct)
    {
        var resumable = item.Segments.Count > 0 && File.Exists(temp) && item.SupportsResume;
        if (!resumable)
        {
            if (File.Exists(temp)) File.Delete(temp);
            item.Segments = PlanSegments(item);
            item.DownloadedBytes = 0;
        }
        if (!ReferenceEquals(item, progressTarget))
        {
            progressTarget.Segments = item.Segments;
        }

        // Preallocate so that every connection can write at its own offset.
        using (var fs = new FileStream(temp, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
        {
            if (item.TotalBytes > 0 && fs.Length != item.TotalBytes) fs.SetLength(item.TotalBytes);
        }

        var ctx = new Ctx
        {
            Item = item,
            ProgressTarget = progressTarget,
            TempPath = temp,
            BaseDownloadedOffset = baseOffset,
            OverrideTotalBytes = overrideTotal,
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        var workers = item.Segments.Where(s => s.Remaining > 0)
            .Select(s => Task.Run(() => WorkerAsync(s, ctx, token), token)).ToList();
        var progress = Task.Run(() => ProgressLoopAsync(ctx, token), CancellationToken.None);

        try
        {
            while (workers.Count > 0)
            {
                var done = await Task.WhenAny(workers).ConfigureAwait(false);
                workers.Remove(done);
                await done.ConfigureAwait(false); // propagate failure
            }
        }
        catch
        {
            linked.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { /* already failing */ }
            throw;
        }
        finally
        {
            linked.Cancel();
            try { await progress.ConfigureAwait(false); } catch { }
            var subSum = item.Segments.Sum(s => s.Downloaded);
            item.DownloadedBytes = subSum;
            progressTarget.DownloadedBytes = baseOffset + subSum;
            progressTarget.Speed = 0;
            progressTarget.NotifyProgress();
        }

        if (item.TotalBytes > 0 && item.Segments.Sum(s => s.Downloaded) < item.TotalBytes)
            throw new IOException("The download finished but the file is incomplete.");
    }

    private static List<Segment> PlanSegments(DownloadItem item)
    {
        if (!item.SupportsResume || item.TotalBytes <= 0)
            return new List<Segment> { new() { Start = 0, End = item.TotalBytes > 0 ? item.TotalBytes - 1 : -1 } };

        var count = (int)Math.Clamp(Math.Min(item.Connections, item.TotalBytes / MinSegmentSize), 1, 32);
        var size = item.TotalBytes / count;
        var list = new List<Segment>();
        for (var i = 0; i < count; i++)
        {
            var start = i * size;
            var end = i == count - 1 ? item.TotalBytes - 1 : start + size - 1;
            list.Add(new Segment { Start = start, End = end });
        }
        return list;
    }

    private async Task WorkerAsync(Segment seg, Ctx ctx, CancellationToken ct)
    {
        var current = seg;
        while (current != null)
        {
            await RunSegmentAsync(current, ctx, ct).ConfigureAwait(false);
            current = TrySteal(ctx);
        }
    }

    private static Segment? TrySteal(Ctx ctx)
    {
        if (!ctx.Item.SupportsResume) return null;
        lock (ctx.Lock)
        {
            Segment? victim = null;
            foreach (var s in ctx.Item.Segments)
                if (s.End >= 0 && s.Remaining > 2 * MinStealSize && (victim == null || s.Remaining > victim.Remaining))
                    victim = s;
            if (victim == null) return null;

            var mid = victim.Position + victim.Remaining / 2;
            var stolen = new Segment { Start = mid, End = victim.End };
            victim.End = mid - 1;
            // copy-on-write so that readers enumerating the old list stay safe
            var updated = new List<Segment>(ctx.Item.Segments) { stolen };
            ctx.Item.Segments = updated;
            if (!ReferenceEquals(ctx.Item, ctx.ProgressTarget))
                ctx.ProgressTarget.Segments = updated;
            return stolen;
        }
    }

    private async Task RunSegmentAsync(Segment seg, Ctx ctx, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long before;
            lock (ctx.Lock)
            {
                if (seg.End >= 0 && seg.Position > seg.End) return;
                before = seg.Position;
            }

            try
            {
                await TransferAsync(seg, ctx, ct).ConfigureAwait(false);
                lock (ctx.Lock)
                {
                    if (seg.End < 0 || seg.Position > seg.End) return;
                }
                attempt = 0; // Completed burst chunk cleanly; continue with next chunk of segment
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsTransient(ex))
            {
                long after;
                lock (ctx.Lock) after = seg.Position;
                if (after > before) attempt = 0; // made progress, so the failure counter restarts
                if (++attempt > MaxRetries) throw;
                var delay = TimeSpan.FromSeconds(Math.Min(15, 1 << (attempt - 1)));
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpStatusException h => h.IsTransient,
        HttpRequestException => true,
        TimeoutException => true,
        OperationCanceledException => true, // read/header timeout (real cancellation is filtered earlier)
        FileWriteException => false,
        IOException => true,
        _ => false,
    };

    private async Task TransferAsync(Segment seg, Ctx ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        var ranged = item.SupportsResume;
        long pos, end;
        lock (ctx.Lock)
        {
            if (!ranged) seg.Downloaded = 0; // plain streams cannot resume: start over
            pos = seg.Position;
            end = seg.End;
        }

        // YouTube (googlevideo.com) throttles individual HTTP Range requests after ~9.5 MB.
        // Requesting 8 MB burst chunks keeps every parallel connection at 100% unthrottled line speed.
        const long BurstChunkSize = 8 * 1024 * 1024;
        var reqEnd = end;
        if (ranged && end >= 0 && item.Url.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
        {
            reqEnd = Math.Min(end, pos + BurstChunkSize - 1);
        }

        using var req = Http.CreateRequest(item, item.Url, ranged ? pos : null, ranged && reqEnd >= 0 ? reqEnd : null);
        HttpResponseMessage resp;
        using (var hcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hcts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                resp = await Http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hcts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for the server");
            }
        }

        using (resp)
        {
            if (ranged)
            {
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = resp.Content.Headers.ContentRange;
                    if (range?.From is long from && from != pos) throw new RangeNotSupportedException();
                    // Segments were planned from TotalBytes; a different real size would silently truncate or 416.
                    if (range?.Length is long actual && item.TotalBytes > 0 && actual != item.TotalBytes)
                        throw new RemoteSizeChangedException(item.TotalBytes, actual);
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    bool wholeFile;
                    lock (ctx.Lock) wholeFile = item.Segments.Count == 1 && pos == 0;
                    if (!wholeFile) throw new RangeNotSupportedException();
                }
                else throw new HttpStatusException(resp.StatusCode);
            }
            else if (!resp.IsSuccessStatusCode)
            {
                throw new HttpStatusException(resp.StatusCode);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fs = new FileStream(ctx.TempPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite,
                4096, FileOptions.Asynchronous);
            fs.Seek(pos, SeekOrigin.Begin);

            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (true)
                {
                    int n;
                    using (var rcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        rcts.CancelAfter(ReadTimeout);
                        try { n = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), rcts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException("Connection stalled");
                        }
                    }

                    if (n == 0)
                    {
                        lock (ctx.Lock)
                        {
                            var targetEnd = seg.End < 0 ? reqEnd : (reqEnd >= 0 ? Math.Min(seg.End, reqEnd) : seg.End);
                            if (targetEnd >= 0 && seg.Position <= targetEnd)
                                throw new IOException("Connection closed before the segment was complete");
                        }
                        return;
                    }

                    await _limiter.WaitAsync(n, ct).ConfigureAwait(false);
                    await ctx.ProgressTarget.Limiter.WaitAsync(n, ct).ConfigureAwait(false);

                    int allowed;
                    bool finished;
                    lock (ctx.Lock)
                    {
                        // The range may have been shortened by another connection stealing our tail.
                        var targetEnd = seg.End < 0 ? reqEnd : (reqEnd >= 0 ? Math.Min(seg.End, reqEnd) : seg.End);
                        var room = targetEnd < 0 ? n : Math.Min(n, targetEnd - seg.Position + 1);
                        allowed = (int)Math.Max(0, room);
                        seg.Downloaded += allowed;
                        finished = targetEnd >= 0 && seg.Position > targetEnd;
                    }

                    if (allowed > 0)
                    {
                        // Deliberately not cancellable: Downloaded was already advanced under the lock, so an
                        // aborted write would leave a hole in the file that resume would then skip over.
                        try { await fs.WriteAsync(buffer.AsMemory(0, allowed), CancellationToken.None).ConfigureAwait(false); }
                        catch (IOException ex)
                        {
                            // Undo the advance: otherwise resume (e.g. after freeing disk space) trusts bytes that
                            // were never written and the finished file contains a hole of zeroes. Safe even if our
                            // tail was stolen meanwhile — the split point is always past this position.
                            lock (ctx.Lock) seg.Downloaded -= allowed;
                            throw new FileWriteException(ex);
                        }
                    }

                    if (finished || allowed < n) return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static async Task ProgressLoopAsync(Ctx ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        var target = ctx.ProgressTarget;
        long last = item.Segments.Sum(s => s.Downloaded);
        var lastTick = Environment.TickCount64;
        double speed = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                var subTotal = item.Segments.Sum(s => s.Downloaded);
                var now = Environment.TickCount64;
                var dt = Math.Max(1, now - lastTick) / 1000.0;
                var inst = (subTotal - last) / dt;
                speed = speed <= 0 ? inst : speed * 0.55 + inst * 0.45;
                last = subTotal; lastTick = now;
                item.DownloadedBytes = subTotal;
                target.DownloadedBytes = ctx.BaseDownloadedOffset + subTotal;
                if (ctx.OverrideTotalBytes > 0) target.TotalBytes = ctx.OverrideTotalBytes;
                target.Speed = speed;
                target.NotifyProgress();
            }
        }
        catch (OperationCanceledException) { }
    }

    private static void FinalizeFile(DownloadItem item, string temp)
    {
        var final = item.FullPath;
        if (File.Exists(final))
        {
            item.FileName = FileUtil.UniqueName(item.SaveDir, item.FileName);
            final = item.FullPath;
        }
        File.Move(temp, final);
        var len = new FileInfo(final).Length;
        if (item.TotalBytes <= 0) item.TotalBytes = len;
        item.DownloadedBytes = len;
    }
}
