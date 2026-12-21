namespace Sluice.Media;

/// <summary>Fetches a URL and works out what kind of media it is.</summary>
public sealed class MediaProbe
{
    private const int MaxManifestBytes = 8 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly RequestContext? _context;

    /// <param name="context">The browser's headers, sent with every request this probe makes.</param>
    public MediaProbe(HttpClient http, RequestContext? context = null)
    {
        _http = http;
        _context = context;
    }

    public async Task<MediaManifest> ProbeAsync(
        string url, string? referrer = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (_context is not null) _context.Apply(request);
        else if (referrer is { Length: > 0 }) request.Headers.TryAddWithoutValidation("Referer", referrer);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        long? length = response.Content.Headers.ContentLength;

        // A plain media file: no manifest to parse, the engine can take it directly.
        if (!LooksLikeManifest(contentType, url) && length is > MaxManifestBytes)
        {
            return new MediaManifest
            {
                SourceUrl = url,
                Kind = ManifestKind.ProgressiveFile,
                IsMultiVariant = false,
                Variants =
                {
                    new MediaVariant { Url = url, Kind = StreamKind.Muxed, Bandwidth = length }
                }
            };
        }

        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (HlsParser.LooksLikeHls(text)) return HlsParser.Parse(text, url);
        if (DashParser.LooksLikeDash(text)) return DashParser.Parse(text, url);

        return new MediaManifest
        {
            SourceUrl = url,
            Kind = ManifestKind.ProgressiveFile,
            IsMultiVariant = false,
            Variants =
            {
                new MediaVariant { Url = url, Kind = StreamKind.Muxed, Bandwidth = length }
            }
        };
    }

    /// <summary>Resolve a variant down to the segments that actually make it up.</summary>
    public async Task<IReadOnlyList<MediaSegment>> SegmentsForAsync(
        MediaManifest manifest, MediaVariant variant, CancellationToken ct = default)
    {
        // DASH carries the segment list with the variant.
        if (variant.Segments is { Count: > 0 } carried) return carried;

        // A progressive file is one "segment".
        if (manifest.Kind == ManifestKind.ProgressiveFile)
            return new[] { new MediaSegment { Url = variant.Url } };

        // HLS: the variant URL is a media playlist that has to be fetched.
        string text;
        using (var request = new HttpRequestMessage(HttpMethod.Get, variant.Url))
        {
            _context?.Apply(request);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        var media = HlsParser.Parse(text, variant.Url);

        if (media.IsMultiVariant)
            throw new InvalidDataException(
                "Expected a media playlist but got another master playlist.");

        DrmGuard.ThrowIfProtected(media.Protection, null);
        return media.Segments;
    }

    internal static bool LooksLikeManifest(string contentType, string url)
    {
        var type = contentType.ToLowerInvariant();
        if (type.Contains("mpegurl") || type.Contains("m3u") || type.Contains("dash+xml"))
            return true;

        var path = url.Split('?')[0].ToLowerInvariant();
        return path.EndsWith(".m3u8") || path.EndsWith(".m3u") || path.EndsWith(".mpd");
    }
}
