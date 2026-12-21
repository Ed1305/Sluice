using System.Globalization;
using System.Text;

namespace Sluice.Media;

/// <summary>
/// HLS playlist parser (RFC 8216). Handles master playlists, media playlists, fMP4
/// initialisation segments, byte-range segments and AES-128 keys.
/// </summary>
public static class HlsParser
{
    public static bool LooksLikeHls(string text) =>
        text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal);

    public static MediaManifest Parse(string text, string sourceUrl)
    {
        var lines = Normalise(text);
        bool isMaster = lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal));
        return isMaster ? ParseMaster(lines, sourceUrl) : ParseMedia(lines, sourceUrl);
    }

    private static List<string> Normalise(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

    // ---- master playlist ---------------------------------------------------

    private static MediaManifest ParseMaster(List<string> lines, string sourceUrl)
    {
        var variants = new List<MediaVariant>();
        var protection = ProtectionKind.None;
        string? drmSystem = null;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            if (line.StartsWith("#EXT-X-SESSION-KEY", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(After(line));
                var (kind, system) = DrmGuard.ClassifyHlsKey(
                    attrs.GetValueOrDefault("METHOD"),
                    attrs.GetValueOrDefault("KEYFORMAT"),
                    attrs.GetValueOrDefault("URI"));
                if (kind == ProtectionKind.Drm) { protection = kind; drmSystem = system; }
                else if (kind == ProtectionKind.Aes128 && protection == ProtectionKind.None)
                    protection = kind;
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(After(line));
                var uri = attrs.GetValueOrDefault("URI");
                if (string.IsNullOrWhiteSpace(uri)) continue;     // muxed into the video

                var type = attrs.GetValueOrDefault("TYPE") ?? "AUDIO";
                variants.Add(new MediaVariant
                {
                    Url = Resolve(sourceUrl, uri),
                    Kind = type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase) ? StreamKind.Audio
                         : type.Equals("SUBTITLES", StringComparison.OrdinalIgnoreCase) ? StreamKind.Subtitles
                         : StreamKind.Video,
                    GroupId = attrs.GetValueOrDefault("GROUP-ID"),
                    Name = attrs.GetValueOrDefault("NAME"),
                    Language = attrs.GetValueOrDefault("LANGUAGE"),
                    IsDefault = string.Equals(
                        attrs.GetValueOrDefault("DEFAULT"), "YES", StringComparison.OrdinalIgnoreCase),
                    Codecs = attrs.GetValueOrDefault("CODECS")
                });
                continue;
            }

            if (!line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;

            var info = ParseAttributes(After(line));
            var url = NextUri(lines, i);
            if (url is null) continue;

            (int? width, int? height) = ParseResolution(info.GetValueOrDefault("RESOLUTION"));
            var codecs = info.GetValueOrDefault("CODECS");

            variants.Add(new MediaVariant
            {
                Url = Resolve(sourceUrl, url),
                // A rendition whose codecs are all audio has no picture: offering it as a
                // "quality" gives a file that plays sound only.
                Kind = height is null && IsAudioOnly(codecs) ? StreamKind.Audio : StreamKind.Video,
                Width = width,
                Height = height,
                Bandwidth = ParseLong(info.GetValueOrDefault("BANDWIDTH")),
                FrameRate = ParseDouble(info.GetValueOrDefault("FRAME-RATE")),
                Codecs = info.GetValueOrDefault("CODECS"),
                AudioGroupId = info.GetValueOrDefault("AUDIO"),
                Protection = protection
            });
        }

        return new MediaManifest
        {
            SourceUrl = sourceUrl,
            Kind = ManifestKind.Hls,
            IsMultiVariant = true,
            Variants = variants,
            Protection = protection
        };
    }

    // ---- media playlist ----------------------------------------------------

    private static MediaManifest ParseMedia(List<string> lines, string sourceUrl)
    {
        var segments = new List<MediaSegment>();
        EncryptionInfo? key = null;
        var protection = ProtectionKind.None;
        string? drmSystem = null;

        double pendingDuration = 0;
        long? pendingOffset = null, pendingLength = null;
        long sequence = 0;
        long nextOffset = 0;
        bool endList = false;
        double total = 0;

        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE", StringComparison.Ordinal))
            {
                sequence = ParseLong(After(line)) ?? 0;
                continue;
            }

            if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                endList = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(After(line));
                var method = attrs.GetValueOrDefault("METHOD");
                var keyFormat = attrs.GetValueOrDefault("KEYFORMAT");
                var keyUri = attrs.GetValueOrDefault("URI");

                var (kind, system) = DrmGuard.ClassifyHlsKey(method, keyFormat, keyUri);
                if (kind == ProtectionKind.Drm) { protection = kind; drmSystem = system; }
                else if (kind == ProtectionKind.Aes128) protection = ProtectionKind.Aes128;

                key = kind == ProtectionKind.None ? null : new EncryptionInfo
                {
                    Kind = kind,
                    Method = method,
                    KeyFormat = keyFormat,
                    KeyUri = keyUri is { Length: > 0 } ? Resolve(sourceUrl, keyUri) : null,
                    Iv = ParseHex(attrs.GetValueOrDefault("IV")),
                    SchemeName = system
                };
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(After(line));
                var uri = attrs.GetValueOrDefault("URI");
                if (uri is null) continue;
                (long? off, long? len) = ParseByteRange(attrs.GetValueOrDefault("BYTERANGE"), 0);
                segments.Add(new MediaSegment
                {
                    Url = Resolve(sourceUrl, uri),
                    IsInitialisation = true,
                    ByteRangeOffset = off,
                    ByteRangeLength = len,
                    Encryption = key,
                    SequenceNumber = -1
                });
                continue;
            }

            if (line.StartsWith("#EXTINF", StringComparison.Ordinal))
            {
                var value = After(line).Split(',')[0];
                pendingDuration = ParseDouble(value) ?? 0;
                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal))
            {
                (pendingOffset, pendingLength) = ParseByteRange(After(line), nextOffset);
                continue;
            }

            if (line.StartsWith('#')) continue;      // any other tag or comment

            segments.Add(new MediaSegment
            {
                Url = Resolve(sourceUrl, line),
                Duration = pendingDuration,
                ByteRangeOffset = pendingOffset,
                ByteRangeLength = pendingLength,
                Encryption = key,
                SequenceNumber = sequence
            });

            total += pendingDuration;
            sequence++;
            if (pendingOffset is long o && pendingLength is long l) nextOffset = o + l;
            pendingDuration = 0;
            pendingOffset = null;
            pendingLength = null;
        }

        if (protection == ProtectionKind.Drm)
            DrmGuard.ThrowIfProtected(protection, drmSystem);

        return new MediaManifest
        {
            SourceUrl = sourceUrl,
            Kind = ManifestKind.Hls,
            IsMultiVariant = false,
            IsLive = !endList,
            TotalDuration = total > 0 ? total : null,
            Segments = segments,
            Protection = protection,
            // A media playlist is already one concrete rendition. Representing it as a
            // variant means the selector and the download path do not need a special case.
            Variants =
            {
                new MediaVariant
                {
                    Url = sourceUrl,
                    Kind = StreamKind.Muxed,
                    Segments = segments,
                    Protection = protection,
                    Container = segments.Any(x => x.Url.Contains(".ts", StringComparison.OrdinalIgnoreCase))
                        ? "ts" : "mp4"
                }
            }
        };
    }

    // ---- helpers -----------------------------------------------------------

    private static string After(string line)
    {
        int colon = line.IndexOf(':');
        return colon >= 0 ? line[(colon + 1)..] : "";
    }

    private static string? NextUri(List<string> lines, int index)
    {
        for (int i = index + 1; i < lines.Count; i++)
            if (!lines[i].StartsWith('#')) return lines[i];
        return null;
    }

    /// <summary>
    /// Split a comma-separated attribute list, respecting quoted values -- CODECS almost
    /// always contains a comma inside its quotes, and a naive Split(',') corrupts it.
    /// </summary>
    internal static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var token = new StringBuilder();
        bool quoted = false;

        void Flush()
        {
            var part = token.ToString().Trim();
            token.Clear();
            if (part.Length == 0) return;
            int eq = part.IndexOf('=');
            if (eq <= 0) return;
            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim().Trim('"');
            result[key] = value;
        }

        foreach (char c in text)
        {
            if (c == '"') { quoted = !quoted; token.Append(c); }
            else if (c == ',' && !quoted) Flush();
            else token.Append(c);
        }
        Flush();
        return result;
    }

    internal static (int?, int?) ParseResolution(string? value)
    {
        if (value is null) return (null, null);
        var bits = value.Split('x', 'X');
        if (bits.Length != 2) return (null, null);
        return (ParseInt(bits[0]), ParseInt(bits[1]));
    }

    internal static (long?, long?) ParseByteRange(string? value, long defaultOffset)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, null);
        var bits = value.Split('@');
        long? length = ParseLong(bits[0]);
        long? offset = bits.Length > 1 ? ParseLong(bits[1]) : defaultOffset;
        return (offset, length);
    }

    internal static byte[]? ParseHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("0X", StringComparison.Ordinal))
            text = text[2..];
        if (text.Length % 2 != 0) return null;
        try { return Convert.FromHexString(text); } catch { return null; }
    }

    internal static int? ParseInt(string? v) =>
        int.TryParse(v?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : null;

    internal static long? ParseLong(string? v) =>
        long.TryParse(v?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long r) ? r : null;

    internal static double? ParseDouble(string? v) =>
        double.TryParse(v?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ? r : null;

    /// <summary>Resolve a possibly relative playlist URI against the playlist's own URL.</summary>
    public static string Resolve(string baseUrl, string reference)
    {
        if (Uri.TryCreate(reference, UriKind.Absolute, out var absolute)) return absolute.ToString();
        return Uri.TryCreate(new Uri(baseUrl), reference, out var combined)
            ? combined.ToString()
            : reference;
    }

    private static readonly string[] AudioCodecs =
        { "mp4a", "ac-3", "ec-3", "ac-4", "opus", "flac", "mp3", "alac", "dtsc", "dtse", "dtsh", "vorbis" };

    /// <summary>True when every codec listed is an audio codec.</summary>
    internal static bool IsAudioOnly(string? codecs)
    {
        if (string.IsNullOrWhiteSpace(codecs)) return false;
        var list = codecs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return list.Length > 0 && list.All(c =>
            AudioCodecs.Any(a => c.StartsWith(a, StringComparison.OrdinalIgnoreCase)));
    }
}
