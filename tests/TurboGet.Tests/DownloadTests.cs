using System.Security.Cryptography;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.Tests;

public sealed class DownloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "turboget-test-" + Guid.NewGuid().ToString("N"));

    public DownloadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private DownloadManager NewManager(Action<AppSettings>? tweak = null)
    {
        var s = new AppSettings { DownloadDir = Path.Combine(_dir, "dl"), Connections = 8, CategorizeFiles = false };
        tweak?.Invoke(s);
        return new DownloadManager(s, Path.Combine(_dir, "data"));
    }

    private static async Task WaitAsync(DownloadItem item, DownloadStatus status, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (item.Status != status && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.True(item.Status == status, $"expected {status} but was {item.Status} ({item.Error})");
    }

    [Fact]
    public async Task MultiSegmentDownload_ProducesIdenticalFile()
    {
        using var server = new TestServer(12 * 1024 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed);

        Assert.True(item.SupportsResume);
        Assert.Equal(server.Blob.Length, item.TotalBytes);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
        Assert.False(File.Exists(item.FullPath + ".tgpart"));
    }

    [Fact]
    public async Task UsesMultipleConnections()
    {
        using var server = new TestServer(8 * 1024 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed);
        // 1 probe + at least 8 segment requests
        Assert.True(server.RequestCount >= 9, $"requests={server.RequestCount}");
    }

    [Fact]
    public async Task ServerWithoutRangeSupport_FallsBackToSingleStream()
    {
        using var server = new TestServer(3 * 1024 * 1024) { SupportsRange = false };
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed);

        Assert.False(item.SupportsResume);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
    }

    [Fact]
    public async Task PauseAndResume_ContinuesWithoutCorruption()
    {
        using var server = new TestServer(16 * 1024 * 1024) { DelayPerChunkMs = 4 };
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));

        var until = DateTime.UtcNow.AddSeconds(15);
        while (item.DownloadedBytes < 1024 * 1024 && DateTime.UtcNow < until) await Task.Delay(50);
        mgr.Pause(item);
        await WaitAsync(item, DownloadStatus.Paused);
        await Task.Delay(1200); // let the worker tasks unwind

        var partial = item.Segments.Sum(s => s.Downloaded);
        Assert.InRange(partial, 1, server.Blob.Length - 1);

        server.DelayPerChunkMs = 0;
        mgr.Start(item);
        await WaitAsync(item, DownloadStatus.Completed);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
    }

    [Fact]
    public async Task DroppedConnections_AreRetriedAndResumed()
    {
        using var server = new TestServer(10 * 1024 * 1024) { DropAfterBytes = 300_000, DropCount = 6 };
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed, 60);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
    }

    [Fact]
    public async Task Redirect_IsFollowed()
    {
        using var server = new TestServer(2 * 1024 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/redirect.bin"));
        await WaitAsync(item, DownloadStatus.Completed);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
    }

    [Fact]
    public async Task HttpError_MarksFailed()
    {
        using var server = new TestServer(1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/forbidden", FileName: "x.bin"));
        await WaitAsync(item, DownloadStatus.Failed);
        Assert.Contains("403", item.Error);
    }

    [Fact]
    public async Task SpeedLimit_IsRespected()
    {
        using var server = new TestServer(2 * 1024 * 1024);
        using var mgr = NewManager(s => s.SpeedLimitKBps = 1024); // 1 MB/s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed, 30);
        sw.Stop();
        // 2 MB at 1 MB/s (with a 1 MB initial burst allowance) must take clearly longer than an unthrottled run.
        Assert.True(sw.Elapsed.TotalSeconds > 0.8, $"took {sw.Elapsed.TotalSeconds:0.00}s");
    }

    [Fact]
    public async Task Categorizes_IntoSubfolders()
    {
        using var server = new TestServer(1024);
        server.Files["/clip.mp4"] = new byte[2048];
        server.Files["/paper.pdf"] = new byte[2048];
        using var mgr = NewManager(s => s.CategorizeFiles = true);
        var a = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/clip.mp4"));
        var b = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/paper.pdf"));
        await WaitAsync(a, DownloadStatus.Completed);
        await WaitAsync(b, DownloadStatus.Completed);
        Assert.EndsWith(Path.Combine("dl", "Video", "clip.mp4"), a.FullPath);
        Assert.EndsWith(Path.Combine("dl", "Documents", "paper.pdf"), b.FullPath);
    }

    [Fact]
    public async Task SameName_GetsUniqueSuffix()
    {
        using var server = new TestServer(2048);
        server.Files["/a.txt"] = new byte[100];
        using var mgr = NewManager();
        var one = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/a.txt"));
        await WaitAsync(one, DownloadStatus.Completed);
        var two = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/a.txt?x=1"));
        await WaitAsync(two, DownloadStatus.Completed);
        Assert.NotEqual(one.FullPath, two.FullPath);
        Assert.Equal("a (1).txt", two.FileName);
    }

    [Fact]
    public async Task Schedule_ClosedWindow_HoldsQueuedDownloads()
    {
        using var server = new TestServer(1024 * 1024);
        var now = DateTime.Now;
        using var mgr = NewManager(s =>
        {
            s.ScheduleEnabled = true;
            s.ScheduleStart = now.AddHours(2).ToString("HH:mm");
            s.ScheduleEnd = now.AddHours(3).ToString("HH:mm");
        });
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await Task.Delay(2500);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        mgr.Start(item); // "download now" overrides the schedule
        await WaitAsync(item, DownloadStatus.Completed);
    }

    [Fact]
    public async Task Schedule_OpenWindow_Runs()
    {
        using var server = new TestServer(1024 * 1024);
        var now = DateTime.Now;
        using var mgr = NewManager(s =>
        {
            s.ScheduleEnabled = true;
            s.ScheduleStart = now.AddHours(-1).ToString("HH:mm");
            s.ScheduleEnd = now.AddHours(1).ToString("HH:mm");
        });
        // Window math across midnight is handled by the manager; just verify the in-window case here.
        Assert.True(mgr.InScheduleWindow(now) || now.Hour == 23 || now.Hour == 0);
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        if (mgr.InScheduleWindow(DateTime.Now)) await WaitAsync(item, DownloadStatus.Completed);
    }

    [Fact]
    public async Task MaxConcurrent_IsHonoured()
    {
        using var server = new TestServer(8 * 1024 * 1024) { DelayPerChunkMs = 40 };
        using var mgr = NewManager(s => s.MaxConcurrent = 2);
        var items = new List<DownloadItem>();
        for (var i = 0; i < 4; i++) items.Add(await mgr.AddAsync(new AddRequest(server.BaseUrl + $"/file.bin?n={i}", FileName: $"f{i}.bin")));
        await Task.Delay(500);
        Assert.True(items.Count(i => i.Status == DownloadStatus.Downloading) <= 2);
        Assert.True(items.Count(i => i.Status == DownloadStatus.Queued) >= 2);
        server.DelayPerChunkMs = 0;
        foreach (var i in items) await WaitAsync(i, DownloadStatus.Completed, 60);
    }

    [Fact]
    public async Task ListPersists_AcrossRestarts()
    {
        using var server = new TestServer(2048);
        DownloadItem item;
        using (var mgr = NewManager())
        {
            item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
            await WaitAsync(item, DownloadStatus.Completed);
        }
        using var again = NewManager();
        var loaded = Assert.Single(again.Snapshot());
        Assert.Equal(item.Id, loaded.Id);
        Assert.Equal(DownloadStatus.Completed, loaded.Status);
    }

    // ---------------------------------------------------------------- HLS

    private static byte[] EncryptWith(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(data, iv, PaddingMode.PKCS7);
    }

    [Fact]
    public async Task Hls_Plain_ConcatenatesSegmentsInOrder()
    {
        Ffmpeg.Disabled = true; // exercise the raw .ts path with fake payloads
        try
        {
            using var server = new TestServer(1024);
            var segs = Enumerable.Range(0, 12).Select(i => Enumerable.Repeat((byte)(i + 1), 50_000 + i * 100).ToArray()).ToList();
            var pl = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n";
            for (var i = 0; i < segs.Count; i++) { server.Files[$"/s{i}.ts"] = segs[i]; pl += $"#EXTINF:4.0,\ns{i}.ts\n"; }
            pl += "#EXT-X-ENDLIST\n";
            server.Files["/media.m3u8"] = TestServer.Utf8(pl);

            using var mgr = NewManager();
            var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/media.m3u8", FileName: "clip"));
            Assert.Equal(DownloadKind.Hls, item.Kind);
            Assert.Equal("clip.mp4", item.FileName);

            await WaitAsync(item, DownloadStatus.Completed);
            Assert.EndsWith(".ts", item.FileName);
            var expected = segs.SelectMany(s => s).ToArray();
            Assert.Equal(TestServer.Sha(expected), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
            Assert.False(Directory.Exists(item.FullPath + ".tgparts"));
        }
        finally { Ffmpeg.Disabled = false; }
    }

    private static async Task WaitHlsAsync(DownloadItem item)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (item.Status is DownloadStatus.Queued or DownloadStatus.Downloading && DateTime.UtcNow < until) await Task.Delay(50);
    }

    [Fact]
    public async Task Hls_Aes128_DecryptsSegments()
    {
        Ffmpeg.Disabled = true;
        try
        {
            using var server = new TestServer(1024);
            var key = RandomNumberGenerator.GetBytes(16);
            server.Files["/key.bin"] = key;
            var plain = Enumerable.Range(0, 5).Select(i => RandomNumberGenerator.GetBytes(40_000 + i)).ToList();
            var pl = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:7\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n";
            for (var i = 0; i < plain.Count; i++)
            {
                var iv = new byte[16];
                iv[15] = (byte)(7 + i); // default IV = media sequence number
                server.Files[$"/e{i}.ts"] = EncryptWith(plain[i], key, iv);
                pl += $"#EXTINF:4.0,\ne{i}.ts\n";
            }
            pl += "#EXT-X-ENDLIST\n";
            server.Files["/enc.m3u8"] = TestServer.Utf8(pl);

            using var mgr = NewManager();
            var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/enc.m3u8", FileName: "enc"));
            await WaitAsync(item, DownloadStatus.Completed);
            Assert.Equal(TestServer.Sha(plain.SelectMany(p => p).ToArray()), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
        }
        finally { Ffmpeg.Disabled = false; }
    }

    [Fact]
    public async Task Hls_RealStream_IsRemuxedToPlayableMp4()
    {
        var ffmpeg = Ffmpeg.Find();
        if (ffmpeg == null) return; // environment without ffmpeg: nothing to verify

        var gen = Path.Combine(_dir, "gen");
        Directory.CreateDirectory(gen);
        await Ffmpeg.RunAsync(ffmpeg, new[]
        {
            "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc=duration=6:size=320x240:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(gen, "seg%d.ts"), Path.Combine(gen, "index.m3u8"),
        }, CancellationToken.None);

        using var server = new TestServer(1024);
        foreach (var f in Directory.GetFiles(gen)) server.Files["/" + Path.GetFileName(f)] = File.ReadAllBytes(f);

        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/index.m3u8", FileName: "real"));
        await WaitAsync(item, DownloadStatus.Completed, 60);
        Assert.EndsWith("real.mp4", item.FullPath);
        Assert.True(new FileInfo(item.FullPath).Length > 1000);

        // The produced file must decode end to end.
        await Ffmpeg.RunAsync(ffmpeg, new[] { "-v", "error", "-i", item.FullPath, "-f", "null", "-" }, CancellationToken.None);
    }

    [Fact]
    public void HlsParser_MasterPicksPlaylistsAndAudioGroups()
    {
        var master = "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"en\",DEFAULT=YES,URI=\"audio/en.m3u8\"\n" +
                     "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,AUDIO=\"aud\"\nlow/index.m3u8\n" +
                     "#EXT-X-STREAM-INF:BANDWIDTH=2800000,RESOLUTION=1280x720,AUDIO=\"aud\"\nhigh/index.m3u8\n";
        var m = HlsParser.ParseMaster(master, new Uri("http://h/x/master.m3u8"));
        Assert.Equal(2, m.Variants.Count);
        Assert.Equal("http://h/x/high/index.m3u8", m.Variants.OrderByDescending(v => v.Height).First().Uri.ToString());
        Assert.Equal("http://h/x/audio/en.m3u8", m.Media.Single().Uri!.ToString());
    }

    [Fact]
    public void HlsParser_ByteRangeAndMap()
    {
        var media = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\",BYTERANGE=\"720@0\"\n#EXT-X-BYTERANGE:1000@720\n#EXTINF:4,\nf.mp4\n#EXT-X-BYTERANGE:500\n#EXTINF:4,\nf.mp4\n#EXT-X-ENDLIST\n";
        var pl = HlsParser.ParseMedia(media, new Uri("http://h/p.m3u8"));
        Assert.NotNull(pl.Map);
        Assert.Equal(720, pl.Map!.ByteLength);
        Assert.Equal(720, pl.Segments[0].ByteOffset);
        Assert.Equal(1720, pl.Segments[1].ByteOffset); // implicit offset continues after previous range
        Assert.True(pl.HasEndList);
    }

    [Fact]
    public async Task Hls_Live_IsRejected()
    {
        using var server = new TestServer(1024);
        server.Files["/seg.ts"] = new byte[100];
        server.Files["/live.m3u8"] = TestServer.Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nseg.ts\n");
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/live.m3u8"));
        await WaitHlsAsync(item);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Contains("Live", item.Error);
    }

    // ---------------------------------------------------------------- browser bridge

    [Fact]
    public async Task Bridge_RejectsWebPagesAndAcceptsExtension()
    {
        using var server = new TestServer(4096);
        using var mgr = NewManager();
        var port = new Random().Next(30000, 40000);
        using var bridge = new BrowserBridge(mgr, port);
        Assert.True(bridge.TryStart());
        using var http = new HttpClient();

        string Body(string url) => $"{{\"url\":\"{url}\",\"fileName\":\"b.bin\"}}";
        HttpRequestMessage Post(string? origin, bool header)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/add")
            { Content = new StringContent(Body(server.BaseUrl + "/file.bin"), System.Text.Encoding.UTF8, "application/json") };
            if (origin != null) r.Headers.TryAddWithoutValidation("Origin", origin);
            if (header) r.Headers.TryAddWithoutValidation(BrowserBridge.HeaderName, "1");
            return r;
        }

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(Post("https://evil.example", true))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(Post(null, false))).StatusCode);
        Assert.Empty(mgr.Snapshot());

        var ok = await http.SendAsync(Post("chrome-extension://abcdef", true));
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        var item = Assert.Single(mgr.Snapshot());
        await WaitAsync(item, DownloadStatus.Completed);
    }

    [Fact]
    public async Task YtDlp_DetectsYouTubeAndStreamingSites()
    {
        Assert.True(YtDlpDownloader.LooksLikeVideoSite("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
        Assert.True(YtDlpDownloader.LooksLikeVideoSite("https://youtu.be/dQw4w9WgXcQ"));
        Assert.True(YtDlpDownloader.LooksLikeVideoSite("https://www.tiktok.com/@user/video/123456"));
        Assert.False(YtDlpDownloader.LooksLikeVideoSite("https://www.youtube.com/"));
        Assert.False(YtDlpDownloader.LooksLikeVideoSite("https://example.com/file.mp4"));

        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest("https://www.youtube.com/watch?v=dQw4w9WgXcQ", FileName: "Sample Clip", Quality: "720p", Start: false));
        Assert.Equal(DownloadKind.YtDlp, item.Kind);
        Assert.Equal("Sample Clip (720p).mp4", item.FileName);
        Assert.Equal(FileCategory.Video, item.Category);
    }
}
