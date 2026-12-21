using System.Collections.Concurrent;

namespace Sluice.Spider;

public sealed class SpiderResult
{
    public required IReadOnlyList<FoundFile> Files { get; init; }
    public required IReadOnlyList<string> PagesExplored { get; init; }
    public string? SiteTitle { get; init; }
    public bool HitPageLimit { get; init; }
    public bool HitFileLimit { get; init; }
}

/// <summary>
/// Breadth-first crawler with depth limits, wildcard filters, robots.txt and a politeness
/// delay.
///
/// Breadth-first on purpose: a depth-first crawl of a paginated site walks straight down
/// one branch and spends its whole page budget on page 400 of a forum thread.
/// </summary>
public sealed class SiteSpider
{
    private readonly HttpClient _http;
    private readonly SpiderOptions _options;
    private readonly Dictionary<string, RobotsTxt> _robots = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRequest = new();

    public SiteSpider(HttpClient http, SpiderOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<SpiderResult> CrawlAsync(
        IProgress<SpiderProgress>? progress = null, CancellationToken ct = default)
    {
        var start = new Uri(_options.StartUrl);
        string startHost = start.Host;
        string startPath = start.AbsolutePath;
        if (!startPath.EndsWith('/')) startPath = startPath[..(startPath.LastIndexOf('/') + 1)];

        var queue = new Queue<(string Url, int Depth, bool OffSite)>();
        var seenPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FoundFile>();
        var explored = new List<string>();
        string? siteTitle = null;

        queue.Enqueue((_options.StartUrl, 0, false));
        seenPages.Add(_options.StartUrl);

        bool hitPageLimit = false, hitFileLimit = false;

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            if (explored.Count >= _options.MaxPages) { hitPageLimit = true; break; }
            if (files.Count >= _options.MaxFiles) { hitFileLimit = true; break; }

            var (url, depth, offSite) = queue.Dequeue();

            if (_options.RespectRobotsTxt && !await AllowedAsync(url, ct).ConfigureAwait(false))
                continue;

            string? html;
            try
            {
                await PoliteDelayAsync(url, ct).ConfigureAwait(false);
                html = await FetchPageAsync(url, ct).ConfigureAwait(false);
            }
            catch
            {
                continue;    // a page that will not load is not worth failing the crawl over
            }

            if (html is null) continue;
            explored.Add(url);
            siteTitle ??= LinkExtractor.Title(html);

            progress?.Report(new SpiderProgress
            {
                PagesExplored = explored.Count,
                PagesQueued = queue.Count,
                FilesFound = files.Count,
                CurrentUrl = url
            });

            foreach (var link in LinkExtractor.Extract(html, url))
            {
                Uri candidate;
                try { candidate = new Uri(link); } catch { continue; }

                bool sameHost = candidate.Host.Equals(startHost, StringComparison.OrdinalIgnoreCase);

                if (LinkExtractor.LooksLikePage(link))
                {
                    int limit = sameHost ? _options.DepthThisSite : _options.DepthOtherSites;
                    int nextDepth = depth + 1;
                    if (nextDepth > limit) continue;
                    if (!sameHost && _options.DepthOtherSites <= 0) continue;
                    if (_options.StayOnStartPath && sameHost &&
                        !candidate.AbsolutePath.StartsWith(startPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!PagePasses(link)) continue;
                    if (!seenPages.Add(link)) continue;

                    queue.Enqueue((link, nextDepth, !sameHost));
                }
                else
                {
                    if (!FilePasses(link)) continue;
                    if (!seenFiles.Add(link)) continue;

                    files.Add(new FoundFile
                    {
                        Url = link,
                        FoundOn = url,
                        Extension = LinkExtractor.ExtensionOf(link)
                    });

                    if (files.Count >= _options.MaxFiles) { hitFileLimit = true; break; }
                }
            }
        }

        return new SpiderResult
        {
            Files = files,
            PagesExplored = explored,
            SiteTitle = siteTitle,
            HitPageLimit = hitPageLimit,
            HitFileLimit = hitFileLimit
        };
    }

    internal bool PagePasses(string url)
    {
        if (_options.PageExclude.Count > 0 && Wildcard.MatchesAny(url, _options.PageExclude))
            return false;
        if (_options.PageInclude.Count > 0 && !Wildcard.MatchesAny(url, _options.PageInclude))
            return false;
        return true;
    }

    internal bool FilePasses(string url)
    {
        var extension = LinkExtractor.ExtensionOf(url);
        if (extension.Length == 0) return false;

        if (_options.FileExclude.Count > 0 && Wildcard.MatchesAny(url, _options.FileExclude))
            return false;

        if (_options.FileTypes.Count > 0 &&
            !_options.FileTypes.Any(t => t.Trim().TrimStart('.')
                .Equals(extension, StringComparison.OrdinalIgnoreCase)))
            return false;

        return true;
    }

    private async Task<string?> FetchPageAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) return null;

        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!type.Contains("html", StringComparison.OrdinalIgnoreCase) &&
            !type.Contains("xml", StringComparison.OrdinalIgnoreCase))
            return null;

        // A "page" that is 50 MB is not a page.
        if (response.Content.Headers.ContentLength is > 20 * 1024 * 1024) return null;

        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> AllowedAsync(string url, CancellationToken ct)
    {
        Uri uri;
        try { uri = new Uri(url); } catch { return false; }

        if (!_robots.TryGetValue(uri.Host, out var robots))
        {
            try
            {
                var text = await _http
                    .GetStringAsync($"{uri.Scheme}://{uri.Authority}/robots.txt", ct)
                    .ConfigureAwait(false);
                robots = RobotsTxt.Parse(text, _options.UserAgent);
            }
            catch
            {
                // No robots.txt, or it would not load: that is permission, not prohibition.
                robots = RobotsTxt.Permissive();
            }
            _robots[uri.Host] = robots;
        }

        return robots.IsAllowed(uri.AbsolutePath);
    }

    private async Task PoliteDelayAsync(string url, CancellationToken ct)
    {
        if (_options.Delay <= TimeSpan.Zero) return;
        string host;
        try { host = new Uri(url).Host; } catch { return; }

        if (_lastRequest.TryGetValue(host, out var last))
        {
            var elapsed = DateTimeOffset.UtcNow - last;
            if (elapsed < _options.Delay)
                await Task.Delay(_options.Delay - elapsed, ct).ConfigureAwait(false);
        }
        _lastRequest[host] = DateTimeOffset.UtcNow;
    }
}
