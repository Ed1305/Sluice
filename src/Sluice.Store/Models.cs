namespace Sluice.Store;

public enum DownloadStatus { Queued, Connecting, Downloading, Paused, Complete, Error }

public sealed class DownloadRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    public string? Cookies { get; set; }

    /// <summary>Other request headers the browser sent (Origin, Accept, Authorization...).</summary>
    public Dictionary<string, string>? Headers { get; set; }

    public string FileName { get; set; } = "";
    public string SaveFolder { get; set; } = "";
    public string? Description { get; set; }

    public long? TotalBytes { get; set; }
    public long ReceivedBytes { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public bool SupportsResume { get; set; }
    public string? ContentType { get; set; }
    public string? CategoryId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ErrorMessage { get; set; }
    public int RetryCount { get; set; }

    /// <summary>True when this is an HLS/DASH stream assembled from segments.</summary>
    public bool IsMedia { get; set; }

    /// <summary>The chosen rendition, e.g. "1080p". Display only.</summary>
    public string? MediaQuality { get; set; }

    /// <summary>Other playlists the player loaded, so a resume can find picture and sound again.</summary>
    public List<string>? MediaCompanions { get; set; }

    /// <summary>Page the stream was found on, used as the Referer and for the title.</summary>
    public string? PageUrl { get; set; }

    /// <summary>Queue this download belongs to, if any.</summary>
    public string? QueueId { get; set; }

    public string FullPath => Path.Combine(SaveFolder, FileName);

    public double? Percent => TotalBytes is > 0 ? ReceivedBytes * 100.0 / TotalBytes.Value : null;
}

public sealed class CategoryRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public List<string> Extensions { get; set; } = new();
    public string? DefaultFolder { get; set; }
    public bool IsBuiltIn { get; set; }

    public bool Matches(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return ext.Length > 0 && Extensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class Catalog
{
    public int Version { get; set; } = 1;
    public List<DownloadRecord> Downloads { get; set; } = new();
    public List<CategoryRecord> Categories { get; set; } = new();
    public List<QueueRecord> Queues { get; set; } = new();
    public Dictionary<string, string> Settings { get; set; } = new();
}
