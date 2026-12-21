namespace Sluice.Media;

public enum TrackKind { Unknown, Video, Audio, VideoAndAudio }

/// <summary>
/// Tells picture from sound by looking at a segment's bytes, for players that never load a
/// master playlist: they fetch one media playlist for the picture and another for the
/// sound, and nothing in either says which is which.
/// </summary>
public static class TrackSniffer
{
    public static TrackKind Classify(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return TrackKind.Unknown;

        // Fragmented MP4 initialisation segment: the handler names the track type.
        var mp4 = Mp4Handlers(data);
        if (mp4 != TrackKind.Unknown) return mp4;

        // Packed audio (raw AAC/MP3 with an ID3 tag, or an ADTS frame): sound only.
        if (data[0] == (byte)'I' && data[1] == (byte)'D' && data[2] == (byte)'3') return TrackKind.Audio;
        if (data[0] == 0xFF && (data[1] & 0xF0) == 0xF0) return TrackKind.Audio;

        return TransportStream(data);
    }

    private static TrackKind Mp4Handlers(ReadOnlySpan<byte> data)
    {
        bool video = false, audio = false;
        for (int i = 4; i + 16 <= data.Length; i++)
        {
            if (data[i] != (byte)'h' || data[i + 1] != (byte)'d' || data[i + 2] != (byte)'l' || data[i + 3] != (byte)'r')
                continue;
            // size(4) 'hdlr'(4) version+flags(4) pre_defined(4) handler_type(4)
            var handler = data.Slice(i + 12, 4);
            if (handler.SequenceEqual("vide"u8)) video = true;
            else if (handler.SequenceEqual("soun"u8)) audio = true;
        }
        return Combine(video, audio);
    }

    /// <summary>Read the PES stream ids that start in the first few hundred TS packets.</summary>
    private static TrackKind TransportStream(ReadOnlySpan<byte> data)
    {
        int start = data[0] == 0x47 ? 0 : TsCleaner.JunkLength(data);
        if (start + 188 > data.Length || data[start] != 0x47) return TrackKind.Unknown;

        bool video = false, audio = false;
        for (int p = start; p + 188 <= data.Length && p < start + 188 * 2000; p += 188)
        {
            if (data[p] != 0x47) break;
            bool unitStart = (data[p + 1] & 0x40) != 0;
            if (!unitStart) continue;
            int control = (data[p + 3] >> 4) & 0x3;
            if ((control & 0x1) == 0) continue;                    // no payload
            int payload = p + 4 + ((control & 0x2) != 0 ? 1 + data[p + 4] : 0);
            if (payload + 4 > p + 188) continue;
            if (data[payload] != 0 || data[payload + 1] != 0 || data[payload + 2] != 1) continue;

            byte id = data[payload + 3];
            if (id >= 0xE0 && id <= 0xEF) video = true;
            else if ((id >= 0xC0 && id <= 0xDF) || id == 0xBD) audio = true;
            if (video && audio) break;
        }
        return Combine(video, audio);
    }

    private static TrackKind Combine(bool video, bool audio) =>
        video && audio ? TrackKind.VideoAndAudio
        : video ? TrackKind.Video
        : audio ? TrackKind.Audio
        : TrackKind.Unknown;

    /// <summary>Last resort when the bytes say nothing: folder names like /a0/, /audio/, /v1/.</summary>
    public static TrackKind FromUrl(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath.ToLowerInvariant() : url.ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(path, @"/(a\d+|audio[^/]*|aud[^/]*|sound)/")) return TrackKind.Audio;
        if (System.Text.RegularExpressions.Regex.IsMatch(path, @"/(v\d+|video[^/]*|vid[^/]*)/")) return TrackKind.Video;
        return TrackKind.Unknown;
    }
}

/// <summary>
/// Turns the playlists a page's player loaded into one manifest with the picture and the
/// sound. The browser hands over the playlist it saw last plus the others from the same
/// player ("companions"):
///
///   * if any of them is a master playlist, that is the manifest;
///   * otherwise each media playlist is classified as picture or sound and they are put
///     together, so the picker offers the video and the download joins it with its sound.
///
/// A set with sound and no picture is refused with a reason, instead of downloading a
/// sound-only file or failing with 0 bytes and no explanation.
/// </summary>
public static class StreamAssembler
{
    public const string SoundOnlyMessage =
        "Sluice only caught this video's sound track, not its picture. Play the video for a " +
        "few seconds so the player loads its picture, then click \"Download this video\" again.";

    public const int MaxCompanions = 16;

    public static async Task<MediaManifest> AssembleAsync(
        HttpClient http,
        RequestContext? context,
        string url,
        IReadOnlyList<string>? companions,
        CancellationToken ct = default)
    {
        var probe = new MediaProbe(http, context);
        var others = (companions ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c) && c != url)
            .Distinct()
            .Take(MaxCompanions)
            .ToList();

        var main = await probe.ProbeAsync(url, context?.Referrer, ct).ConfigureAwait(false);
        if (main.IsMultiVariant || main.Kind != ManifestKind.Hls) return main;

        var found = new List<(string Url, MediaManifest Manifest)> { (url, main) };
        foreach (var other in others)
        {
            try
            {
                found.Add((other, await probe.ProbeAsync(other, context?.Referrer, ct).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // A companion that has expired or moved does not spoil the rest.
            }
        }

        var master = found.Select(f => f.Manifest).FirstOrDefault(m => m.IsMultiVariant);
        if (master is not null) return master;

        var downloader = new SegmentDownloader(http, 1, context);
        var videos = new List<(string Url, MediaManifest Manifest, TrackKind Kind)>();
        var audios = new List<(string Url, MediaManifest Manifest)>();

        foreach (var (playlistUrl, manifest) in found.Where(f => f.Manifest.Kind == ManifestKind.Hls))
        {
            var kind = await ClassifyAsync(downloader, playlistUrl, manifest, ct).ConfigureAwait(false);
            if (kind == TrackKind.Audio) audios.Add((playlistUrl, manifest));
            else videos.Add((playlistUrl, manifest, kind));
        }

        if (videos.Count == 0) throw new InvalidDataException(SoundOnlyMessage);

        // One playlist with picture and nothing else to join: it is what it was.
        if (audios.Count == 0 && videos.Count == 1 && videos[0].Url == url) return main;

        var variants = new List<MediaVariant>();
        int n = 0;
        foreach (var (playlistUrl, manifest, kind) in videos)
        {
            n++;
            variants.Add(new MediaVariant
            {
                Url = playlistUrl,
                // A playlist whose segments carry sound too needs nothing joined to it.
                Kind = kind == TrackKind.VideoAndAudio ? StreamKind.Muxed : StreamKind.Video,
                Name = videos.Count > 1 ? $"Video {n}" : "Video",
                Segments = manifest.Segments,
                Protection = manifest.Protection,
                Container = manifest.Variants.FirstOrDefault()?.Container
            });
        }
        foreach (var (playlistUrl, manifest) in audios)
        {
            variants.Add(new MediaVariant
            {
                Url = playlistUrl,
                Kind = StreamKind.Audio,
                Name = "Sound",
                IsDefault = variants.All(v => v.Kind != StreamKind.Audio),
                Segments = manifest.Segments,
                Protection = manifest.Protection,
                Container = manifest.Variants.FirstOrDefault()?.Container
            });
        }

        var picture = videos[0].Manifest;
        var assembled = new MediaManifest
        {
            SourceUrl = url,
            Kind = ManifestKind.Hls,
            IsMultiVariant = true,
            IsLive = found.Any(f => f.Manifest.IsLive),
            TotalDuration = picture.TotalDuration,
            Protection = found.Select(f => f.Manifest.Protection).Max(),
            Title = main.Title
        };
        assembled.Variants.AddRange(variants);
        return assembled;
    }

    private static async Task<TrackKind> ClassifyAsync(
        SegmentDownloader downloader, string playlistUrl, MediaManifest manifest, CancellationToken ct)
    {
        var segments = manifest.Segments;
        // fMP4 says it in the init segment; TS says it in the first media segment.
        var sample = segments.FirstOrDefault(s => s.IsInitialisation) ?? segments.FirstOrDefault();
        if (sample is not null)
        {
            try
            {
                var bytes = await downloader.FetchSegmentAsync(sample, ct).ConfigureAwait(false);
                var kind = TrackSniffer.Classify(bytes);
                if (kind != TrackKind.Unknown) return kind;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ProtectedContentException) { throw; }
            catch
            {
                // Fall back to the folder name.
            }
        }
        var byName = TrackSniffer.FromUrl(playlistUrl);
        return byName == TrackKind.Unknown ? TrackKind.Video : byName;
    }
}
