using System.Text;

namespace Sluice.Engine;

public static class FileNames
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    /// <summary>Content-Disposition first, then the URL path, then a dated fallback.</summary>
    public static string FromResponse(HttpResponseMessage response, string url)
    {
        var cd = response.Content.Headers.ContentDisposition;
        string? name = cd?.FileNameStar ?? cd?.FileName;

        if (string.IsNullOrWhiteSpace(name))
        {
            // Some servers send a raw, unquoted Content-Disposition the parser rejects.
            if (response.Content.Headers.TryGetValues("Content-Disposition", out var raw))
                name = FromRawDisposition(string.Join(";", raw));
        }

        if (string.IsNullOrWhiteSpace(name)) name = FromUrl(url);

        // ContentDispositionHeaderValue.FileName hands back the raw quoted-string, quotes
        // included. On Windows the quotes are invalid filename characters and would be
        // mangled to underscores; on Linux they would survive into the name verbatim.
        return Sanitize(Unquote(name));
    }

    internal static string? FromRawDisposition(string header)
    {
        foreach (var part in header.Split(';'))
        {
            var p = part.Trim();
            int eq = p.IndexOf('=');
            if (eq < 0) continue;
            var key = p[..eq].Trim().ToLowerInvariant();
            var value = p[(eq + 1)..].Trim().Trim('"');
            if (key == "filename*")
            {
                int tick = value.LastIndexOf('\'');
                if (tick >= 0 && tick + 1 < value.Length) value = value[(tick + 1)..];
                return Uri.UnescapeDataString(value);
            }
            if (key == "filename") return value;
        }
        return null;
    }

    public static string FromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var last = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last))
                return Uri.UnescapeDataString(last);
        }
        catch { /* fall through */ }
        return $"download-{DateTime.Now:yyyyMMdd-HHmmss}";
    }

    internal static string Unquote(string value)
    {
        var v = value.Trim();
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1];
        return v.Trim();
    }

    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) sb.Append(Array.IndexOf(Invalid, c) >= 0 ? '_' : c);
        var cleaned = sb.ToString().Trim().Trim('.');
        if (cleaned.Length == 0) cleaned = "download";
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }

    /// <summary>"report.pdf" taken -> "report (1).pdf".</summary>
    public static string EnsureUnique(string folder, string fileName)
    {
        string candidate = Path.Combine(folder, fileName);
        if (!File.Exists(candidate) && !File.Exists(candidate + ".part")) return fileName;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10_000; i++)
        {
            string attempt = $"{stem} ({i}){ext}";
            string full = Path.Combine(folder, attempt);
            if (!File.Exists(full) && !File.Exists(full + ".part")) return attempt;
        }
        return $"{stem}-{Guid.NewGuid():N}{ext}";
    }
}
