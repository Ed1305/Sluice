namespace Sluice.Media;

public sealed class StreamChoice
{
    public required MediaVariant Video { get; init; }
    public MediaVariant? Audio { get; init; }

    /// <summary>True when video and audio are separate and must be muxed after download.</summary>
    public bool NeedsMux => Audio is not null;

    public string Label => Video.QualityLabel;
}

public static class StreamSelector
{
    /// <summary>
    /// The qualities to show in the panel: one entry per distinct height, keeping the
    /// highest-bandwidth rendition of each. Showing eight near-identical 1080p variants is
    /// how a quality menu becomes useless.
    /// </summary>
    public static IReadOnlyList<MediaVariant> OfferedQualities(MediaManifest manifest)
    {
        var video = manifest.Video.ToList();
        if (video.Count == 0) return video;

        return video
            .GroupBy(v => v.Height ?? (int)((v.Bandwidth ?? 0) / 1000))
            .Select(g => g.OrderByDescending(v => v.Bandwidth ?? 0).First())
            .OrderByDescending(v => v.Height ?? 0)
            .ThenByDescending(v => v.Bandwidth ?? 0)
            .ToList();
    }

    /// <summary>Pair a chosen video rendition with the audio it expects.</summary>
    public static StreamChoice Pair(MediaManifest manifest, MediaVariant video)
    {
        // A muxed rendition already carries its audio.
        if (video.Kind == StreamKind.Muxed) return new StreamChoice { Video = video };

        var audio = manifest.Audio.ToList();
        if (audio.Count == 0) return new StreamChoice { Video = video };

        // HLS: the video rendition names the AUDIO group it belongs with.
        if (video.AudioGroupId is { Length: > 0 } group)
        {
            var inGroup = audio.Where(a => a.GroupId == group).ToList();
            if (inGroup.Count > 0)
                return new StreamChoice
                {
                    Video = video,
                    Audio = inGroup.FirstOrDefault(a => a.IsDefault) ?? inGroup[0]
                };
        }

        // DASH, or HLS without a group: the default track, else the fattest one.
        var best = audio.FirstOrDefault(a => a.IsDefault)
                   ?? audio.OrderByDescending(a => a.Bandwidth ?? 0).First();

        return new StreamChoice { Video = video, Audio = best };
    }

    public static StreamChoice Best(MediaManifest manifest)
    {
        var video = OfferedQualities(manifest).FirstOrDefault()
            ?? throw new InvalidOperationException("This manifest has no video renditions.");
        return Pair(manifest, video);
    }
}
