namespace Sluice.Media;

public sealed class MediaDownloadRequest
{
    public required string Url { get; init; }
    public required string SaveFolder { get; init; }
    public string? FileName { get; init; }
    public string? Referrer { get; init; }

    /// <summary>Null means "best available".</summary>
    public MediaVariant? Quality { get; init; }

    /// <summary>Container for the finished file.</summary>
    public string Container { get; init; } = "mp4";

    /// <summary>
    /// The browser's headers and cookies for this stream. When null, only
    /// <see cref="Referrer"/> is sent.
    /// </summary>
    public RequestContext? Context { get; init; }
}

public sealed class MediaDownloadResult
{
    public required bool Success { get; init; }
    public string? FilePath { get; init; }
    public long Bytes { get; init; }
    public string? Quality { get; init; }
    public bool WasMuxed { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Turns a media URL into a finished file: probe, pick a quality, pull the video and audio
/// segment lists down, then mux them.
/// </summary>
public sealed class MediaDownloadService
{
    private readonly HttpClient _http;
    private readonly MediaProbe _probe;
    private readonly int _concurrency;

    public MediaDownloadService(HttpClient http, int concurrency = 6)
    {
        _http = http;
        _probe = new MediaProbe(http);
        _concurrency = concurrency;
    }

    public Task<MediaManifest> InspectAsync(
        string url, string? referrer = null, CancellationToken ct = default)
        => _probe.ProbeAsync(url, referrer, ct);

    /// <summary>Read a manifest the way the page's player did: same headers, same cookies.</summary>
    public Task<MediaManifest> InspectAsync(
        string url, RequestContext context, CancellationToken ct = default)
        => new MediaProbe(_http, context).ProbeAsync(url, null, ct);

    public async Task<MediaDownloadResult> DownloadAsync(
        MediaDownloadRequest request,
        IProgress<SegmentProgress>? progress = null,
        CancellationToken ct = default)
    {
        string? videoTemp = null, audioTemp = null;
        try
        {
            Directory.CreateDirectory(request.SaveFolder);

            var context = request.Context ??
                (request.Referrer is { Length: > 0 } r ? new RequestContext { Referrer = r } : null);
            var probe = context is null ? _probe : new MediaProbe(_http, context);

            var manifest = await probe
                .ProbeAsync(request.Url, request.Referrer, ct).ConfigureAwait(false);

            if (manifest.IsLive)
                throw new NotSupportedException(
                    "This is a live stream with no end. Sluice does not record live streams.");

            DrmGuard.ThrowIfProtected(manifest.Protection, null);

            var choice = request.Quality is { } wanted
                ? StreamSelector.Pair(manifest, wanted)
                : StreamSelector.Best(manifest);

            string stem = Sluice.Engine.FileNames.Sanitize(
                request.FileName
                ?? manifest.Title
                ?? Sluice.Engine.FileNames.FromUrl(request.Url));
            stem = Path.GetFileNameWithoutExtension(stem);
            if (stem.Length == 0) stem = "video";

            string finalName = Sluice.Engine.FileNames.EnsureUnique(
                request.SaveFolder, $"{stem}.{request.Container}");
            string finalPath = Path.Combine(request.SaveFolder, finalName);

            var downloader = new SegmentDownloader(_http, _concurrency, context);

            // Video track
            var videoSegments = await probe
                .SegmentsForAsync(manifest, choice.Video, ct).ConfigureAwait(false);
            videoTemp = finalPath + ".video.tmp";
            long bytes = await downloader
                .DownloadAsync(videoSegments, videoTemp, progress, ct).ConfigureAwait(false);

            // Audio track, when it is carried separately
            if (choice.Audio is { } audio)
            {
                progress?.Report(new SegmentProgress { Stage = "audio" });
                var audioSegments = await probe
                    .SegmentsForAsync(manifest, audio, ct).ConfigureAwait(false);
                audioTemp = finalPath + ".audio.tmp";
                bytes += await downloader
                    .DownloadAsync(audioSegments, audioTemp, progress, ct).ConfigureAwait(false);
            }

            progress?.Report(new SegmentProgress { Stage = "muxing" });

            var ffmpeg = Ffmpeg.Locate();
            if (ffmpeg is null)
            {
                // Without ffmpeg a muxed result is impossible; a single track can still be
                // handed over as-is rather than thrown away.
                if (audioTemp is not null)
                    throw new InvalidOperationException(
                        "This video keeps its picture and sound in separate streams, so ffmpeg " +
                        "is needed to join them. Install ffmpeg, or let Sluice fetch it.");

                File.Move(videoTemp, finalPath, overwrite: true);
                videoTemp = null;
                return new MediaDownloadResult
                {
                    Success = true, FilePath = finalPath, Bytes = bytes,
                    Quality = choice.Label, WasMuxed = false
                };
            }

            await Ffmpeg.MuxAsync(ffmpeg, videoTemp, audioTemp, finalPath, ct).ConfigureAwait(false);

            return new MediaDownloadResult
            {
                Success = true,
                FilePath = finalPath,
                Bytes = new FileInfo(finalPath).Length,
                Quality = choice.Label,
                WasMuxed = audioTemp is not null
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new MediaDownloadResult { Success = false, Error = ex.Message };
        }
        finally
        {
            foreach (var temp in new[] { videoTemp, audioTemp })
            {
                try { if (temp is not null && File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }
}
