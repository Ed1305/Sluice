namespace Sluice.Media;

/// <summary>
/// The browser's side of a stream request: what the page's player sent when it fetched the
/// manifest. Many video hosts answer 403 or 404 to a request that does not look like it came
/// from their player (wrong Referer or Origin, no cookies, a non-browser User-Agent), so
/// every manifest, playlist, segment and key request is sent with the same headers.
///
/// Credentials stay with the host they belong to: cookies and Authorization-style headers go
/// only to the host the manifest came from, never to a CDN or key server on another host.
/// </summary>
public sealed class RequestContext
{
    /// <summary>Page or frame the player ran in. Sent as Referer on every request.</summary>
    public string? Referrer { get; init; }

    /// <summary>The Origin the player sent. Derived from <see cref="Referrer"/> when absent.</summary>
    public string? Origin { get; init; }

    public string? UserAgent { get; init; }

    /// <summary>Cookie header, sent only to <see cref="CredentialHost"/>.</summary>
    public string? Cookies { get; init; }

    /// <summary>Other headers the player sent (Accept, Authorization, X-..., Sec-Fetch-...).</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>The manifest's host: the only host that receives cookies and credentials.</summary>
    public string? CredentialHost { get; init; }

    /// <summary>
    /// Headers that are never copied: the transport's own (HttpClient sets them), ones that
    /// would change what comes back (Range, If-*, Accept-Encoding: the parsers need plain
    /// text), and ones carried separately above.
    /// </summary>
    private static readonly HashSet<string> NeverCopied = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "connection", "keep-alive", "content-length", "content-type", "transfer-encoding",
        "te", "trailer", "upgrade", "expect", "proxy-authorization", "proxy-connection",
        "accept-encoding", "range", "if-range", "if-match", "if-none-match",
        "if-modified-since", "if-unmodified-since", "cookie", "referer", "origin", "user-agent",
        "cache-control", "pragma", "priority"
    };

    /// <summary>True for headers that only the credential host may receive.</summary>
    public static bool IsCredential(string name) =>
        name.Equals("authorization", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("x-", StringComparison.OrdinalIgnoreCase);

    public static bool IsCopyable(string name) =>
        !string.IsNullOrWhiteSpace(name) && !NeverCopied.Contains(name) &&
        !name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith(":", StringComparison.Ordinal);

    /// <summary>Build the context for a stream from what the browser handed over.</summary>
    public static RequestContext ForStream(
        string manifestUrl,
        string? referrer,
        string? userAgent = null,
        string? cookies = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        string? origin = null;
        var copied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                if (value is null || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) continue;
                if (name.Equals("origin", StringComparison.OrdinalIgnoreCase)) origin = value;
                else if (name.Equals("referer", StringComparison.OrdinalIgnoreCase)) referrer ??= value;
                else if (name.Equals("user-agent", StringComparison.OrdinalIgnoreCase)) userAgent ??= value;
                else if (IsCopyable(name)) copied[name] = value;
            }
        }

        return new RequestContext
        {
            Referrer = string.IsNullOrWhiteSpace(referrer) ? null : referrer,
            Origin = string.IsNullOrWhiteSpace(origin) || origin == "null" ? null : origin,
            UserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent,
            Cookies = string.IsNullOrWhiteSpace(cookies) ? null : cookies,
            Headers = copied.Count > 0 ? copied : null,
            CredentialHost = Uri.TryCreate(manifestUrl, UriKind.Absolute, out var u) ? u.Host : null
        };
    }

    /// <summary>A request for <paramref name="url"/> carrying this context.</summary>
    public HttpRequestMessage NewRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        Apply(request);
        return request;
    }

    public void Apply(HttpRequestMessage request)
    {
        var target = request.RequestUri;
        bool trusted = target is not null && CredentialHost is { Length: > 0 } host &&
            string.Equals(target.Host, host, StringComparison.OrdinalIgnoreCase);

        if (UserAgent is { Length: > 0 } ua)
        {
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", ua);
        }
        if (Referrer is { Length: > 0 } referrer)
            request.Headers.TryAddWithoutValidation("Referer", referrer);

        // A player's fetch to another site carries Origin, and hosts that check where they are
        // embedded look at it. Same-origin requests carry none, as in the browser.
        string? origin = Origin ?? OriginOf(Referrer);
        if (origin is not null && target is not null &&
            !string.Equals(origin, OriginOf(target.ToString()), StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation("Origin", origin);

        if (trusted && Cookies is { Length: > 0 } cookies)
            request.Headers.TryAddWithoutValidation("Cookie", cookies);

        if (Headers is not null)
        {
            foreach (var (name, value) in Headers)
            {
                if (!IsCopyable(name)) continue;
                if (IsCredential(name) && !trusted) continue;
                request.Headers.Remove(name);
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
    }

    internal static string? OriginOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return null;
        return u.GetLeftPart(UriPartial.Authority);
    }
}
