using System.Net;
using System.Net.Http.Headers;

namespace Sluice.Engine;

public sealed class ProbeResult : IDisposable
{
    public bool SupportsRanges { get; init; }
    public bool LengthKnown { get; init; }
    public long TotalLength { get; init; }
    public string? SuggestedFileName { get; init; }
    public string? ContentType { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public HttpStatusCode StatusCode { get; init; }

    /// <summary>
    /// The probe's live response. Its body is the first bytes of the file, so the engine
    /// hands it to the worker covering offset 0 rather than throwing it away and paying for
    /// a second round trip on every single download.
    /// </summary>
    public HttpResponseMessage? Response { get; init; }

    public void Dispose() => Response?.Dispose();
}

public static class RangeProbe
{
    /// <summary>
    /// One GET with "Range: bytes=0-". Tells us everything a HEAD would and still works on
    /// the many servers that reject or lie on HEAD.
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(
        HttpClient http, DownloadRequest request, CancellationToken ct)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, request.Url);
        msg.Headers.Range = new RangeHeaderValue(0, null);
        ApplyHeaders(msg, request);

        var response = await http
            .SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var code = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"Server returned {(int)code} {code} for {request.Url}");
        }

        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
        long? contentLength = response.Content.Headers.ContentLength;
        long total = -1;
        bool lengthKnown = false;

        if (partial && response.Content.Headers.ContentRange is { Length: { } len })
        {
            total = len;
            lengthKnown = true;
        }
        else if (contentLength is long cl && cl >= 0)
        {
            total = cl;
            lengthKnown = true;
        }

        bool acceptsRangesNone = response.Headers.AcceptRanges.Contains("none");
        bool supportsRanges = partial && lengthKnown && !acceptsRangesNone && total > 0;

        return new ProbeResult
        {
            SupportsRanges = supportsRanges,
            LengthKnown = lengthKnown,
            TotalLength = total,
            SuggestedFileName = FileNames.FromResponse(response, request.Url),
            ContentType = response.Content.Headers.ContentType?.MediaType,
            ETag = response.Headers.ETag?.Tag,
            LastModified = response.Content.Headers.LastModified?.ToString("R"),
            StatusCode = response.StatusCode,
            Response = response
        };
    }

    internal static void ApplyHeaders(HttpRequestMessage msg, DownloadRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.UserAgent))
            msg.Headers.TryAddWithoutValidation("User-Agent", request.UserAgent);
        if (!string.IsNullOrWhiteSpace(request.Referrer))
            msg.Headers.TryAddWithoutValidation("Referer", request.Referrer);
        if (!string.IsNullOrWhiteSpace(request.Cookies))
            msg.Headers.TryAddWithoutValidation("Cookie", request.Cookies);
        if (request.Headers is not null)
            foreach (var (k, v) in request.Headers)
                msg.Headers.TryAddWithoutValidation(k, v);
    }
}
