using System.Text.Json.Serialization;

namespace Sluice.Ipc;

/// <summary>
/// The only messages the browser side is allowed to send: "add" for an ordinary file, and
/// "media" for a detected video stream whose manifest the app will parse itself.
///
/// Note what is absent: no save path, no command to run, no overwrite flag. The app decides
/// where files land, from its own settings. Anything the extension could be tricked into
/// forwarding is therefore limited to a URL and some request headers.
///
/// Manifest parsing deliberately stays in the app rather than the extension: one tested
/// implementation, in a place where a DRM check cannot be bypassed by editing page script.
/// </summary>
public sealed class AddDownloadMessage
{
    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("action")] public string Action { get; set; } = "add";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("referrer")] public string? Referrer { get; set; }
    [JsonPropertyName("userAgent")] public string? UserAgent { get; set; }
    [JsonPropertyName("cookies")] public string? Cookies { get; set; }
    [JsonPropertyName("fileName")] public string? FileName { get; set; }
    [JsonPropertyName("sizeHint")] public long? SizeHint { get; set; }

    /// <summary>Page title, used to name a downloaded video sensibly.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }

    /// <summary>Set by the extension when it detected an HLS or DASH manifest.</summary>
    [JsonPropertyName("streamKind")] public string? StreamKind { get; set; }

    /// <summary>
    /// Request headers the page's player sent for this URL (Referer, Origin, Accept,
    /// Authorization, X-...), so the app can ask for it the same way. Request headers only:
    /// nothing here can name a path, a program or an action.
    /// </summary>
    [JsonPropertyName("headers")] public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Other playlists the same player loaded (for example its picture playlist when
    /// <see cref="Url"/> is its sound playlist). http(s) URLs only.
    /// </summary>
    [JsonPropertyName("companions")] public List<string>? Companions { get; set; }

    public const int MaxCompanions = 16;
    public const int MaxHeaders = 32;
    public const int MaxHeaderValueLength = 8192;

    public bool IsMedia => string.Equals(Action, "media", StringComparison.Ordinal);

    public bool IsValid(out string reason)
    {
        if (Version != 1) { reason = "unsupported version"; return false; }
        if (!string.Equals(Action, "add", StringComparison.Ordinal) &&
            !string.Equals(Action, "media", StringComparison.Ordinal))
        {
            reason = "only the 'add' and 'media' actions are accepted";
            return false;
        }
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri))
        {
            reason = "url is not absolute";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            reason = "only http and https are accepted";
            return false;
        }
        if (Companions is { } companions)
        {
            if (companions.Count > MaxCompanions)
            {
                reason = "too many companion streams";
                return false;
            }
            foreach (var companion in companions)
            {
                if (!Uri.TryCreate(companion, UriKind.Absolute, out var c) ||
                    (c.Scheme != Uri.UriSchemeHttp && c.Scheme != Uri.UriSchemeHttps))
                {
                    reason = "companion streams must be http or https";
                    return false;
                }
            }
        }
        if (Headers is { } headers)
        {
            if (headers.Count > MaxHeaders)
            {
                reason = "too many headers";
                return false;
            }
            foreach (var (name, value) in headers)
            {
                if (!IsHeaderName(name) || value is null || value.Length > MaxHeaderValueLength ||
                    value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                {
                    reason = "malformed header";
                    return false;
                }
            }
        }
        reason = "";
        return true;
    }

    /// <summary>An HTTP token (RFC 9110), at most 64 characters.</summary>
    internal static bool IsHeaderName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64) return false;
        foreach (char c in name)
        {
            bool ok = char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0;
            if (!ok) return false;
        }
        return true;
    }
}

public static class IpcNames
{
    /// <summary>Local pipe between the native-messaging bridge and the running app.</summary>
    public const string Pipe = "sluice.ipc";

    /// <summary>Single-instance guard for the app itself.</summary>
    public const string InstanceMutex = @"Local\Sluice.SingleInstance";
}
