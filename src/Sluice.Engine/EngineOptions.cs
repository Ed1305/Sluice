namespace Sluice.Engine;

/// <summary>Tunables for the download engine. Defaults are deliberately conservative.</summary>
public sealed class EngineOptions
{
    /// <summary>Maximum parallel connections per download.</summary>
    public int MaxConnections { get; set; } = 8;

    /// <summary>
    /// A segment is only split if the remaining range is at least twice this.
    /// Without a floor you end up with many connections each fetching a few KiB,
    /// where per-request overhead costs more than the parallelism gains.
    /// </summary>
    public long MinSplitBytes { get; set; } = 1 * 1024 * 1024;

    /// <summary>Read buffer per segment worker.</summary>
    public int BufferSize { get; set; } = 64 * 1024;

    /// <summary>Flush to disk (and so advance the resumable offset) at least this often.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Flush to disk after at least this many bytes, whichever comes first.</summary>
    public long FlushBytes { get; set; } = 1 * 1024 * 1024;

    /// <summary>Retries for a single segment before its range is handed back to the splitter.</summary>
    public int MaxRetriesPerSegment { get; set; } = 5;

    /// <summary>Base of the exponential backoff between segment retries.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Cap on the exponential backoff.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Consecutive hard segment failures (with no progress) before the download fails.</summary>
    public int FailureBudget { get; set; } = 10;

    /// <summary>Aggregate speed cap across all connections, in bytes/sec. Null means unlimited.</summary>
    public long? SpeedLimitBytesPerSecond { get; set; }

    /// <summary>How often progress is reported.</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
