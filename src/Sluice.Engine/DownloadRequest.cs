namespace Sluice.Engine;

public sealed class DownloadRequest
{
    public required string Url { get; init; }

    /// <summary>Folder the finished file lands in.</summary>
    public required string SaveFolder { get; init; }

    /// <summary>
    /// Leave null to derive from Content-Disposition, then the URL path, then a fallback.
    /// </summary>
    public string? FileName { get; init; }

    public string? Referrer { get; init; }
    public string? UserAgent { get; init; }
    public string? Cookies { get; init; }

    /// <summary>Extra request headers. Auth goes here as "Authorization".</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Overwrite an existing target instead of picking a free name beside it.</summary>
    public bool Overwrite { get; init; }
}

public sealed class DownloadResult
{
    public required bool Success { get; init; }
    public string? FilePath { get; init; }
    public long ReceivedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public bool SupportedResume { get; init; }
    public int SegmentCount { get; init; }
    public string? Error { get; init; }
    public TimeSpan Duration { get; init; }
}
