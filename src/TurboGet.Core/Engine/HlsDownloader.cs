using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

public sealed record HlsKey(Uri Uri, byte[]? Iv);
public sealed record HlsSegment(Uri Uri, long? ByteLength, long? ByteOffset, long Sequence, HlsKey? Key);
public sealed record HlsVariant(Uri Uri, long Bandwidth, int Height, string? AudioGroup);
public sealed record HlsMedia(string Type, string GroupId, Uri? Uri, bool IsDefault);

public sealed class HlsMediaPlaylist
{
    public List<HlsSegment> Segments { get; } = new();
    public HlsSegment? Map { get; set; }
    public bool HasEndList { get; set; }
    public bool UnsupportedEncryption { get; set; }
}

public sealed class HlsMasterPlaylist
{
    public List<HlsVariant> Variants { get; } = new();
    public List<HlsMedia> Media { get; } = new();
}

public static class HlsParser
{
    private static readonly Regex AttrRegex = new("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)", RegexOptions.Compiled);

    public static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static Dictionary<string, string> ParseAttributes(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttrRegex.Matches(s))
            d[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return d;
    }

    public static HlsMasterPlaylist ParseMaster(string text, Uri baseUri)
    {
        var result = new HlsMasterPlaylist();
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[13..]);
                a.TryGetValue("TYPE", out var type);
                a.TryGetValue("GROUP-ID", out var gid);
                Uri? uri = a.TryGetValue("URI", out var u) && u.Length > 0 ? new Uri(baseUri, u) : null;
                result.Media.Add(new HlsMedia(type ?? "", gid ?? "", uri,
                    a.TryGetValue("DEFAULT", out var def) && def.Equals("YES", StringComparison.OrdinalIgnoreCase)));
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[18..]);
                var j = i + 1;
                while (j < lines.Count && (lines[j].Length == 0 || lines[j].StartsWith('#'))) j++;
                if (j >= lines.Count) break;
                long bw = a.TryGetValue("BANDWIDTH", out var b) && long.TryParse(b, out var bv) ? bv : 0;
                var height = 0;
                if (a.TryGetValue("RESOLUTION", out var r) && r.Contains('x') && int.TryParse(r.Split('x')[1], out var h)) height = h;
                a.TryGetValue("AUDIO", out var audio);
                result.Variants.Add(new HlsVariant(new Uri(baseUri, lines[j]), bw, height, audio));
                i = j;
            }
        }
        return result;
    }

    public static HlsMediaPlaylist ParseMedia(string text, Uri baseUri)
    {
        var pl = new HlsMediaPlaylist();
        HlsKey? key = null;
        long seq = 0;
        long? pendingLen = null, pendingOff = null;
        long lastRangeEnd = 0;
        var gotSegment = false;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line[22..], out seq);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[11..]);
                var method = a.GetValueOrDefault("METHOD", "NONE");
                if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase)) key = null;
                else if (method.Equals("AES-128", StringComparison.OrdinalIgnoreCase) && a.TryGetValue("URI", out var ku))
                {
                    byte[]? iv = null;
                    if (a.TryGetValue("IV", out var ivs)) iv = Convert.FromHexString(ivs.Replace("0x", "").Replace("0X", "").PadLeft(32, '0'));
                    key = new HlsKey(new Uri(baseUri, ku), iv);
                }
                else pl.UnsupportedEncryption = true;
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[11..]);
                if (a.TryGetValue("URI", out var mu))
                {
                    long? len = null, off = null;
                    if (a.TryGetValue("BYTERANGE", out var br)) ParseByteRange(br, 0, out len, out off);
                    pl.Map = new HlsSegment(new Uri(baseUri, mu), len, off, -1, key);
                }
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                ParseByteRange(line[17..], lastRangeEnd, out pendingLen, out pendingOff);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                pl.HasEndList = true;
            }
            else if (!line.StartsWith('#'))
            {
                pl.Segments.Add(new HlsSegment(new Uri(baseUri, line), pendingLen, pendingOff, seq++, key));
                if (pendingLen.HasValue) lastRangeEnd = pendingOff!.Value + pendingLen.Value;
                pendingLen = pendingOff = null;
                gotSegment = true;
            }
        }
        _ = gotSegment;
        return pl;
    }

    private static void ParseByteRange(string s, long defaultOffset, out long? len, out long? off)
    {
        var parts = s.Split('@');
        len = long.Parse(parts[0], CultureInfo.InvariantCulture);
        off = parts.Length > 1 ? long.Parse(parts[1], CultureInfo.InvariantCulture) : defaultOffset;
    }
}

public static class Ffmpeg
{
    /// <summary>Lets tests (or users) force the "no ffmpeg" code path.</summary>
    public static bool Disabled { get; set; }

    public static string? Find()
    {
        if (Disabled) return null;
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        foreach (var dir in new[] { exeDir, Path.Combine(exeDir, "tools"), Path.Combine(exeDir, "ffmpeg"), AppContext.BaseDirectory })
        {
            var p = Path.Combine(dir, "ffmpeg.exe");
            if (File.Exists(p)) return p;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    public static async Task RunAsync(string ffmpegPath, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg");
        var err = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) err.AppendLine(e.Data); };
        proc.OutputDataReceived += (_, _) => { };
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            throw;
        }
        if (proc.ExitCode != 0)
        {
            var msg = err.ToString();
            throw new IOException("ffmpeg failed: " + (msg.Length > 400 ? msg[^400..] : msg));
        }
    }
}

/// <summary>Downloads HLS (m3u8) streams: parallel segment download, AES-128 decryption, remux to MP4 with ffmpeg.</summary>
public sealed class HlsDownloader
{
    private readonly SpeedLimiter _limiter;
    public HlsDownloader(SpeedLimiter limiter) => _limiter = limiter;

    private sealed class Ctx
    {
        public required DownloadItem Item { get; init; }
        public long Received;
        public int Done;
        public readonly Dictionary<Uri, byte[]> Keys = new();
        public readonly SemaphoreSlim KeyLock = new(1, 1);
    }

    /// <summary>
    /// Returns the playlist text and the URI it was finally served from: relative segment/key/variant URIs
    /// must resolve against that (after redirects, e.g. to a CDN), not against the link we started with.
    /// </summary>
    private static async Task<(string Text, Uri BaseUri)> GetTextAsync(DownloadItem item, Uri uri, CancellationToken ct)
    {
        using var req = Http.CreateRequest(item, uri.ToString());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Http.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpStatusException(resp.StatusCode);
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return (text, resp.RequestMessage?.RequestUri ?? uri);
    }

    public async Task DownloadAsync(DownloadItem item, CancellationToken ct)
    {
        Directory.CreateDirectory(item.SaveDir);
        var workDir = item.FullPath + ".tgparts";
        Directory.CreateDirectory(workDir);

        var masterUri = new Uri(item.Url);
        var (text, masterBase) = await GetTextAsync(item, masterUri, ct).ConfigureAwait(false);
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("The link is not a valid HLS playlist.");

        Uri videoUri = masterBase;
        Uri? audioUri = null;
        if (HlsParser.IsMaster(text))
        {
            var master = HlsParser.ParseMaster(text, masterBase);
            var best = master.Variants.OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
                       ?? throw new InvalidDataException("The playlist has no streams.");
            videoUri = best.Uri;
            if (best.AudioGroup != null)
            {
                var audio = master.Media.Where(m => m.Type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase)
                                                    && m.GroupId == best.AudioGroup && m.Uri != null)
                    .OrderByDescending(m => m.IsDefault).FirstOrDefault();
                audioUri = audio?.Uri;
            }
        }

        var video = await LoadMediaAsync(item, videoUri, ct).ConfigureAwait(false);
        HlsMediaPlaylist? audioPl = audioUri != null ? await LoadMediaAsync(item, audioUri, ct).ConfigureAwait(false) : null;

        var jobs = new List<(string File, HlsSegment Seg)>();
        if (video.Map != null) jobs.Add((Path.Combine(workDir, "v_init.seg"), video.Map));
        for (var i = 0; i < video.Segments.Count; i++) jobs.Add((Path.Combine(workDir, $"v_{i:D6}.seg"), video.Segments[i]));
        var videoCount = jobs.Count;
        if (audioPl != null)
        {
            if (audioPl.Map != null) jobs.Add((Path.Combine(workDir, "a_init.seg"), audioPl.Map));
            for (var i = 0; i < audioPl.Segments.Count; i++) jobs.Add((Path.Combine(workDir, $"a_{i:D6}.seg"), audioPl.Segments[i]));
        }

        var ctx = new Ctx { Item = item };
        item.HlsTotal = jobs.Count;
        ctx.Done = jobs.Count(j => File.Exists(j.File));
        ctx.Received = jobs.Where(j => File.Exists(j.File)).Sum(j => new FileInfo(j.File).Length);
        item.HlsDone = ctx.Done;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = Task.Run(() => ProgressLoopAsync(ctx, linked.Token), CancellationToken.None);
        try
        {
            var gate = new SemaphoreSlim(Math.Clamp(item.Connections, 1, 32));
            var tasks = jobs.Where(j => !File.Exists(j.File)).Select(async j =>
            {
                await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                try { await DownloadSegmentAsync(ctx, j.Seg, j.File, linked.Token).ConfigureAwait(false); }
                finally { gate.Release(); }
            }).ToList();

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch
            {
                linked.Cancel();
                try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
                // surface the first real error instead of a secondary cancellation
                var real = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.GetBaseException()).FirstOrDefault();
                if (real != null && !ct.IsCancellationRequested) throw real;
                throw;
            }
        }
        finally
        {
            linked.Cancel();
            try { await progress.ConfigureAwait(false); } catch { }
            item.Speed = 0;
        }

        // Merge
        var videoFiles = jobs.Take(videoCount).Select(j => j.File).ToList();
        var audioFiles = jobs.Skip(videoCount).Select(j => j.File).ToList();
        var ext = video.Map != null ? ".mp4" : ".ts";
        var vJoined = Path.Combine(workDir, "video" + ext);
        await ConcatAsync(videoFiles, vJoined, ct).ConfigureAwait(false);
        string? aJoined = null;
        if (audioFiles.Count > 0)
        {
            aJoined = Path.Combine(workDir, "audio" + (audioPl!.Map != null ? ".mp4" : ".ts"));
            await ConcatAsync(audioFiles, aJoined, ct).ConfigureAwait(false);
        }

        var ffmpeg = Ffmpeg.Find();
        var target = item.FullPath;
        if (File.Exists(target)) { item.FileName = FileUtil.UniqueName(item.SaveDir, item.FileName); target = item.FullPath; }

        if (ffmpeg != null)
        {
            var args = new List<string> { "-y", "-loglevel", "error", "-i", vJoined };
            if (aJoined != null) { args.Add("-i"); args.Add(aJoined); }
            args.AddRange(new[] { "-c", "copy" });
            if (aJoined != null) { args.AddRange(new[] { "-map", "0:v:0?", "-map", "1:a:0?" }); }
            if (target.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) args.AddRange(new[] { "-movflags", "+faststart" });
            args.Add(target);
            await Ffmpeg.RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
        }
        else
        {
            if (aJoined != null)
                throw new InvalidOperationException("This video has a separate audio track; ffmpeg is required to merge it. Install ffmpeg and press Resume.");
            // No ffmpeg: keep the raw transport stream (still playable in VLC/most players).
            item.FileName = Path.ChangeExtension(item.FileName, ext);
            target = item.FullPath;
            if (File.Exists(target)) { item.FileName = FileUtil.UniqueName(item.SaveDir, item.FileName); target = item.FullPath; }
            File.Move(vJoined, target);
        }

        try { Directory.Delete(workDir, true); } catch { }
        var len = new FileInfo(target).Length;
        item.TotalBytes = len;
        item.DownloadedBytes = len;
        item.HlsDone = item.HlsTotal;
    }

    private static async Task<HlsMediaPlaylist> LoadMediaAsync(DownloadItem item, Uri uri, CancellationToken ct)
    {
        var (text, baseUri) = await GetTextAsync(item, uri, ct).ConfigureAwait(false);
        var pl = HlsParser.ParseMedia(text, baseUri);
        if (pl.UnsupportedEncryption) throw new NotSupportedException("This stream uses an encryption method (DRM) that is not supported.");
        if (pl.Segments.Count == 0) throw new InvalidDataException("The playlist has no segments.");
        if (!pl.HasEndList) throw new NotSupportedException("Live streams are not supported.");
        return pl;
    }

    private async Task DownloadSegmentAsync(Ctx ctx, HlsSegment seg, string file, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var data = await FetchAsync(ctx, seg, ct).ConfigureAwait(false);
                if (seg.Key != null) data = await DecryptAsync(ctx, seg, data, ct).ConfigureAwait(false);
                var tmp = file + ".tmp";
                await File.WriteAllBytesAsync(tmp, data, ct).ConfigureAwait(false);
                File.Move(tmp, file, true);
                Interlocked.Increment(ref ctx.Done);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or OperationCanceledException
                                           or HttpStatusException { IsTransient: true })
            {
                if (++attempt > 5) throw;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 1 << (attempt - 1))), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<byte[]> FetchAsync(Ctx ctx, HlsSegment seg, CancellationToken ct)
    {
        long? to = seg.ByteLength.HasValue ? seg.ByteOffset!.Value + seg.ByteLength.Value - 1 : null;
        using var req = Http.CreateRequest(ctx.Item, seg.Uri.ToString(), seg.ByteLength.HasValue ? seg.ByteOffset : null, to);
        using var hcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hcts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hcts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpStatusException(resp.StatusCode);
        if (seg.ByteLength.HasValue)
        {
            // #EXT-X-BYTERANGE: a server that ignores Range answers 200 with the whole file, and every
            // "segment" would then be a full copy, producing a garbage merge.
            if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                (resp.Content.Headers.ContentRange?.From is long from && from != seg.ByteOffset))
                throw new NotSupportedException("The server does not honour the byte ranges this playlist requires.");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[64 * 1024];
        long counted = 0;
        try
        {
            while (true)
            {
                using var rcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                rcts.CancelAfter(TimeSpan.FromSeconds(30));
                int n;
                try { n = await stream.ReadAsync(buf, rcts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Segment stalled"); }
                if (n == 0) break;
                await _limiter.WaitAsync(n, ct).ConfigureAwait(false);
                await ctx.Item.Limiter.WaitAsync(n, ct).ConfigureAwait(false);
                ms.Write(buf, 0, n);
                counted += n;
                Interlocked.Add(ref ctx.Received, n);
            }
        }
        catch
        {
            Interlocked.Add(ref ctx.Received, -counted); // will be re-downloaded
            throw;
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(Ctx ctx, HlsSegment seg, byte[] data, CancellationToken ct)
    {
        var key = seg.Key!;
        byte[] keyBytes;
        await ctx.KeyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ctx.Keys.TryGetValue(key.Uri, out keyBytes!))
            {
                // Bounded: the client itself has no timeout, and every segment waits on KeyLock behind this call.
                using var kcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                kcts.CancelAfter(TimeSpan.FromSeconds(30));
                using var req = Http.CreateRequest(ctx.Item, key.Uri.ToString());
                try
                {
                    using var resp = await Http.Client.SendAsync(req, kcts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) throw new HttpStatusException(resp.StatusCode);
                    keyBytes = await resp.Content.ReadAsByteArrayAsync(kcts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("Timed out fetching the decryption key"); // retried by the caller
                }
                if (keyBytes.Length != 16) throw new InvalidDataException("Unexpected AES key length");
                ctx.Keys[key.Uri] = keyBytes;
            }
        }
        finally { ctx.KeyLock.Release(); }

        var iv = key.Iv;
        if (iv == null)
        {
            iv = new byte[16];
            var s = seg.Sequence;
            for (var i = 15; i >= 8; i--) { iv[i] = (byte)(s & 0xFF); s >>= 8; }
        }

        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }

    private static async Task ConcatAsync(List<string> files, string output, CancellationToken ct)
    {
        await using var outFs = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
        foreach (var f in files)
        {
            await using var inFs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await inFs.CopyToAsync(outFs, 1 << 20, ct).ConfigureAwait(false);
        }
    }

    private static async Task ProgressLoopAsync(Ctx ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        long last = Interlocked.Read(ref ctx.Received);
        var lastTick = Environment.TickCount64;
        double speed = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                var recv = Interlocked.Read(ref ctx.Received);
                var done = Volatile.Read(ref ctx.Done);
                var now = Environment.TickCount64;
                var dt = Math.Max(1, now - lastTick) / 1000.0;
                var inst = (recv - last) / dt;
                speed = speed <= 0 ? inst : speed * 0.6 + inst * 0.4;
                last = recv; lastTick = now;
                item.HlsDone = done;
                item.DownloadedBytes = recv;
                if (done > 0) item.TotalBytes = (long)(recv / (double)done * item.HlsTotal);
                item.Speed = speed;
                item.NotifyProgress();
            }
        }
        catch (OperationCanceledException) { }
    }
}
