using System.Net;
using System.Net.Sockets;
using System.Text;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.Tests;

/// <summary>Regression tests for bugs fixed in the full-project review.</summary>
public sealed class RegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "turboget-reg-" + Guid.NewGuid().ToString("N"));

    public RegressionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private DownloadManager NewManager(Action<AppSettings>? tweak = null)
    {
        var s = new AppSettings { DownloadDir = Path.Combine(_dir, "dl"), Connections = 4, CategorizeFiles = false };
        tweak?.Invoke(s);
        return new DownloadManager(s, Path.Combine(_dir, "data"));
    }

    private static async Task WaitAsync(DownloadItem item, DownloadStatus status, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (item.Status != status && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.True(item.Status == status, $"expected {status} but was {item.Status} ({item.Error})");
    }

    // ------------------------------------------------------------------ file names

    [Fact]
    public void SanitizeFileName_LongTextAfterDot_DoesNotThrow()
    {
        var name = "release-1." + new string('x', 250);
        var clean = FileUtil.SanitizeFileName(name);
        Assert.True(clean.Length <= 180);
        Assert.False(clean.EndsWith('.') || clean.EndsWith(' '));
    }

    [Theory]
    [InlineData("nul")]
    [InlineData("AUX.txt")]
    [InlineData("con.tar.gz")]
    [InlineData("COM1")]
    public void SanitizeFileName_ReservedDeviceNames_AreEscaped(string name)
    {
        Assert.StartsWith("_", FileUtil.SanitizeFileName(name));
    }

    [Fact]
    public void SanitizeFileName_NormalNames_AreUnchanged()
    {
        Assert.Equal("console.log", FileUtil.SanitizeFileName("console.log"));
        Assert.Equal("video.mp4", FileUtil.SanitizeFileName("video.mp4"));
    }

    // ------------------------------------------------------------------ schedule

    [Theory]
    [InlineData("02:30", true)]
    [InlineData("2:30", true)]
    [InlineData("23:59", true)]
    [InlineData("2", false)]        // TimeSpan.TryParse read this as 2 days
    [InlineData("1.02:00", false)]
    [InlineData("-01:00", false)]
    [InlineData("24:00", false)]
    public void TryParseClock_AcceptsOnlyTimesOfDay(string text, bool ok)
    {
        Assert.Equal(ok, AppSettings.TryParseClock(text, out var t));
        if (ok) Assert.True(t < TimeSpan.FromDays(1));
    }

    [Fact]
    public void ScheduleWindow_SameStartAndEnd_MeansAllDay()
    {
        using var mgr = NewManager(s => { s.ScheduleEnabled = true; s.ScheduleStart = "00:00"; s.ScheduleEnd = "00:00"; });
        Assert.True(mgr.InScheduleWindow(DateTime.Today.AddHours(13)));
    }

    [Fact]
    public void ScheduleWindow_AcrossMidnight()
    {
        using var mgr = NewManager(s => { s.ScheduleEnabled = true; s.ScheduleStart = "23:00"; s.ScheduleEnd = "02:00"; });
        Assert.True(mgr.InScheduleWindow(DateTime.Today.AddHours(23.5)));
        Assert.True(mgr.InScheduleWindow(DateTime.Today.AddHours(1)));
        Assert.False(mgr.InScheduleWindow(DateTime.Today.AddHours(12)));
    }

    // ------------------------------------------------------------------ manager

    [Fact]
    public async Task RemoveWithFile_DeletesCompletedFile()
    {
        using var server = new TestServer(512 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin"));
        await WaitAsync(item, DownloadStatus.Completed);
        Assert.True(File.Exists(item.FullPath));

        await mgr.RemoveAsync(item, deleteFile: true);
        Assert.False(File.Exists(item.FullPath));
    }

    [Fact]
    public async Task ScheduledItem_StaysQueuedAcrossRestart()
    {
        using var server = new TestServer(64 * 1024);
        var when = DateTime.Now.AddHours(5);
        using (var mgr = NewManager())
        {
            var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin", ScheduledAt: when));
            Assert.Equal(DownloadStatus.Queued, item.Status);
        }

        using var reloaded = NewManager();
        var again = Assert.Single(reloaded.Snapshot());
        Assert.Equal(DownloadStatus.Queued, again.Status);
        Assert.Equal(when, again.ScheduledAt!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task CorruptList_IsKeptAsideNotOverwritten()
    {
        var dataDir = Path.Combine(_dir, "data");
        Directory.CreateDirectory(dataDir);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "downloads.json"), "{ not json");

        using var mgr = NewManager();
        Assert.Empty(mgr.Snapshot());
        Assert.Single(Directory.GetFiles(dataDir, "downloads.json.corrupt-*"));
    }

    [Fact]
    public async Task SameLinkAddedTwiceAtOnce_CreatesOneDownload()
    {
        // What the browser did: two /add requests for the same link within a millisecond.
        using var server = new TestServer(256 * 1024);
        using var mgr = NewManager();
        var req = new AddRequest(server.BaseUrl + "/file.bin", FileName: "setup.zip");

        var results = await Task.WhenAll(mgr.AddAsync(req), mgr.AddAsync(req), mgr.AddAsync(req));

        Assert.Single(mgr.Snapshot());
        Assert.All(results, r => Assert.Same(results[0], r));
        await WaitAsync(results[0], DownloadStatus.Completed);
        Assert.False(File.Exists(Path.Combine(results[0].SaveDir, "setup (1).zip")));
    }

    [Fact]
    public async Task RememberedCategoryFolder_AndChosenCategory_AreUsed()
    {
        using var server = new TestServer(64 * 1024);
        var videoDir = Path.Combine(_dir, "my-videos");
        using var mgr = NewManager(s => s.CategoryDirs["Video"] = videoDir);

        // A .bin file the user filed under "Video" in the file-info window.
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin", FileName: "clip.bin",
            Category: FileCategory.Video, Description: "  match  "));
        Assert.Equal(videoDir, item.SaveDir);
        Assert.Equal("match", item.Description);
        await WaitAsync(item, DownloadStatus.Completed);
        Assert.Equal(FileCategory.Video, item.Category); // not re-detected as "Other" from the name
        Assert.True(File.Exists(Path.Combine(videoDir, "clip.bin")));
    }

    [Fact]
    public async Task PerDownloadSpeedLimit_SlowsOnlyThatDownload()
    {
        using var server = new TestServer(600 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin", Start: false));
        item.SpeedLimitKBps = 200; // 600 KB at 200 KB/s (1 s burst allowed) takes about 2 s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        mgr.Start(item);
        await WaitAsync(item, DownloadStatus.Completed);
        Assert.True(sw.Elapsed > TimeSpan.FromSeconds(1.5), $"finished in {sw.Elapsed.TotalSeconds:0.00}s despite the limit");
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(item.FullPath)));
    }

    [Fact]
    public async Task StartNow_OverridesItemSchedule()
    {
        using var server = new TestServer(256 * 1024);
        using var mgr = NewManager();
        var item = await mgr.AddAsync(new AddRequest(server.BaseUrl + "/file.bin", ScheduledAt: DateTime.Now.AddHours(5)));
        mgr.Start(item);
        await WaitAsync(item, DownloadStatus.Completed);
    }

    [Fact]
    public async Task SubStream_PausedThenResumed_ContinuesFromSavedSegments()
    {
        // What YtDlpDownloader does for a paused YouTube stream: second run gets the saved segments back.
        using var server = new TestServer(4 * 1024 * 1024) { DelayPerChunkMs = 4 };
        var url = server.BaseUrl + "/file.bin";
        var len = (long)server.Blob.Length;
        var dl = new HttpDownloader(new SpeedLimiter());
        var parent = new DownloadItem { Url = url, SaveDir = _dir, Connections = 4 };
        var dest = Path.Combine(_dir, ".item.s0.bin");

        using (var cts = new CancellationTokenSource())
        {
            var first = dl.DownloadSubStreamAsync(parent, url, dest, len, 0, len, null, cts.Token);
            var until = DateTime.UtcNow.AddSeconds(15);
            while (parent.Segments.Sum(s => s.Downloaded) < 1024 * 1024 && DateTime.UtcNow < until) await Task.Delay(50);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }

        var saved = parent.Segments;
        var done = saved.Sum(s => s.Downloaded);
        Assert.InRange(done, 1, len - 1);
        Assert.True(File.Exists(dest + ".tgpart"));

        server.DelayPerChunkMs = 0;
        var sentBefore = Interlocked.Read(ref server.BytesSent);
        var bytes = await dl.DownloadSubStreamAsync(parent, url, dest, len, 0, len, null, CancellationToken.None,
            resumeSegments: saved);

        Assert.Equal(len, bytes);
        Assert.Equal(TestServer.Sha(server.Blob), TestServer.Sha(File.ReadAllBytes(dest)));
        var resent = Interlocked.Read(ref server.BytesSent) - sentBefore;
        Assert.True(resent < len - done / 2, $"resent {resent} of {len} although {done} were already saved");
    }

    // ------------------------------------------------------------------ http

    [Fact]
    public async Task Redirect_SameHost_KeepsCookie()
    {
        using var server = new TestServer(1024);
        var item = new DownloadItem { Url = server.BaseUrl + "/redirect.bin", Cookies = "sid=secret" };
        using var req = Http.CreateRequest(item, item.Url);
        using var resp = await Http.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("sid=secret", server.LastCookie);
    }

    [Fact]
    public async Task Redirect_ToOtherHost_DropsCookie()
    {
        using var other = new HeaderCaptureServer();
        using var server = new TestServer(1024);
        // "localhost" vs "127.0.0.1": a different host as far as cookies are concerned.
        server.Redirects["/away"] = $"http://localhost:{other.Port}/file";

        var item = new DownloadItem { Url = server.BaseUrl + "/away", Cookies = "sid=secret" };
        using var req = Http.CreateRequest(item, item.Url);
        using var resp = await Http.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var headers = await other.Received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain("cookie:", headers.ToLowerInvariant());
        Assert.Contains("sid=secret", server.LastCookie); // the original host did get it
    }

    /// <summary>Minimal one-shot HTTP server (IPv4+IPv6) that records the raw request headers.</summary>
    private sealed class HeaderCaptureServer : IDisposable
    {
        private readonly TcpListener _listener;
        public int Port { get; }
        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeaderCaptureServer()
        {
            _listener = new TcpListener(IPAddress.IPv6Any, 0);
            _listener.Server.DualMode = true;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var sb = new StringBuilder();
                var buf = new byte[4096];
                while (!sb.ToString().Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buf);
                    if (n == 0) break;
                    sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                var body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                await stream.WriteAsync(body);
                Received.TrySetResult(sb.ToString());
            }
            catch (Exception ex) { Received.TrySetException(ex); }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
        }
    }
}
