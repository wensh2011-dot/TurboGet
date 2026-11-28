using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

/// <summary>
/// Downloads videos from YouTube and 1000+ streaming platforms.
/// Resolves direct media stream URLs via yt-dlp and accelerates them using <see cref="HttpDownloader"/>
/// (16 parallel connections + 8 MB burst range chunks, identical to IDM's multi-segment engine),
/// then muxes video + audio streams instantaneously with <c>ffmpeg -c copy</c>.
/// Falls back to yt-dlp with <c>--concurrent-fragments 16 --http-chunk-size 10M</c> for manifest streams.
/// </summary>
public sealed class YtDlpDownloader
{
    private readonly SpeedLimiter _limiter;

    public YtDlpDownloader(SpeedLimiter limiter) => _limiter = limiter;

    private sealed record ResolvedStream(string Url, string Ext, long Size, string Protocol, string? UserAgent);
    private sealed record ResolvedMedia(string? Title, List<ResolvedStream> Streams);

    private static readonly Regex VideoSiteHost = new(
        @"(^|\.)(youtube\.com|youtu\.be|music\.youtube\.com|tiktok\.com|twitter\.com|x\.com|facebook\.com|fb\.watch|instagram\.com|vimeo\.com|dailymotion\.com|dai\.ly|twitch\.tv|soundcloud\.com|v\.redd\.it|streamable\.com|bilibili\.com|rumble\.com)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool LooksLikeVideoSite(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!VideoSiteHost.IsMatch(uri.Host)) return false;
        return uri.AbsolutePath.Length > 1 || !string.IsNullOrEmpty(uri.Query);
    }

    public static string? Find()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var subPaths = new[]
        {
            Path.Combine("tools", "yt-dlp", "yt-dlp.exe"),
            Path.Combine("yt-dlp", "yt-dlp.exe"),
            Path.Combine("tools", "yt-dlp.exe"),
            "yt-dlp.exe"
        };

        foreach (var root in new[] { exeDir, AppContext.BaseDirectory })
        {
            foreach (var sub in subPaths)
            {
                var p = Path.Combine(root, sub);
                if (File.Exists(p)) return p;
            }
            var d = new DirectoryInfo(root);
            for (int i = 0; i < 6 && d != null; i++, d = d.Parent)
            {
                foreach (var sub in subPaths)
                {
                    var p = Path.Combine(d.FullName, sub);
                    if (File.Exists(p)) return p;
                }
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), "yt-dlp.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    public static async Task<string?> ProbeTitleAsync(string url, CancellationToken ct)
    {
        var ytdlp = Find();
        if (ytdlp == null) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        var psi = new ProcessStartInfo(ytdlp)
        {
            RedirectStandardOutput = true,
            // stderr is never read here; redirecting it let a long error/traceback fill the pipe and stall yt-dlp.
            RedirectStandardError = false,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-4");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(title)s");
        psi.ArgumentList.Add(url);

        using var proc = Process.Start(psi);
        if (proc == null) return null;
        try
        {
            var title = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            try { proc.Kill(true); } catch { }
            return string.IsNullOrWhiteSpace(title) ? null : FileUtil.SanitizeFileName(title.Trim());
        }
        catch
        {
            try { proc.Kill(true); } catch { }
            return null;
        }
    }

    private static string BuildFormatSelector(DownloadItem item, bool isAudio)
    {
        if (isAudio) return "ba[ext=m4a]/ba/b";
        var hasFfmpeg = Ffmpeg.Find() != null;
        var maxH = item.Quality switch
        {
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            "360p" => 360,
            _ => 0
        };
        if (!hasFfmpeg)
        {
            return maxH > 0
                ? $"b[height<={maxH}][ext=mp4]/b[height<={maxH}]/b[ext=mp4]/b"
                : "b[ext=mp4]/b";
        }
        return maxH > 0
            ? $"bv*[height<={maxH}][ext=mp4]+ba[ext=m4a]/bv*[height<={maxH}]+ba/b[height<={maxH}]/b"
            : "bv*[ext=mp4]+ba[ext=m4a]/bv*+ba/b";
    }

    private static async Task<ResolvedMedia?> ResolveStreamsAsync(string ytdlp, DownloadItem item, string fmt, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(35));

        var psi = new ProcessStartInfo(ytdlp)
        {
            RedirectStandardOutput = true,
            // stderr is never read here; redirecting it let a long error/traceback fill the pipe and stall yt-dlp.
            RedirectStandardError = false,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-4");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(fmt);
        psi.ArgumentList.Add("-J");
        psi.ArgumentList.Add(item.Url);

        using var proc = Process.Start(psi);
        if (proc == null) return null;

        try
        {
            var json = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? FileUtil.SanitizeFileName(tEl.GetString()!.Trim())
                : null;

            var streams = new List<ResolvedStream>();
            if (root.TryGetProperty("requested_formats", out var reqFmts) && reqFmts.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in reqFmts.EnumerateArray())
                {
                    var s = ParseStreamElement(f);
                    if (s != null) streams.Add(s);
                }
            }
            else
            {
                var s = ParseStreamElement(root);
                if (s != null) streams.Add(s);
            }

            return new ResolvedMedia(title, streams);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { proc.Kill(true); } catch { }
            throw;
        }
        catch
        {
            try { proc.Kill(true); } catch { }
            return null;
        }
    }

    private static ResolvedStream? ParseStreamElement(JsonElement el)
    {
        if (!el.TryGetProperty("url", out var uEl) || uEl.ValueKind != JsonValueKind.String) return null;
        var url = uEl.GetString();
        if (string.IsNullOrWhiteSpace(url)) return null;

        var ext = el.TryGetProperty("ext", out var eEl) && eEl.ValueKind == JsonValueKind.String
            ? eEl.GetString() ?? "mp4"
            : "mp4";

        // Only the exact size: HttpDownloader treats a known length as authoritative (segment plan, preallocation,
        // completion check), so "filesize_approx" truncated files that were larger than the estimate.
        // Unknown (-1) makes it probe the real length instead.
        long size = -1;
        if (el.TryGetProperty("filesize", out var fsEl) && fsEl.ValueKind == JsonValueKind.Number && fsEl.TryGetInt64(out var fs) && fs > 0)
            size = fs;

        var proto = el.TryGetProperty("protocol", out var pEl) && pEl.ValueKind == JsonValueKind.String
            ? pEl.GetString() ?? "https"
            : "https";

        string? ua = null;
        if (el.TryGetProperty("http_headers", out var hhEl) && hhEl.ValueKind == JsonValueKind.Object &&
            hhEl.TryGetProperty("User-Agent", out var uaEl) && uaEl.ValueKind == JsonValueKind.String)
        {
            ua = uaEl.GetString();
        }

        return new ResolvedStream(url, ext, size, proto, ua);
    }

    public async Task DownloadAsync(DownloadItem item, CancellationToken ct)
    {
        var ytdlp = Find() ?? throw new InvalidOperationException("أداة yt-dlp.exe غير موجودة في مجلد tools.");
        Directory.CreateDirectory(item.SaveDir);

        var isAudio = string.Equals(item.Quality, "audio", StringComparison.OrdinalIgnoreCase);
        var desiredExt = isAudio ? ".mp3" : ".mp4";
        var fmt = BuildFormatSelector(item, isAudio);

        item.SupportsResume = true;
        if (item.Connections < 16) item.Connections = 16;

        // Step 1: Resolve direct stream URLs in a single fast call
        var resolved = await ResolveStreamsAsync(ytdlp, item, fmt, ct).ConfigureAwait(false);

        var baseName = Path.GetFileNameWithoutExtension(item.FileName);
        if ((string.IsNullOrWhiteSpace(baseName) || baseName.Equals("watch", StringComparison.OrdinalIgnoreCase) || baseName.Equals("Video", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(resolved?.Title))
        {
            baseName = resolved.Title;
        }
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "Video";
        var desiredName = FileUtil.SanitizeFileName(baseName) + desiredExt;
        // Only re-check uniqueness when the name actually changed (the original name was already reserved by AddAsync).
        // Otherwise an existing "Title.mp4" made yt-dlp report "already downloaded" and the item pointed at the old file.
        if (!string.Equals(desiredName, item.FileName, StringComparison.OrdinalIgnoreCase))
            desiredName = FileUtil.UniqueName(item.SaveDir, desiredName);
        item.FileName = desiredName;

        // Step 2: If all resolved streams are direct HTTP(S) range streams (e.g. YouTube googlevideo.com),
        // download them using our 16-connection multi-segment HttpDownloader with 8 MB burst chunks!
        if (resolved != null && resolved.Streams.Count > 0 &&
            resolved.Streams.All(s => s.Protocol.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                                      s.Protocol.Equals("http", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                await DownloadWithMultiSegmentEngineAsync(item, resolved.Streams, isAudio, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // If direct stream download or muxing fails for any reason, fall through to yt-dlp fallback
            }
        }

        // Step 3: Fallback to yt-dlp with 16 concurrent fragments & 10M HTTP chunking
        await DownloadWithYtDlpFallbackAsync(ytdlp, item, fmt, isAudio, ct).ConfigureAwait(false);
        CleanupStreamParts(item); // parts from an earlier direct-stream attempt are not needed any more
    }

    private async Task DownloadWithMultiSegmentEngineAsync(
        DownloadItem item,
        List<ResolvedStream> streams,
        bool isAudio,
        CancellationToken ct)
    {
        var httpDownloader = new HttpDownloader(_limiter);
        var grandTotal = streams.All(s => s.Size > 0) ? streams.Sum(s => s.Size) : -1;
        if (grandTotal > 0)
        {
            item.TotalBytes = grandTotal;
            item.YtDlpPercent = -1; // Use exact byte-based progress from HttpDownloader
        }

        var tempFiles = new List<string>();
        long completedOffset = 0;

        try
        {
            for (int i = 0; i < streams.Count; i++)
            {
                var s = streams[i];
                // Keyed by item id: two items resolving to the same title must not share (and delete) each other's parts.
                var partPath = Path.Combine(item.SaveDir, $".{item.Id:N}.s{i}.{s.Ext}");
                tempFiles.Add(partPath);

                // A stream finished in an earlier run (the part is only moved into place once complete): reuse it.
                if (File.Exists(partPath) && (s.Size <= 0 || new FileInfo(partPath).Length == s.Size))
                {
                    completedOffset += new FileInfo(partPath).Length;
                    continue;
                }

                // The stream that was in progress when the download was paused: the stream URL is fresh
                // (they expire), but the byte layout of the same format is the same, so the saved segments
                // stay valid. A size mismatch is caught by HttpDownloader and restarts that stream cleanly.
                var resume = item.YtStreamIndex == i && item.YtStreamExt == s.Ext && item.YtStreamTotal > 0
                             && (s.Size <= 0 || s.Size == item.YtStreamTotal)
                             && item.Segments.Count > 0 && File.Exists(partPath + ".tgpart");

                item.YtStreamIndex = i;
                item.YtStreamExt = s.Ext;
                if (!resume) item.YtStreamTotal = s.Size;

                var bytes = await httpDownloader.DownloadSubStreamAsync(
                    item,
                    s.Url,
                    partPath,
                    resume ? item.YtStreamTotal : s.Size,
                    completedOffset,
                    grandTotal,
                    s.UserAgent,
                    ct,
                    resumeSegments: resume ? item.Segments : null,
                    onLengthKnown: len => item.YtStreamTotal = len).ConfigureAwait(false);

                completedOffset += bytes;
            }

            // Merge or finalize
            var finalPath = item.FullPath;
            if (File.Exists(finalPath))
            {
                item.FileName = FileUtil.UniqueName(item.SaveDir, item.FileName);
                finalPath = item.FullPath;
            }

            // ffmpeg writes to a temp name (same extension, so it picks the right container) and the result is
            // moved into place only on success: a failed/cancelled run must not leave a broken "name.mp4" behind.
            var mergeOut = Path.Combine(item.SaveDir, $".{item.Id:N}.out{Path.GetExtension(finalPath)}");
            tempFiles.Add(mergeOut);

            var ffmpeg = Ffmpeg.Find();
            if (isAudio)
            {
                if (ffmpeg != null)
                {
                    await RunFfmpegAsync(ffmpeg, new[] { "-y", "-i", tempFiles[0], "-vn", "-acodec", "libmp3lame", "-q:a", "2", mergeOut }, ct).ConfigureAwait(false);
                    File.Move(mergeOut, finalPath, false);
                }
                else
                {
                    // Different extension → its own uniqueness check, never overwrite a user's existing file.
                    item.FileName = FileUtil.UniqueName(item.SaveDir, Path.ChangeExtension(item.FileName, "." + streams[0].Ext));
                    File.Move(tempFiles[0], item.FullPath, false);
                }
            }
            else if (streams.Count == 1)
            {
                File.Move(tempFiles[0], finalPath, false);
            }
            else
            {
                if (ffmpeg == null)
                    throw new InvalidOperationException("أداة ffmpeg مطلوبة لدمج الصوت والفيديو بجودة عالية.");

                await RunFfmpegAsync(ffmpeg, new[]
                {
                    "-y",
                    "-i", tempFiles[0],
                    "-i", tempFiles[1],
                    "-c", "copy",
                    "-movflags", "+faststart",
                    mergeOut
                }, ct).ConfigureAwait(false);
                File.Move(mergeOut, finalPath, false);
            }

            if (File.Exists(item.FullPath))
            {
                var finalLen = new FileInfo(item.FullPath).Length;
                item.TotalBytes = finalLen;
                item.DownloadedBytes = finalLen;
                item.YtDlpPercent = 100;
                item.NotifyProgress();
            }
        }
        finally
        {
            item.Speed = 0;
            // On pause/cancel keep the parts so the next run resumes; on success or real failure
            // (which falls back to yt-dlp) they are no longer useful.
            if (!ct.IsCancellationRequested) CleanupStreamParts(item);
        }
    }

    /// <summary>Deletes this item's hidden per-stream part files and forgets the stream resume state.</summary>
    public static void CleanupStreamParts(DownloadItem item)
    {
        item.YtStreamIndex = -1;
        item.YtStreamExt = null;
        item.YtStreamTotal = -1;
        try
        {
            if (!Directory.Exists(item.SaveDir)) return;
            foreach (var f in Directory.EnumerateFiles(item.SaveDir, $".{item.Id:N}.*"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    private static async Task RunFfmpegAsync(string ffmpegPath, string[] args, CancellationToken ct)
    {
        // Output is NOT redirected: nothing would read the pipes, and once ffmpeg's progress output filled
        // the ~4 KB pipe buffer it blocked forever (long MP3 conversions hung at 100%).
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-nostdin", "-nostats", "-loglevel", "error" }) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new IOException("تعذر تشغيل ffmpeg");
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
            throw new IOException($"فشل دمج الفيديو عبر ffmpeg (رمز {proc.ExitCode})");
    }

    private async Task DownloadWithYtDlpFallbackAsync(string ytdlp, DownloadItem item, string fmt, bool isAudio, CancellationToken ct)
    {
        // '%' is yt-dlp template syntax: a title containing "%(" would otherwise be expanded.
        var outTemplate = Path.Combine(item.SaveDir, Path.GetFileNameWithoutExtension(item.FileName).Replace("%", "%%") + ".%(ext)s");

        var psi = new ProcessStartInfo(ytdlp)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("-4");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--continue");
        psi.ArgumentList.Add("--no-mtime");
        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        psi.ArgumentList.Add("--concurrent-fragments");
        psi.ArgumentList.Add("16");
        psi.ArgumentList.Add("--http-chunk-size");
        psi.ArgumentList.Add("10M");
        psi.ArgumentList.Add("--buffer-size");
        psi.ArgumentList.Add("64K");
        psi.ArgumentList.Add("--progress-template");
        psi.ArgumentList.Add("download:TG|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress._percent_str)s");

        var ffmpeg = Ffmpeg.Find();
        if (ffmpeg != null)
        {
            psi.ArgumentList.Add("--ffmpeg-location");
            psi.ArgumentList.Add(Path.GetDirectoryName(ffmpeg)!);
        }

        var rate = _limiter.BytesPerSecond;
        var own = item.Limiter.BytesPerSecond;
        if (own > 0 && (rate <= 0 || own < rate)) rate = own;
        if (rate > 0)
        {
            psi.ArgumentList.Add("--limit-rate");
            psi.ArgumentList.Add($"{Math.Max(1, rate / 1024)}K");
        }

        if (isAudio)
        {
            psi.ArgumentList.Add("-x");
            psi.ArgumentList.Add("--audio-format");
            psi.ArgumentList.Add("mp3");
            psi.ArgumentList.Add("--audio-quality");
            psi.ArgumentList.Add("0");
        }
        else
        {
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(fmt);
            psi.ArgumentList.Add("--merge-output-format");
            psi.ArgumentList.Add("mp4");
        }

        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outTemplate);
        psi.ArgumentList.Add(item.Url);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("تعذر تشغيل yt-dlp");
        var err = new StringBuilder();

        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            ParseProgressLine(item, e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            ParseProgressLine(item, e.Data);
            err.AppendLine(e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            throw;
        }
        finally
        {
            item.Speed = 0;
        }

        if (proc.ExitCode != 0)
        {
            var msg = err.ToString().Trim();
            if (msg.Length > 350) msg = msg[^350..];
            throw new IOException(string.IsNullOrEmpty(msg) ? $"فشل تحميل الفيديو (رمز {proc.ExitCode})" : msg);
        }

        if (!File.Exists(item.FullPath))
        {
            var stem = Path.GetFileNameWithoutExtension(item.FileName);
            var match = Directory.GetFiles(item.SaveDir, stem + ".*")
                .FirstOrDefault(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                                     !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase));
            if (match != null) item.FileName = Path.GetFileName(match);
        }

        if (File.Exists(item.FullPath))
        {
            var len = new FileInfo(item.FullPath).Length;
            item.TotalBytes = len;
            item.DownloadedBytes = len;
            item.YtDlpPercent = 100;
        }
    }

    private static void ParseProgressLine(DownloadItem item, string line)
    {
        var idx = line.IndexOf("TG|", StringComparison.Ordinal);
        if (idx < 0) return;
        var parts = line[(idx + 3)..].Split('|');
        if (parts.Length < 5) return;

        if (long.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var dl) && dl >= 0)
            item.DownloadedBytes = dl;

        if (long.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var tot) && tot > 0)
            item.TotalBytes = tot;
        else if (long.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var est) && est > 0)
            item.TotalBytes = est;

        if (double.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var spd) && spd >= 0)
            item.Speed = spd;

        var pctRaw = parts[4].Replace("%", "").Trim();
        if (double.TryParse(pctRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var pct))
            item.YtDlpPercent = pct;

        item.NotifyProgress();
    }
}
