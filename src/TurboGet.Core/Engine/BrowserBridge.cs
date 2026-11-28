using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TurboGet.Core.Engine;

/// <summary>
/// Tiny loopback-only HTTP API used by the browser extension.
/// Safety: bound to 127.0.0.1, requires a custom header (forces a CORS preflight for web pages, which we never grant),
/// and rejects any Origin that is not a browser extension.
/// </summary>
public sealed class BrowserBridge : IDisposable
{
    public const string HeaderName = "X-TurboGet";

    private readonly DownloadManager _manager;
    private readonly HttpListener _listener = new();
    private CancellationTokenSource? _cts;

    /// <summary>Raised when the extension asks to show the "add download" dialog instead of downloading directly.</summary>
    public event Action<AddRequest>? PromptRequested;

    /// <summary>
    /// Raised instead of adding directly when <see cref="Models.AppSettings.AskBeforeDownload"/> is on:
    /// the app shows the file-info window (start now / later / cancel) for this request.
    /// </summary>
    public event Action<AddRequest>? ConfirmRequested;

    public int Port { get; }

    public BrowserBridge(DownloadManager manager, int port)
    {
        _manager = manager;
        Port = port;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    private sealed class AddDto
    {
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("referer")] public string? Referer { get; set; }
        [JsonPropertyName("userAgent")] public string? UserAgent { get; set; }
        [JsonPropertyName("cookies")] public string? Cookies { get; set; }
        [JsonPropertyName("fileName")] public string? FileName { get; set; }
        [JsonPropertyName("quality")] public string? Quality { get; set; }
        [JsonPropertyName("prompt")] public bool Prompt { get; set; }
    }

    public bool TryStart()
    {
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException) { return false; }

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
        return true;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch when (!ct.IsCancellationRequested && _listener.IsListening)
            {
                // A single failed accept (e.g. client reset) must not kill the bridge for the rest of the session.
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx), ct);
        }
    }

    private static bool IsExtensionOrigin(string? origin) =>
        string.IsNullOrEmpty(origin) || origin.StartsWith("chrome-extension://", StringComparison.Ordinal)
        || origin.StartsWith("moz-extension://", StringComparison.Ordinal);

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            var origin = req.Headers["Origin"];
            var host = req.Headers["Host"] ?? "";
            var hostOk = host == $"127.0.0.1:{Port}" || host == $"localhost:{Port}";
            if (!hostOk || !IsExtensionOrigin(origin))
            {
                await WriteAsync(res, 403, new { ok = false, error = "forbidden" }).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrEmpty(origin))
            {
                res.Headers["Access-Control-Allow-Origin"] = origin;
                res.Headers["Access-Control-Allow-Headers"] = $"Content-Type, {HeaderName}";
                res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            }

            if (req.HttpMethod == "OPTIONS") { res.StatusCode = 204; res.Close(); return; }

            if (req.Headers[HeaderName] != "1")
            {
                await WriteAsync(res, 403, new { ok = false, error = "missing header" }).ConfigureAwait(false);
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";
            if (req.HttpMethod == "GET" && path == "/ping")
            {
                await WriteAsync(res, 200, new { ok = true, app = "TurboGet", version = "1.0" }).ConfigureAwait(false);
            }
            else if (req.HttpMethod == "POST" && path == "/add")
            {
                var body = await ReadBodyAsync(req).ConfigureAwait(false);
                if (body == null)
                {
                    await WriteAsync(res, 413, new { ok = false, error = "request too large" }).ConfigureAwait(false);
                    return;
                }
                var dto = JsonSerializer.Deserialize<AddDto>(body);
                if (dto?.Url == null)
                {
                    await WriteAsync(res, 400, new { ok = false, error = "url required" }).ConfigureAwait(false);
                    return;
                }
                var add = new AddRequest(dto.Url, dto.Referer, dto.UserAgent, dto.Cookies, dto.FileName, Quality: dto.Quality);
                if (dto.Prompt)
                {
                    PromptRequested?.Invoke(add);
                    await WriteAsync(res, 200, new { ok = true, prompted = true }).ConfigureAwait(false);
                }
                else if (_manager.Settings.AskBeforeDownload && ConfirmRequested is { } confirm
                         && _manager.FindUnfinished(add.Url, add.Quality) == null)
                {
                    // A link already in the list just resumes (AddAsync below); only new links ask first.
                    confirm(add);
                    await WriteAsync(res, 200, new { ok = true, prompted = true, name = dto.FileName }).ConfigureAwait(false);
                }
                else
                {
                    var item = await _manager.AddAsync(add).ConfigureAwait(false);
                    await WriteAsync(res, 200, new { ok = true, id = item.Id, name = item.FileName }).ConfigureAwait(false);
                }
            }
            else
            {
                await WriteAsync(res, 404, new { ok = false, error = "not found" }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            try { await WriteAsync(res, 500, new { ok = false, error = ex.Message }).ConfigureAwait(false); } catch { }
        }
    }

    // Cookies for a whole site can be a few KB; anything near this is not a legitimate add request.
    private const int MaxBodyBytes = 256 * 1024;

    /// <summary>Reads the request body, or returns null if it exceeds <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<string?> ReadBodyAsync(HttpListenerRequest req)
    {
        if (req.ContentLength64 > MaxBodyBytes) return null;
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await req.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxBodyBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task WriteAsync(HttpListenerResponse res, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        res.StatusCode = status;
        res.ContentType = "application/json";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener.Close(); } catch { }
    }
}
