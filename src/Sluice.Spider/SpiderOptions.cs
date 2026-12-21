namespace Sluice.Spider;

public sealed class SpiderOptions
{
    public required string StartUrl { get; init; }

    /// <summary>How many link levels to follow on the starting site. 0 = the start page only.</summary>
    public int DepthThisSite { get; init; } = 1;

    /// <summary>How many levels to follow onto other hosts. Keep this small.</summary>
    public int DepthOtherSites { get; init; }

    /// <summary>Only explore pages matching one of these wildcards. Empty = all.</summary>
    public List<string> PageInclude { get; init; } = new();
    public List<string> PageExclude { get; init; } = new();

    /// <summary>File extensions to collect, without dots. Empty = every non-page file.</summary>
    public List<string> FileTypes { get; init; } = new();
    public List<string> FileExclude { get; init; } = new();

    public long? MinFileBytes { get; init; }

    /// <summary>
    /// Hard ceiling on pages explored. A crawl without one meets a calendar widget and
    /// walks to the heat death of the universe.
    /// </summary>
    public int MaxPages { get; init; } = 500;

    public int MaxFiles { get; init; } = 5000;

    /// <summary>Pause between requests to one host. Politeness, and it avoids a ban.</summary>
    public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(250);

    public bool RespectRobotsTxt { get; init; } = true;
    public bool StayOnStartPath { get; init; }
    public bool ConvertLinksForOffline { get; init; }

    public string UserAgent { get; init; } = "Sluice/0.1 (+site grabber)";

    public static SpiderOptions Template(string startUrl, string template) => template switch
    {
        "images" => new SpiderOptions
        {
            StartUrl = startUrl, DepthThisSite = 1,
            FileTypes = { "jpg", "jpeg", "png", "gif", "webp", "svg", "bmp" }
        },
        "audio" => new SpiderOptions
        {
            StartUrl = startUrl, DepthThisSite = 1,
            FileTypes = { "mp3", "flac", "wav", "m4a", "ogg", "opus" }
        },
        "video" => new SpiderOptions
        {
            StartUrl = startUrl, DepthThisSite = 1,
            FileTypes = { "mp4", "mkv", "webm", "mov", "avi" }
        },
        "documents" => new SpiderOptions
        {
            StartUrl = startUrl, DepthThisSite = 2,
            FileTypes = { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "epub", "txt" }
        },
        "site" => new SpiderOptions
        {
            StartUrl = startUrl, DepthThisSite = 3,
            StayOnStartPath = true, ConvertLinksForOffline = true
        },
        _ => new SpiderOptions { StartUrl = startUrl }
    };
}

public sealed class FoundFile
{
    public required string Url { get; init; }
    public required string FoundOn { get; init; }
    public string Extension { get; init; } = "";
    public long? Size { get; set; }
    public bool Checked { get; set; } = true;

    public string FileName
    {
        get
        {
            try
            {
                var name = Uri.UnescapeDataString(new Uri(Url).Segments.LastOrDefault() ?? "file");
                return name.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "file";
            }
            catch { return "file"; }
        }
    }
}

public sealed class SpiderProgress
{
    public int PagesExplored { get; init; }
    public int PagesQueued { get; init; }
    public int FilesFound { get; init; }
    public string? CurrentUrl { get; init; }
}
