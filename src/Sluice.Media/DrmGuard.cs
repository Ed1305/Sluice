namespace Sluice.Media;

/// <summary>
/// Decides whether a stream is protected by a DRM system.
///
/// The line Sluice draws:
///   * plain HLS AES-128 -- supported. The key is served openly to any client that asks;
///     it is delivery encryption from the HLS spec, not an access-control system, and
///     every open-source HLS tool handles it.
///   * Widevine, PlayReady, FairPlay, ClearKey, SAMPLE-AES tied to any of them -- refused.
///     These are access-control systems and circumventing them is unlawful in most places.
///     This is also where IDM stops.
/// </summary>
public static class DrmGuard
{
    private static readonly (string Needle, string Name)[] Systems =
    {
        ("com.widevine", "Widevine"),
        ("widevine", "Widevine"),
        ("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed", "Widevine"),
        ("com.microsoft.playready", "PlayReady"),
        ("playready", "PlayReady"),
        ("9a04f079-9840-4286-ab92-e65be0885f95", "PlayReady"),
        ("com.apple.streamingkeydelivery", "FairPlay"),
        ("fairplay", "FairPlay"),
        ("skd://", "FairPlay"),
        ("org.w3.clearkey", "ClearKey DRM"),
        ("urn:uuid:e2719d58-a985-b3c9-781a-b030af78d30e", "ClearKey DRM"),
        ("marlin", "Marlin"),
        ("com.adobe.primetime", "Adobe Primetime"),
    };

    /// <summary>Returns the DRM system's name, or null if the text names none.</summary>
    public static string? Identify(params string?[] fields)
    {
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;
            var text = field.ToLowerInvariant();
            foreach (var (needle, name) in Systems)
                if (text.Contains(needle, StringComparison.Ordinal))
                    return name;
        }
        return null;
    }

    /// <summary>
    /// Classify an HLS #EXT-X-KEY. SAMPLE-AES is treated as DRM: in practice it is only
    /// ever used with FairPlay or Widevine, never for plain delivery encryption.
    /// </summary>
    public static (ProtectionKind Kind, string? System) ClassifyHlsKey(
        string? method, string? keyFormat, string? keyUri)
    {
        if (string.IsNullOrWhiteSpace(method) ||
            method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            return (ProtectionKind.None, null);

        var named = Identify(keyFormat, keyUri);
        if (named is not null) return (ProtectionKind.Drm, named);

        if (method.StartsWith("SAMPLE-AES", StringComparison.OrdinalIgnoreCase))
            return (ProtectionKind.Drm, "SAMPLE-AES");

        if (method.Equals("AES-128", StringComparison.OrdinalIgnoreCase))
            return (ProtectionKind.Aes128, null);

        // An unrecognised method is treated as protected rather than guessed at.
        return (ProtectionKind.Drm, method);
    }

    public static void ThrowIfProtected(ProtectionKind kind, string? system)
    {
        if (kind == ProtectionKind.Drm)
            throw new ProtectedContentException(system ?? "an unsupported encryption scheme");
    }
}
