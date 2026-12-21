using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sluice.App.Controls;
using Sluice.Store;
using Engine = Sluice.Engine;

namespace Sluice.App.ViewModels;

public sealed class DownloadItemViewModel : INotifyPropertyChanged
{
    public DownloadRecord Record { get; }

    public DownloadItemViewModel(DownloadRecord record) => Record = record;

    public string Id => Record.Id;
    public string FileName => Record.FileName;
    public string Url => Record.Url;
    public string? Description => Record.Description;
    public string FullPath => Record.FullPath;

    public string SizeText => Humanise.Bytes(Record.TotalBytes);
    public string ReceivedText => Humanise.Bytes(Record.ReceivedBytes);
    public double ProgressPercent => Record.IsMedia && _mediaSegments.Total > 0
        ? _mediaSegments.Done * 100.0 / _mediaSegments.Total
        : Record.Percent ?? 0;
    public bool HasKnownSize => Record.TotalBytes is > 0 || (Record.IsMedia && _mediaSegments.Total > 0);

    /// <summary>Non-nullable for the segment chart, which binds to a long.</summary>
    public long TotalBytesOrZero => Record.TotalBytes ?? 0;

    public DownloadStatus Status => Record.Status;

    private string? _mediaStage;
    /// <summary>"downloading", "audio", "muxing" — a stream has stages a file does not.</summary>
    public string? MediaStage
    {
        get => _mediaStage;
        set { _mediaStage = value; Raise(); Raise(nameof(StatusText)); }
    }

    private (int Done, int Total) _mediaSegments;
    public (int Done, int Total) MediaSegments
    {
        get => _mediaSegments;
        set { _mediaSegments = value; Raise(); Raise(nameof(StatusText)); Raise(nameof(ProgressPercent)); }
    }

    public string? Quality => Record.MediaQuality;
    public bool IsMedia => Record.IsMedia;

    public string StatusText => Record.Status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Connecting => "Connecting",
        DownloadStatus.Downloading when Record.IsMedia => _mediaStage switch
        {
            "muxing" => "Joining audio and video…",
            "audio" => "Audio track…",
            _ => _mediaSegments.Total > 0
                ? $"{_mediaSegments.Done}/{_mediaSegments.Total} segments"
                : "Downloading"
        },
        DownloadStatus.Downloading => Record.Percent is double p ? $"{p:0.#}%" : "Downloading",
        DownloadStatus.Paused => "Paused",
        DownloadStatus.Complete => "Complete",
        DownloadStatus.Error => "Error",
        _ => Record.Status.ToString()
    };

    /// <summary>Why the row stopped, in the words the downloader gave. Empty unless it failed.</summary>
    public string? ErrorText =>
        Record.Status == DownloadStatus.Error && Record.ErrorMessage is { Length: > 0 } m ? m : null;
    public bool HasError => ErrorText is not null;

    public bool CanStart => Record.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Error;
    public bool CanPause => Record.Status is DownloadStatus.Downloading or DownloadStatus.Connecting;
    public bool IsComplete => Record.Status == DownloadStatus.Complete;
    public bool IsRunning => CanPause;

    private double _speed;
    public double BytesPerSecond
    {
        get => _speed;
        set { _speed = value; Raise(); Raise(nameof(SpeedText)); }
    }
    public string SpeedText => IsRunning ? Humanise.Speed(_speed) : "—";

    private TimeSpan? _eta;
    public TimeSpan? Eta
    {
        get => _eta;
        set { _eta = value; Raise(); Raise(nameof(EtaText)); }
    }
    public string EtaText => IsRunning ? Humanise.Duration(_eta) : "—";

    private IReadOnlyList<Engine.Segment> _segments = Array.Empty<Engine.Segment>();
    public IReadOnlyList<Engine.Segment> Segments
    {
        get => _segments;
        set { _segments = value; Raise(); Raise(nameof(SegmentCountText)); }
    }

    public string SegmentCountText =>
        _segments.Count > 1 ? $"{_segments.Count} connections" : "1 connection";

    public string ResumeText => Record.SupportsResume ? "Yes" : "No";

    /// <summary>Called after the underlying record changes so every derived label refreshes.</summary>
    public void RefreshAll()
    {
        foreach (var name in new[]
        {
            nameof(FileName), nameof(SizeText), nameof(ReceivedText), nameof(ProgressPercent),
            nameof(HasKnownSize), nameof(TotalBytesOrZero), nameof(Status), nameof(StatusText), nameof(CanStart),
            nameof(CanPause), nameof(IsComplete), nameof(IsRunning), nameof(SpeedText),
            nameof(EtaText), nameof(ResumeText), nameof(Description), nameof(FullPath),
            nameof(Quality), nameof(IsMedia), nameof(ErrorText), nameof(HasError)
        })
            Raise(name);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
