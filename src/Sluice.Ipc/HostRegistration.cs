using System.Text.Json;

namespace Sluice.Ipc;

/// <summary>
/// The rules for keeping the browser's link to Sluice.Bridge alive.
///
/// Chrome finds the bridge through a registry value that names a host manifest file. That
/// file used to be written next to the app, in dist\app, and build.ps1 clears dist\app on
/// every build, so after a rebuild the registry pointed at a file that no longer existed and
/// the extension got "Specified native messaging host not found". The manifest now lives in
/// a folder no build touches, and the app checks the link each time it starts.
///
/// Pure logic, no registry access, so it can be tested anywhere.
/// </summary>
public static class HostRegistration
{
    public const string HostName = "com.sluice.bridge";

    /// <summary>Where Sluice keeps its host manifests: %LOCALAPPDATA%\Sluice\native-host.</summary>
    public static string DefaultManifestFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sluice", "native-host");

    public static string ChromiumManifestJson(string bridgePath, string extensionId) =>
        JsonSerializer.Serialize(new
        {
            name = HostName,
            description = "Sluice native messaging bridge",
            path = bridgePath,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{extensionId}/" }
        }, new JsonSerializerOptions { WriteIndented = true });

    public static string FirefoxManifestJson(string bridgePath, string addonId) =>
        JsonSerializer.Serialize(new
        {
            name = HostName,
            description = "Sluice native messaging bridge",
            path = bridgePath,
            type = "stdio",
            allowed_extensions = new[] { addonId }
        }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>The "path" a host manifest names, or null if it cannot be read.</summary>
    public static string? BridgePathIn(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(manifestJson);
            return doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Should a browser's existing registration be pointed at this copy of Sluice?
    ///
    /// Yes when the file it names is gone (the rebuild case), when the file it names is one
    /// of Sluice's own manifests but names a bridge that is not this one, or when it is
    /// unreadable. No when it names an existing manifest elsewhere (an installed Sluice
    /// wrote it), so a development build never takes over an installed copy's link.
    /// </summary>
    public static bool NeedsRepair(
        string? registeredManifestPath,
        bool registeredFileExists,
        string? bridgeNamedInFile,
        string ownManifestFolder,
        string thisBridgePath,
        bool thisBridgeExists)
    {
        if (!thisBridgeExists) return false;                       // nothing to point at
        if (string.IsNullOrWhiteSpace(registeredManifestPath)) return true;
        if (!registeredFileExists) return true;

        bool ours = IsUnder(registeredManifestPath, ownManifestFolder);
        if (!ours) return false;                                   // someone else's, leave it

        return bridgeNamedInFile is null ||
               !string.Equals(Normalise(bridgeNamedInFile), Normalise(thisBridgePath), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnder(string path, string folder)
    {
        var p = Normalise(path);
        var f = Normalise(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
        return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalise(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
