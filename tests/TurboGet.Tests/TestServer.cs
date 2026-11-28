using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TurboGet.Tests;

/// <summary>Local HTTP server for tests: serves a deterministic blob with optional Range support, throttling and flakiness.</summary>
public sealed class TestServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public byte[] Blob { get; }
    public bool SupportsRange { get; set; } = true;
    public int DelayPerChunkMs { get; set; }
    /// <summary>Abort the connection after this many bytes on the first N ranged requests (simulates drops).</summary>
    public int DropAfterBytes { get; set; }
    public int DropCount { get; set; }
    public int RequestCount;
    /// <summary>Total body bytes written to clients.</summary>
    public long BytesSent;
    public readonly Dictionary<string, byte[]> Files = new();
    /// <summary>path → absolute URL to redirect to (e.g. another host).</summary>
    public readonly Dictionary<string, string> Redirects = new();
    /// <summary>Cookie header of the most recent request.</summary>
    public volatile string? LastCookie;
    private int _drops;

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public TestServer(int size)
    {
        Blob = new byte[size];
        new Random(1234).NextBytes(Blob);
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await _listener.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => HandleAsync(c));
        }
    }

    private async Task HandleAsync(HttpListenerContext c)
    {
        Interlocked.Increment(ref RequestCount);
        try
        {
            var path = c.Request.Url!.AbsolutePath;
            LastCookie = c.Request.Headers["Cookie"];
            byte[] data;
            if (Redirects.TryGetValue(path, out var target)) { c.Response.Redirect(target); c.Response.Close(); return; }
            if (path == "/file.bin") data = Blob;
            else if (path == "/redirect.bin") { c.Response.Redirect("/file.bin"); c.Response.Close(); return; }
            else if (path == "/forbidden") { c.Response.StatusCode = 403; c.Response.Close(); return; }
            else if (Files.TryGetValue(path, out var f)) data = f;
            else { c.Response.StatusCode = 404; c.Response.Close(); return; }

            long from = 0, to = data.Length - 1;
            var rangeHeader = c.Request.Headers["Range"];
            var partial = false;
            if (SupportsRange && rangeHeader != null && rangeHeader.StartsWith("bytes="))
            {
                var parts = rangeHeader[6..].Split('-');
                from = long.Parse(parts[0]);
                if (parts[1].Length > 0) to = Math.Min(long.Parse(parts[1]), data.Length - 1);
                partial = true;
            }

            c.Response.AddHeader("Accept-Ranges", SupportsRange ? "bytes" : "none");
            c.Response.ContentType = path.EndsWith(".bin") ? "application/octet-stream" : "application/octet-stream";
            if (partial)
            {
                c.Response.StatusCode = 206;
                c.Response.AddHeader("Content-Range", $"bytes {from}-{to}/{data.Length}");
            }
            var len = to - from + 1;
            c.Response.ContentLength64 = len;

            var willDrop = partial && DropAfterBytes > 0 && Interlocked.Increment(ref _drops) <= DropCount && len > DropAfterBytes;
            var sent = 0L;
            const int chunk = 32 * 1024;
            while (sent < len)
            {
                var n = (int)Math.Min(chunk, len - sent);
                await c.Response.OutputStream.WriteAsync(data.AsMemory((int)(from + sent), n));
                sent += n;
                Interlocked.Add(ref BytesSent, n);
                if (willDrop && sent >= DropAfterBytes) { c.Response.Abort(); return; }
                if (DelayPerChunkMs > 0) await Task.Delay(DelayPerChunkMs);
            }
            c.Response.Close();
        }
        catch { try { c.Response.Abort(); } catch { } }
    }

    public static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Close(); } catch { }
    }
}
