using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sluice.Media;

/// <summary>
/// MPEG-DASH manifest parser. Covers SegmentTemplate (with and without SegmentTimeline),
/// SegmentList, and SegmentBase with an index range, which between them account for very
/// nearly everything served in the wild.
/// </summary>
public static class DashParser
{
    public static bool LooksLikeDash(string text)
    {
        var head = text.TrimStart();
        return head.StartsWith("<?xml", StringComparison.Ordinal) || head.StartsWith("<MPD", StringComparison.Ordinal)
            ? head.Contains("<MPD", StringComparison.Ordinal)
            : false;
    }

    public static MediaManifest Parse(string xml, string sourceUrl)
    {
        var doc = XDocument.Parse(xml);
        var mpd = doc.Root ?? throw new InvalidDataException("Empty MPD.");
        XNamespace ns = mpd.Name.Namespace;

        // A DRM-protected MPD is refused outright: there is nothing useful to show the user.
        var protectionNames = mpd.Descendants(ns + "ContentProtection")
            .SelectMany(e => e.Attributes().Select(a => a.Value))
            .ToArray();
        if (DrmGuard.Identify(protectionNames) is { } drm)
            throw new ProtectedContentException(drm);
        if (protectionNames.Length > 0)
            throw new ProtectedContentException("an unidentified DRM system");

        bool isLive = (string?)mpd.Attribute("type") == "dynamic";
        double? duration = ParseIsoDuration((string?)mpd.Attribute("mediaPresentationDuration"));

        string manifestBase = CombineBase(sourceUrl, (string?)mpd.Element(ns + "BaseURL"));
        var variants = new List<MediaVariant>();

        foreach (var period in mpd.Descendants(ns + "Period"))
        {
            string periodBase = CombineBase(manifestBase, (string?)period.Element(ns + "BaseURL"));

            foreach (var set in period.Elements(ns + "AdaptationSet"))
            {
                string setBase = CombineBase(periodBase, (string?)set.Element(ns + "BaseURL"));
                var kind = KindOf(set, ns);
                var language = (string?)set.Attribute("lang");

                foreach (var rep in set.Elements(ns + "Representation"))
                {
                    string repBase = CombineBase(setBase, (string?)rep.Element(ns + "BaseURL"));
                    var segments = BuildSegments(rep, set, ns, repBase, duration);
                    if (segments.Count == 0) continue;

                    variants.Add(new MediaVariant
                    {
                        Segments = segments,
                        // For DASH the "url" is the manifest: segments are carried alongside.
                        Url = sourceUrl,
                        Kind = kind,
                        Width = Int((string?)rep.Attribute("width") ?? (string?)set.Attribute("width")),
                        Height = Int((string?)rep.Attribute("height") ?? (string?)set.Attribute("height")),
                        Bandwidth = Long((string?)rep.Attribute("bandwidth")),
                        FrameRate = Frames((string?)rep.Attribute("frameRate") ?? (string?)set.Attribute("frameRate")),
                        Codecs = (string?)rep.Attribute("codecs") ?? (string?)set.Attribute("codecs"),
                        Language = language,
                        Name = (string?)rep.Attribute("id"),
                        Container = ContainerFor(
                            (string?)rep.Attribute("mimeType") ?? (string?)set.Attribute("mimeType")),
                        Protection = ProtectionKind.None
                    });
                }
            }
        }

        return new MediaManifest
        {
            SourceUrl = sourceUrl,
            Kind = ManifestKind.Dash,
            IsMultiVariant = true,
            IsLive = isLive,
            TotalDuration = duration,
            Variants = variants
        };
    }

    // ---- segments ----------------------------------------------------------

    private static List<MediaSegment> BuildSegments(
        XElement rep, XElement set, XNamespace ns, string baseUrl, double? totalDuration)
    {
        var template = rep.Element(ns + "SegmentTemplate") ?? set.Element(ns + "SegmentTemplate");
        if (template is not null) return FromTemplate(rep, template, ns, baseUrl, totalDuration);

        var list = rep.Element(ns + "SegmentList") ?? set.Element(ns + "SegmentList");
        if (list is not null) return FromList(list, ns, baseUrl);

        // SegmentBase, or a plain BaseURL: one self-contained file.
        return new List<MediaSegment>
        {
            new() { Url = baseUrl, Duration = totalDuration ?? 0 }
        };
    }

    private static List<MediaSegment> FromTemplate(
        XElement rep, XElement template, XNamespace ns, string baseUrl, double? totalDuration)
    {
        var segments = new List<MediaSegment>();
        string id = (string?)rep.Attribute("id") ?? "";
        string bandwidth = (string?)rep.Attribute("bandwidth") ?? "";
        long timescale = Long((string?)template.Attribute("timescale")) ?? 1;
        long startNumber = Long((string?)template.Attribute("startNumber")) ?? 1;

        if ((string?)template.Attribute("initialization") is { } init)
        {
            segments.Add(new MediaSegment
            {
                Url = HlsParser.Resolve(baseUrl, Substitute(init, id, bandwidth, startNumber, 0)),
                IsInitialisation = true,
                SequenceNumber = -1
            });
        }

        string? media = (string?)template.Attribute("media");
        if (media is null) return segments;

        var timeline = template.Element(ns + "SegmentTimeline");
        if (timeline is not null)
        {
            long time = 0;
            long number = startNumber;
            foreach (var s in timeline.Elements(ns + "S"))
            {
                if (Long((string?)s.Attribute("t")) is long t) time = t;
                long d = Long((string?)s.Attribute("d")) ?? 0;
                long repeat = Long((string?)s.Attribute("r")) ?? 0;

                for (long i = 0; i <= repeat; i++)
                {
                    segments.Add(new MediaSegment
                    {
                        Url = HlsParser.Resolve(baseUrl, Substitute(media, id, bandwidth, number, time)),
                        Duration = timescale > 0 ? d / (double)timescale : 0,
                        SequenceNumber = number
                    });
                    time += d;
                    number++;
                }
            }
            return segments;
        }

        // No timeline: a fixed segment duration, so the count comes from the total.
        long segDuration = Long((string?)template.Attribute("duration")) ?? 0;
        if (segDuration <= 0 || totalDuration is not double total) return segments;

        double seconds = segDuration / (double)timescale;
        int count = (int)Math.Ceiling(total / Math.Max(seconds, 0.001));
        for (int i = 0; i < count; i++)
        {
            long number = startNumber + i;
            segments.Add(new MediaSegment
            {
                Url = HlsParser.Resolve(baseUrl, Substitute(media, id, bandwidth, number, i * segDuration)),
                Duration = seconds,
                SequenceNumber = number
            });
        }
        return segments;
    }

    private static List<MediaSegment> FromList(XElement list, XNamespace ns, string baseUrl)
    {
        var segments = new List<MediaSegment>();

        if (list.Element(ns + "Initialization") is { } init &&
            (string?)init.Attribute("sourceURL") is { } initUrl)
        {
            segments.Add(new MediaSegment
            {
                Url = HlsParser.Resolve(baseUrl, initUrl),
                IsInitialisation = true,
                SequenceNumber = -1
            });
        }

        long number = 0;
        foreach (var url in list.Elements(ns + "SegmentURL"))
        {
            var media = (string?)url.Attribute("media");
            if (media is null) continue;
            segments.Add(new MediaSegment
            {
                Url = HlsParser.Resolve(baseUrl, media),
                SequenceNumber = number++
            });
        }
        return segments;
    }

    /// <summary>
    /// $Number$, $Time$, $RepresentationID$, $Bandwidth$, and the printf-style padded forms
    /// such as $Number%05d$.
    /// </summary>
    internal static string Substitute(
        string pattern, string id, string bandwidth, long number, long time)
    {
        // $$ escapes a literal dollar and has no closing $, so it is its own alternative.
        return Regex.Replace(pattern, @"\$\$|\$(\w+)(?:%0(\d+)d)?\$", match =>
        {
            if (match.Value == "$$") return "$";
            var name = match.Groups[1].Value;

            string raw = name switch
            {
                "Number" => number.ToString(CultureInfo.InvariantCulture),
                "Time" => time.ToString(CultureInfo.InvariantCulture),
                "RepresentationID" => id,
                "Bandwidth" => bandwidth,
                _ => match.Value
            };

            if (match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out int width))
                raw = raw.PadLeft(width, '0');
            return raw;
        });
    }

    // ---- helpers -----------------------------------------------------------

    private static StreamKind KindOf(XElement set, XNamespace ns)
    {
        string probe = ((string?)set.Attribute("contentType")
                        ?? (string?)set.Attribute("mimeType")
                        ?? (string?)set.Elements(ns + "Representation").FirstOrDefault()?.Attribute("mimeType")
                        ?? "").ToLowerInvariant();

        if (probe.Contains("audio")) return StreamKind.Audio;
        if (probe.Contains("text") || probe.Contains("ttml") || probe.Contains("vtt"))
            return StreamKind.Subtitles;
        return StreamKind.Video;
    }

    private static string? ContainerFor(string? mimeType) => mimeType switch
    {
        not null when mimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase) => "mp4",
        not null when mimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) => "webm",
        not null when mimeType.Contains("mp2t", StringComparison.OrdinalIgnoreCase) => "ts",
        _ => null
    };

    private static string CombineBase(string current, string? child) =>
        string.IsNullOrWhiteSpace(child) ? current : HlsParser.Resolve(current, child.Trim());

    internal static double? ParseIsoDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var m = Regex.Match(value,
            @"^P(?:(\d+)Y)?(?:(\d+)M)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:([\d.]+)S)?)?$");
        if (!m.Success) return null;

        double Part(int i) =>
            m.Groups[i].Success
                ? double.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture)
                : 0;

        return Part(1) * 31557600 + Part(2) * 2629800 + Part(3) * 86400
             + Part(4) * 3600 + Part(5) * 60 + Part(6);
    }

    private static int? Int(string? v) => HlsParser.ParseInt(v);
    private static long? Long(string? v) => HlsParser.ParseLong(v);

    private static double? Frames(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Contains('/'))
        {
            var bits = value.Split('/');
            if (bits.Length == 2 &&
                double.TryParse(bits[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
                double.TryParse(bits[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                d != 0)
                return n / d;
            return null;
        }
        return HlsParser.ParseDouble(value);
    }
}
