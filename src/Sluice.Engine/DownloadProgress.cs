namespace Sluice.Engine;

public enum DownloadState { Probing, Downloading, Paused, Completing, Complete, Failed }

public sealed class DownloadProgress
{
    public DownloadState State { get; init; }
    public long ReceivedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    public int ActiveSegments { get; init; }
    public int SegmentCount { get; init; }
    public bool SupportsResume { get; init; }

    public double? Percent => TotalBytes is > 0 ? ReceivedBytes * 100.0 / TotalBytes.Value : null;

    public TimeSpan? Eta =>
        TotalBytes is > 0 && BytesPerSecond > 1
            ? TimeSpan.FromSeconds((TotalBytes.Value - ReceivedBytes) / BytesPerSecond)
            : null;

    /// <summary>Per-segment view, for the progress dialog's segment chart.</summary>
    public IReadOnlyList<Segment> Segments { get; init; } = Array.Empty<Segment>();
}
