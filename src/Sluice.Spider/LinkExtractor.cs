using System.Text.RegularExpressions;
using System.Net;

namespace Sluice.Spider;

/// <summary>
/// Pulls links out of HTML.
///
/// Regex rather than a parser because the alternative is a package dependency, and the job
/// here is narrow: find href/src/srcset values. It is deliberately permissive -- a missed
/// link costs one uncrawled page, and a spurious one is dropped by the filters anyway.
/// </summary>
public static partial class LinkExtractor
{
    [GeneratedRegex(
        """(?:href|src|data-src|poster)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))""",
        RegexOptions.IgnoreCase)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex("""srcset\s*=\s*(?:"([^"]*)"|'([^']*)')""", RegexOptions.IgnoreCase)]
    private static partial Regex SrcSetRegex();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    [GeneratedRegex("<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    public static IReadOnlyList<string> Extract(string html, string baseUrl)
    {
        html = CommentRegex().Replace(html, "");

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var value = WebUtility.HtmlDecode(raw.Trim());

            // Nothing navigable lives behind these.
            if (value.Length == 0 || value.StartsWith('#')) return;
            foreach (var scheme in new[] { "javascript:", "mailto:", "tel:", "data:", "blob:", "about:" })
                if (value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return;

            if (!Uri.TryCreate(new Uri(baseUrl), value, out var absolute)) return;
            if (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps) return;

            var normalised = new UriBuilder(absolute) { Fragment = "" }.Uri.ToString();
            if (seen.Add(normalised)) found.Add(normalised);
        }

        foreach (Match m in AttributeRegex().Matches(html))
        {
            Add(m.Groups[1].Success ? m.Groups[1].Value
                : m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Value);
        }

        foreach (Match m in SrcSetRegex().Matches(html))
        {
            var value = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            foreach (var candidate in value.Split(','))
                Add(candidate.Trim().Split(' ')[0]);
        }

        return found;
    }

    public static string? Title(string html)
    {
        var m = TitleRegex().Match(html);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    /// <summary>Extension of a URL's path, lowercase and without the dot.</summary>
    public static string ExtensionOf(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            int dot = path.LastIndexOf('.');
            int slash = path.LastIndexOf('/');
            if (dot <= slash || dot == path.Length - 1) return "";
            return path[(dot + 1)..].ToLowerInvariant();
        }
        catch { return ""; }
    }

    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "html", "htm", "xhtml", "php", "asp", "aspx", "jsp", "cgi", "shtml"
    };

    public static bool LooksLikePage(string url) => PageExtensions.Contains(ExtensionOf(url));
}
