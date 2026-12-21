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

    /// <summary>
    /// Other playlists the same player loaded, so a picture playlist and a sound playlist
    /// can be found and joined when the page never loaded a master playlist.
    /// </summary>
    public IReadOnlyList<string>? Companions { get; init; }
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

    /// <summary>
    /// Read a stream together with the other playlists its player loaded, and put picture
    /// and sound together when no master playlist was loaded.
    /// </summary>
    public Task<MediaManifest> InspectAsync(
        string url, RequestContext? context, IReadOnlyList<string>? companions, CancellationToken ct = default)
        => StreamAssembler.AssembleAsync(_http, context, url, companions, ct);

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

            var manifest = await StreamAssembler
                .AssembleAsync(_http, context, request.Url, request.Companions, ct).ConfigureAwait(false);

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

                // Joined HLS segments are an MPEG-TS file. Named .mp4, many players open it
                // with the wrong reader and play the sound with no picture, so keep its real
                // extension until ffmpeg can turn it into an MP4.
                if (IsTransportStream(videoTemp) &&
                    !string.Equals(request.Container, "ts", StringComparison.OrdinalIgnoreCase))
                {
                    finalName = Sluice.Engine.FileNames.EnsureUnique(request.SaveFolder, $"{stem}.ts");
                    finalPath = Path.Combine(request.SaveFolder, finalName);
                }

                File.Move(videoTemp, finalPath, overwrite: true);
                videoTemp = null;
                return new MediaDownloadResult
                {
                    Success = true, FilePath = finalPath, Bytes = bytes,
                    Quality = choice.Label, WasMuxed = false
                };
            }

            await Ffmpeg.MuxAsync(ffmpeg, videoTemp, audioTemp, finalPath, ct).ConfigureAwait(false);

            // Say so, rather than finish quietly with a file that plays sound and no picture.
            var kinds = await Ffmpeg.StreamKindsAsync(ffmpeg, finalPath, ct).ConfigureAwait(false);
            if (kinds.Count > 0 && !kinds.Contains("video"))
                throw new InvalidDataException(
                    $"The download finished but has sound only: Sluice couldn't find a picture " +
                    $"track in this stream. The sound was saved as {finalName}.");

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

    private static bool IsTransportStream(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var head = new byte[188 * 2 + 1];
            int read = file.Read(head, 0, head.Length);
            return read > 188 && head[0] == 0x47 && head[188] == 0x47;
        }
        catch
        {
            return false;
        }
    }
}
