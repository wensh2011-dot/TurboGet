using System.Net;
using System.Net.Http.Headers;
using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

public sealed class RangeNotSupportedException : Exception
{
    public RangeNotSupportedException() : base("Server does not honour Range requests") { }
}

/// <summary>The server reports a different total size than planned (estimate was wrong, or the file changed since pause).</summary>
public sealed class RemoteSizeChangedException : Exception
{
    public long ActualLength { get; }
    public RemoteSizeChangedException(long expected, long actual)
        : base($"Remote file size changed ({expected} → {actual} bytes)") => ActualLength = actual;
}

public sealed class HttpStatusException : Exception
{
    public HttpStatusCode Status { get; }
    public HttpStatusException(HttpStatusCode status) : base($"HTTP {(int)status} {status}") => Status = status;
    public bool IsTransient => Status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;
}

public sealed record ProbeResult(long Length, bool AcceptsRanges, string FileName, Uri FinalUri, string? ContentType);

public static class Http
{
    public static readonly HttpClient Client = Create();

    private static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None, // required for exact byte ranges
            MaxConnectionsPerServer = 64,
            EnableMultipleHttp2Connections = true,
            // Redirects are followed by SafeRedirectHandler: the built-in follower would forward our
            // hand-set Cookie header to whatever host the redirect points at.
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseCookies = false,
        };
        // Certificates are validated normally (no accept-everything callback): otherwise anyone on the
        // network path could swap the .exe/.msi being downloaded over "https".
        return new HttpClient(new SafeRedirectHandler(handler)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Follows redirects like the built-in handler (max 10 hops, never https → http) but drops
    /// Cookie and Authorization as soon as the host changes.
    /// </summary>
    private sealed class SafeRedirectHandler : DelegatingHandler
    {
        private const int MaxRedirects = 10;

        public SafeRedirectHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var original = request;
            var resp = await base.SendAsync(request, ct).ConfigureAwait(false);

            for (var hop = 0; hop < MaxRedirects && IsRedirect(resp.StatusCode) && resp.Headers.Location is { } location; hop++)
            {
                var current = request.RequestUri!;
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps) break;
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp) break; // same as .NET's default

                var nextReq = new HttpRequestMessage(request.Method, next)
                {
                    Version = request.Version,
                    VersionPolicy = request.VersionPolicy,
                };
                foreach (var h in request.Headers) nextReq.Headers.TryAddWithoutValidation(h.Key, h.Value);
                if (!string.Equals(current.Host, next.Host, StringComparison.OrdinalIgnoreCase))
                {
                    nextReq.Headers.Remove("Cookie");
                    nextReq.Headers.Authorization = null;
                }

                resp.Dispose();
                if (!ReferenceEquals(request, original)) request.Dispose();
                request = nextReq;
                // The final response keeps a reference to its request, so callers still see the final URI.
                resp = await base.SendAsync(request, ct).ConfigureAwait(false);
            }
            return resp;
        }

        private static bool IsRedirect(HttpStatusCode code) => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
    }

    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    public static HttpRequestMessage CreateRequest(DownloadItem item, string url, long? rangeFrom = null, long? rangeTo = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(item.UserAgent) ? DefaultUserAgent : item.UserAgent);
        if (!string.IsNullOrWhiteSpace(item.Referer)) req.Headers.TryAddWithoutValidation("Referer", item.Referer);
        if (!string.IsNullOrWhiteSpace(item.Cookies)) req.Headers.TryAddWithoutValidation("Cookie", item.Cookies);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        if (rangeFrom.HasValue)
            req.Headers.Range = new RangeHeaderValue(rangeFrom, rangeTo);
        return req;
    }

    /// <summary>Discovers size, resume support and file name using a tiny ranged GET.</summary>
    public static async Task<ProbeResult> ProbeAsync(DownloadItem item, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));

        using var req = CreateRequest(item, item.Url, 0, 0);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

        long length = -1;
        var ranges = false;

        if (resp.StatusCode == HttpStatusCode.PartialContent)
        {
            ranges = true;
            length = resp.Content.Headers.ContentRange?.Length ?? -1;
        }
        else if (resp.IsSuccessStatusCode)
        {
            length = resp.Content.Headers.ContentLength ?? -1;
            ranges = resp.Headers.AcceptRanges.Contains("bytes");
        }
        else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            length = 0;
        }
        else
        {
            throw new HttpStatusException(resp.StatusCode);
        }

        var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(item.Url);
        var name = GetFileName(resp, finalUri, item.Url);
        return new ProbeResult(length, ranges && length > 0, name, finalUri, resp.Content.Headers.ContentType?.MediaType);
    }

    private static string GetFileName(HttpResponseMessage resp, Uri finalUri, string originalUrl)
    {
        var cd = resp.Content.Headers.ContentDisposition;
        var name = cd?.FileNameStar ?? cd?.FileName;
        if (!string.IsNullOrWhiteSpace(name))
            name = name.Trim('"');
        if (string.IsNullOrWhiteSpace(name))
        {
            name = FileUtil.FileNameFromUrl(originalUrl);
            if (string.IsNullOrEmpty(Path.GetExtension(name)))
            {
                var fromFinal = FileUtil.FileNameFromUrl(finalUri.ToString());
                if (!string.IsNullOrEmpty(Path.GetExtension(fromFinal))) name = fromFinal;
            }
        }
        if (string.IsNullOrEmpty(Path.GetExtension(name)))
        {
            var ext = FileUtil.ExtensionForMime(resp.Content.Headers.ContentType?.MediaType);
            if (ext != null) name += ext;
        }
        return FileUtil.SanitizeFileName(name);
    }
}
