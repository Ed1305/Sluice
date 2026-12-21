using Sluice.Spider;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

public static class SpiderTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("link extraction");
        await RunAsync("pulls href, src and srcset", ExtractsLinks);
        await RunAsync("resolves relative links against the page", ResolvesRelative);
        await RunAsync("skips javascript:, mailto: and anchors", SkipsNonLinks);
        await RunAsync("tells a page from a file", PageVsFile);

        Console.WriteLine();
        Console.WriteLine("filters");
        await RunAsync("matches shell-style wildcards", Wildcards);
        await RunAsync("reads robots.txt, longest rule winning", Robots);
        await RunAsync("a group naming us beats the catch-all group", RobotsUserAgent);

        Console.WriteLine();
        Console.WriteLine("crawling");
        await RunAsync("depth 0 explores only the start page", DepthZero);
        await RunAsync("depth 1 follows one level of links", DepthOne);
        await RunAsync("collects only the chosen file types", FileTypeFilter);
        await RunAsync("stays under the start path when told to", StayOnPath);
        await RunAsync("stops at the page limit", PageLimit);
    }

    // ---- extraction --------------------------------------------------------

    private static Task ExtractsLinks()
    {
        const string html = """
            <html><body>
              <a href="/one.html">one</a>
              <img src="pics/a.png">
              <img srcset="pics/b.png 1x, pics/c.png 2x">
              <video poster="pics/d.jpg"></video>
            </body></html>
            """;
        var links = LinkExtractor.Extract(html, "https://site.test/index.html");
        True(links.Contains("https://site.test/one.html"), "href found");
        True(links.Contains("https://site.test/pics/a.png"), "src found");
        True(links.Contains("https://site.test/pics/b.png"), "srcset first candidate");
        True(links.Contains("https://site.test/pics/c.png"), "srcset second candidate");
        True(links.Contains("https://site.test/pics/d.jpg"), "poster found");
        return Task.CompletedTask;
    }

    private static Task ResolvesRelative()
    {
        const string html = """<a href="../up.html">u</a><a href="deep/in.html">d</a>""";
        var links = LinkExtractor.Extract(html, "https://site.test/a/b/page.html");
        True(links.Contains("https://site.test/a/up.html"), "../ resolved");
        True(links.Contains("https://site.test/a/b/deep/in.html"), "relative path resolved");
        return Task.CompletedTask;
    }

    private static Task SkipsNonLinks()
    {
        const string html = """
            <a href="javascript:void(0)">x</a>
            <a href="mailto:a@b.test">x</a>
            <a href="#section">x</a>
            <a href="data:text/plain,hi">x</a>
            <a href="/real.html">ok</a>
            """;
        var links = LinkExtractor.Extract(html, "https://site.test/");
        Equal(1, links.Count, "only the real link survived");
        Equal("https://site.test/real.html", links[0], "and it is the right one");
        return Task.CompletedTask;
    }

    private static Task PageVsFile()
    {
        True(LinkExtractor.LooksLikePage("https://s.test/a.html"), "html is a page");
        True(LinkExtractor.LooksLikePage("https://s.test/dir/"), "a directory is a page");
        True(LinkExtractor.LooksLikePage("https://s.test/x.php"), "php is a page");
        True(!LinkExtractor.LooksLikePage("https://s.test/a.pdf"), "pdf is a file");
        True(!LinkExtractor.LooksLikePage("https://s.test/a.jpg"), "jpg is a file");
        Equal("pdf", LinkExtractor.ExtensionOf("https://s.test/doc.PDF?v=2"), "extension lowercased, query ignored");
        return Task.CompletedTask;
    }

    // ---- filters -----------------------------------------------------------

    private static Task Wildcards()
    {
        True(Wildcard.Matches("https://s.test/a/b.pdf", "*.pdf"), "* matches");
        True(!Wildcard.Matches("https://s.test/a/b.doc", "*.pdf"), "non-match");
        True(Wildcard.Matches("https://s.test/docs/x", "*/docs/*"), "mid-pattern *");
        True(Wildcard.Matches("abc", "a?c"), "? matches one character");
        True(!Wildcard.Matches("ac", "a?c"), "? needs exactly one");
        True(Wildcard.Matches("anything", ""), "an empty pattern matches everything");
        return Task.CompletedTask;
    }

    private static Task Robots()
    {
        var robots = RobotsTxt.Parse("""
            User-agent: *
            Disallow: /private
            Disallow: /tmp
            Allow: /private/public
            """, "Sluice/0.1");

        True(!robots.IsAllowed("/private/thing"), "disallowed subtree");
        True(robots.IsAllowed("/private/public/ok"), "the longer Allow rule wins");
        True(robots.IsAllowed("/elsewhere"), "unmentioned paths are fine");
        True(!robots.IsAllowed("/tmp/x"), "second disallow honoured");

        True(RobotsTxt.Permissive().IsAllowed("/anything"),
            "no robots.txt means permission, not prohibition");
        return Task.CompletedTask;
    }

    private static Task RobotsUserAgent()
    {
        var robots = RobotsTxt.Parse("""
            User-agent: *
            Disallow: /

            User-agent: Sluice
            Disallow: /secret
            """, "Sluice/0.1 (+site grabber)");

        True(robots.IsAllowed("/ordinary"), "the group naming us replaces the catch-all");
        True(!robots.IsAllowed("/secret"), "and its own rules apply");
        return Task.CompletedTask;
    }

    // ---- crawling ----------------------------------------------------------

    private static string BuildFixtureSite()
    {
        var dir = FreshDir("spider-site");
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        Directory.CreateDirectory(Path.Combine(dir, "pics"));

        File.WriteAllText(Path.Combine(dir, "index.html"), """
            <html><head><title>Fixture site</title></head><body>
              <a href="docs/one.html">one</a>
              <a href="docs/two.html">two</a>
              <a href="top.pdf">a pdf at the top</a>
              <img src="pics/hero.png">
              <a href="https://elsewhere.test/off.html">off site</a>
            </body></html>
            """);

        File.WriteAllText(Path.Combine(dir, "docs", "one.html"), """
            <html><body>
              <a href="deep.pdf">deep pdf</a>
              <img src="../pics/inner.jpg">
            </body></html>
            """);

        File.WriteAllText(Path.Combine(dir, "docs", "two.html"),
            """<html><body><a href="two.zip">zip</a></body></html>""");

        foreach (var (path, size) in new[]
        {
            ("top.pdf", 2048), ("docs/deep.pdf", 2048), ("docs/two.zip", 2048),
            ("pics/hero.png", 1024), ("pics/inner.jpg", 1024)
        })
        {
            File.WriteAllBytes(Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar)),
                new byte[size]);
        }

        // Deliberately permissive, so the crawl tests exercise the crawler not the robots code.
        File.WriteAllText(Path.Combine(dir, "robots.txt"), "User-agent: *\nDisallow:\n");
        return dir;
    }

    private static async Task<SpiderResult> Crawl(Func<string, SpiderOptions> build)
    {
        var dir = BuildFixtureSite();
        try
        {
            await using var server = new StaticFileServer(dir);
            using var http = new HttpClient();
            var options = build(server.BaseUrl + "index.html");
            return await new SiteSpider(http, options).CrawlAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task DepthZero()
    {
        var result = await Crawl(url => new SpiderOptions
        {
            StartUrl = url, DepthThisSite = 0, Delay = TimeSpan.Zero
        });

        Equal(1, result.PagesExplored.Count, "only the start page was fetched");
        Equal("Fixture site", result.SiteTitle, "the page title was read");

        var names = result.Files.Select(f => f.FileName).ToList();
        True(names.Contains("top.pdf"), "files linked from the start page are still collected");
        True(names.Contains("hero.png"), "and images too");
        True(!names.Contains("deep.pdf"), "but nothing from a page we did not visit");
    }

    private static async Task DepthOne()
    {
        var result = await Crawl(url => new SpiderOptions
        {
            StartUrl = url, DepthThisSite = 1, Delay = TimeSpan.Zero
        });

        Equal(3, result.PagesExplored.Count, "start page plus its two children");
        var names = result.Files.Select(f => f.FileName).ToList();
        True(names.Contains("deep.pdf"), "found a file one level down");
        True(names.Contains("two.zip"), "and on the sibling page");
        True(names.Contains("inner.jpg"), "and an image referenced with ../");
    }

    private static async Task FileTypeFilter()
    {
        var result = await Crawl(url => new SpiderOptions
        {
            StartUrl = url, DepthThisSite = 1, Delay = TimeSpan.Zero,
            FileTypes = { "pdf" }
        });

        True(result.Files.Count > 0, "found something");
        True(result.Files.All(f => f.Extension == "pdf"), "and only pdfs");
        Equal(2, result.Files.Count, "both pdfs");
    }

    private static async Task StayOnPath()
    {
        var dir = BuildFixtureSite();
        try
        {
            await using var server = new StaticFileServer(dir);
            using var http = new HttpClient();

            var options = new SpiderOptions
            {
                StartUrl = server.BaseUrl + "docs/one.html",
                DepthThisSite = 3,
                StayOnStartPath = true,
                Delay = TimeSpan.Zero
            };
            var result = await new SiteSpider(http, options).CrawlAsync();

            True(result.PagesExplored.All(p => p.Contains("/docs/")),
                "the crawl never climbed out of /docs/");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static async Task PageLimit()
    {
        var result = await Crawl(url => new SpiderOptions
        {
            StartUrl = url, DepthThisSite = 5, MaxPages = 2, Delay = TimeSpan.Zero
        });

        Equal(2, result.PagesExplored.Count, "the cap was respected");
        True(result.HitPageLimit, "and the result says it stopped early");
    }
}
