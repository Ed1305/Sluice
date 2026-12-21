namespace Sluice.Media;

public enum StreamKind { Video, Audio, Subtitles, Muxed }

public enum ManifestKind { Hls, Dash, ProgressiveFile }

/// <summary>How a stream is protected, if at all.</summary>
public enum ProtectionKind
{
    /// <summary>No encryption.</summary>
    None,

    /// <summary>
    /// Plain HLS AES-128. The key is served openly to any client over HTTPS; this is
    /// ordinary delivery encryption, part of the HLS spec, not an access-control system.
    /// </summary>
    Aes128,

    /// <summary>
    /// Widevine, PlayReady, FairPlay, or SAMPLE-AES tied to one of them. This is DRM.
    /// Sluice detects it and refuses — see <see cref="DrmGuard"/>.
    /// </summary>
    Drm
}

public sealed class EncryptionInfo
{
    public ProtectionKind Kind { get; init; } = ProtectionKind.None;
    public string? KeyUri { get; init; }
    public byte[]? Iv { get; init; }
    public string? Method { get; init; }
    public string? KeyFormat { get; init; }
    public string? SchemeName { get; init; }
}

public sealed class MediaSegment
{
    public required string Url { get; init; }
    public double Duration { get; init; }
    public long? ByteRangeOffset { get; init; }
    public long? ByteRangeLength { get; init; }

    /// <summary>Initialisation segment (fMP4 #EXT-X-MAP or DASH initialization).</summary>
    public bool IsInitialisation { get; init; }

    public EncryptionInfo? Encryption { get; init; }

    /// <summary>Media sequence number, used to derive the AES-128 IV when none is given.</summary>
    public long SequenceNumber { get; init; }
}

/// <summary>One selectable rendition: a quality of video, or an audio track.</summary>
public sealed class MediaVariant
{
    public required string Url { get; init; }
    public StreamKind Kind { get; init; } = StreamKind.Muxed;

    public int? Width { get; init; }
    public int? Height { get; init; }
    public long? Bandwidth { get; init; }
    public double? FrameRate { get; init; }
    public string? Codecs { get; init; }
    public string? Language { get; init; }
    public string? Name { get; init; }

    /// <summary>HLS AUDIO group this video rendition expects to be paired with.</summary>
    public string? AudioGroupId { get; init; }
    public string? GroupId { get; init; }
    public bool IsDefault { get; init; }

    public ProtectionKind Protection { get; init; } = ProtectionKind.None;

    /// <summary>Container hint for the output file, from the codecs or segment extension.</summary>
    public string? Container { get; init; }

    /// <summary>
    /// The segment list, when the manifest format carries it with the variant (DASH) rather
    /// than behind a second fetch (HLS). Null means "fetch this variant's URL to find out".
    /// </summary>
    public IReadOnlyList<MediaSegment>? Segments { get; init; }

    public string QualityLabel =>
        Height is int h ? $"{h}p" + (FrameRate is > 50 ? $"{Math.Round(FrameRate.Value)}" : "")
        : Bandwidth is long b ? $"{b / 1000} kbps"
        : Name ?? "unknown";

    public override string ToString() =>
        $"{Kind} {QualityLabel}" + (Language is { Length: > 0 } l ? $" [{l}]" : "");
}

public sealed class MediaManifest
{
    public required string SourceUrl { get; init; }
    public ManifestKind Kind { get; init; }
    public string? Title { get; set; }

    /// <summary>True for an HLS master playlist or a DASH MPD: variants need resolving.</summary>
    public bool IsMultiVariant { get; init; }

    public bool IsLive { get; init; }
    public double? TotalDuration { get; init; }

    public List<MediaVariant> Variants { get; init; } = new();

    /// <summary>Populated for a single media playlist rather than a master.</summary>
    public List<MediaSegment> Segments { get; init; } = new();

    public ProtectionKind Protection { get; init; } = ProtectionKind.None;

    public IEnumerable<MediaVariant> Video =>
        Variants.Where(v => v.Kind is StreamKind.Video or StreamKind.Muxed);

    public IEnumerable<MediaVariant> Audio => Variants.Where(v => v.Kind == StreamKind.Audio);
}

/// <summary>Raised when a stream is protected by a DRM system Sluice will not touch.</summary>
public sealed class ProtectedContentException : Exception
{
    public string System { get; }

    public ProtectedContentException(string system)
        : base($"This stream is protected by {system}. Sluice does not remove DRM, so it " +
               "cannot download it. Use the service's own offline download feature instead.")
        => System = system;
}
