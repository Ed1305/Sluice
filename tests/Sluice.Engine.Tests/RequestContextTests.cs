using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Sluice.Ipc;
using Sluice.Media;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

/// <summary>
/// Streams on hosts that only answer their own player. Garden's first real try of the
/// "Download this video" button got "404 (Not Found)" on the playlist: the app asked for it
/// without the Referer, Origin, cookies and User-Agent the browser's player had sent.
/// </summary>
public static class RequestContextTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("browser headers on streams");
        await RunAsync("a picky host answers 404 without the player's headers", PickyHostRefusesBareRequest);
        await RunAsync("playlist, segments and key all go with the player's headers", WholeStreamWithContext);
        await RunAsync("cookies and auth go only to the manifest's host", CredentialsStayOnTheirHost);
        await RunAsync("Origin follows the browser's same-origin rule", OriginOnlyCrossOrigin);
        await RunAsync("transport headers from the browser are not replayed", TransportHeadersDropped);
        await RunAsync("the wire contract checks header names and values", ContractValidatesHeaders);
    }

    private const string Page = "https://player.example/embed/42";
    private const string PageOrigin = "https://player.example";
    private const string Ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/143.0 Safari/537.36";
    private const string Master = "https://cdn.example/hls/abc/playlist.m3u8";

    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(16);

    /// <summary>
    /// A CDN that serves only requests that look like its player's: right Referer and
    /// Origin, a browser User-Agent and, on its own host, the session cookie. Segments live
    /// on a second host, as they usually do.
    /// </summary>
    private sealed class PickyCdn : HttpMessageHandler
    {
        public readonly ConcurrentBag<(string Host, string Path, Dictionary<string, string> Headers)> Seen = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            // NonValidated: read the headers as they go on the wire, without re-parsing them.
            var headers = request.Headers.NonValidated.ToDictionary(
                h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            Seen.Add((uri.Host, uri.AbsolutePath, headers));

            string Get(string name) => headers.TryGetValue(name, out var v) ? v : "";
            bool fromPlayer = Get("Referer") == Page && Get("Origin") == PageOrigin && Get("User-Agent") == Ua;
            if (uri.Host == "cdn.example") fromPlayer &= Get("Cookie") == "session=s3cr3t";
            if (!fromPlayer) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            HttpContent content = uri.AbsolutePath switch
            {
                "/hls/abc/playlist.m3u8" => new StringContent(
                    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720\n720/index.m3u8\n"),
                "/hls/abc/720/index.m3u8" => new StringContent(
                    "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n" +
                    "#EXT-X-KEY:METHOD=AES-128,URI=\"https://cdn.example/keys/k1\"\n" +
                    string.Concat(Enumerable.Range(0, 6).Select(i => $"#EXTINF:4.0,\nhttps://seg.example/s/{i}.ts\n")) +
                    "#EXT-X-ENDLIST\n"),
                "/keys/k1" => new ByteArrayContent(Key),
                _ when uri.Host == "seg.example" => new ByteArrayContent(Encrypt(SegmentBytes(uri), Index(uri))),
                _ => new StringContent("")
            };
            if (uri.AbsolutePath.EndsWith(".m3u8"))
                content.Headers.ContentType = new("application/vnd.apple.mpegurl");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private static int Index(Uri uri) => int.Parse(Path.GetFileNameWithoutExtension(uri.AbsolutePath));
        private static byte[] SegmentBytes(Uri uri) => Enumerable.Repeat((byte)(Index(uri) + 1), 2048).ToArray();

        private static byte[] Encrypt(byte[] plain, long sequence)
        {
            using var aes = Aes.Create();
            aes.Key = Key;
            var iv = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
            return aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
        }
    }

    private static RequestContext PlayerContext() => RequestContext.ForStream(
        Master, referrer: null, userAgent: null, cookies: "session=s3cr3t",
        headers: new Dictionary<string, string>
        {
            ["Referer"] = Page,
            ["Origin"] = PageOrigin,
            ["User-Agent"] = Ua,
            ["Accept"] = "*/*",
            ["Authorization"] = "Bearer t0ken",
            ["sec-fetch-mode"] = "cors"
        });

    private static async Task PickyHostRefusesBareRequest()
    {
        using var http = new HttpClient(new PickyCdn());
        Exception? caught = null;
        try { await new MediaDownloadService(http).InspectAsync(Master, Page); }
        catch (Exception ex) { caught = ex; }
        True(caught is HttpRequestException { StatusCode: HttpStatusCode.NotFound },
            $"the Referer alone is not enough here (got {caught?.Message ?? "success"})");
    }

    private static async Task WholeStreamWithContext()
    {
        var cdn = new PickyCdn();
        using var http = new HttpClient(cdn);
        var context = PlayerContext();

        var manifest = await new MediaDownloadService(http).InspectAsync(Master, context);
        True(manifest.IsMultiVariant, "the master playlist was read");

        var probe = new MediaProbe(http, context);
        var segments = await probe.SegmentsForAsync(manifest, manifest.Variants[0]);
        Equal(6, segments.Count, "the media playlist was read");

        var dir = FreshDir("picky-cdn");
        var output = Path.Combine(dir, "out.ts");
        long bytes = await new SegmentDownloader(http, 3, context).DownloadAsync(segments, output);
        Equal(6L * 2048, bytes, "every segment fetched and decrypted");
        var written = File.ReadAllBytes(output);
        for (int i = 0; i < 6; i++) Equal((byte)(i + 1), written[i * 2048], $"segment {i} decrypted in place");
        Directory.Delete(dir, true);
    }

    private static async Task CredentialsStayOnTheirHost()
    {
        var cdn = new PickyCdn();
        using var http = new HttpClient(cdn);
        var context = PlayerContext();
        var manifest = await new MediaDownloadService(http).InspectAsync(Master, context);
        var segments = await new MediaProbe(http, context).SegmentsForAsync(manifest, manifest.Variants[0]);
        var dir = FreshDir("picky-cdn-creds");
        await new SegmentDownloader(http, 2, context).DownloadAsync(segments, Path.Combine(dir, "o.ts"));
        Directory.Delete(dir, true);

        var own = cdn.Seen.Where(s => s.Host == "cdn.example").ToList();
        var other = cdn.Seen.Where(s => s.Host == "seg.example").ToList();
        True(own.Count >= 3 && other.Count == 6, "both hosts were asked");
        True(own.All(s => s.Headers.ContainsKey("Cookie") && s.Headers.ContainsKey("Authorization")),
            "the manifest's host gets the session");
        True(other.All(s => !s.Headers.ContainsKey("Cookie") && !s.Headers.ContainsKey("Authorization")),
            "the segment host never sees the cookie or the token");
        True(other.All(s => s.Headers.TryGetValue("Referer", out var r) && r == Page),
            "the segment host still sees the page as Referer");
        True(other.All(s => s.Headers.TryGetValue("sec-fetch-mode", out var m) && m == "cors"),
            "harmless browser headers go everywhere");
    }

    private static Task OriginOnlyCrossOrigin()
    {
        var context = RequestContext.ForStream("https://site.example/v.m3u8", "https://site.example/watch/1");
        using var same = context.NewRequest("https://site.example/v.m3u8");
        True(!same.Headers.Contains("Origin"), "a same-origin request carries no Origin");
        using var cross = context.NewRequest("https://cdn.example/seg1.ts");
        Equal("https://site.example", string.Join("", cross.Headers.GetValues("Origin")),
            "a cross-origin request carries the page's origin");
        return Task.CompletedTask;
    }

    private static Task TransportHeadersDropped()
    {
        var context = RequestContext.ForStream(Master, Page, headers: new Dictionary<string, string>
        {
            ["Range"] = "bytes=100-",
            ["Host"] = "evil.example",
            ["Accept-Encoding"] = "gzip, br",
            ["If-None-Match"] = "\"x\"",
            ["Accept-Language"] = "en-ZA",
            ["X-Bad"] = "line\r\nInjected: yes"
        });
        using var request = context.NewRequest(Master);
        True(!request.Headers.Contains("Range"), "Range is the downloader's own");
        True(!request.Headers.Contains("Accept-Encoding"), "the parsers need plain text");
        True(!request.Headers.Contains("If-None-Match"), "a cached 304 would leave nothing to parse");
        True(!request.Headers.Contains("X-Bad") && !request.Headers.Contains("Injected"), "no header splitting");
        True(request.Headers.Contains("Accept-Language"), "ordinary browser headers are kept");
        return Task.CompletedTask;
    }

    private static Task ContractValidatesHeaders()
    {
        var ok = new AddDownloadMessage
        {
            Action = "media", Url = Master,
            Headers = new() { ["Origin"] = PageOrigin, ["sec-ch-ua"] = "\"Chromium\";v=\"143\"" }
        };
        True(ok.IsValid(out var why), $"ordinary headers pass ({why})");

        var split = new AddDownloadMessage { Url = Master, Headers = new() { ["X-A"] = "1\r\nHost: x" } };
        True(!split.IsValid(out _), "a value with a line break is refused");

        var badName = new AddDownloadMessage { Url = Master, Headers = new() { ["Bad Name"] = "1" } };
        True(!badName.IsValid(out _), "a name with a space is refused");

        var many = new AddDownloadMessage
        {
            Url = Master,
            Headers = Enumerable.Range(0, 40).ToDictionary(i => $"X-H{i}", i => "v")
        };
        True(!many.IsValid(out _), "too many headers are refused");
        return Task.CompletedTask;
    }
}
