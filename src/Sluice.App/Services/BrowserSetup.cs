using System.Text.Json;
using Microsoft.Win32;
using System.IO;

namespace Sluice.App.Services;

public sealed record BrowserTarget(
    string Name,
    string RegistryKey,
    string[] Executables,
    bool IsFirefox = false);

public sealed record ConnectionResult(
    string Browser, bool Installed, bool Connected, string? Problem);

/// <summary>
/// Registers Sluice as a native-messaging host with every Chromium browser and Firefox on
/// the machine.
///
/// This exists so the user never has to copy an extension ID anywhere. The extension pins
/// its own ID with a public key in its manifest (see tools/make-extension-key.py), so the
/// host manifest can name it up front and this whole step becomes one button.
///
/// Everything is written under HKEY_CURRENT_USER: no administrator rights, and the user can
/// find and remove it.
/// </summary>
public static class BrowserSetup
{
    public const string HostName = "com.sluice.bridge";

    /// <summary>
    /// The extension's permanent ID, derived from the public key in its manifest. If the
    /// key is ever regenerated this must change with it.
    /// </summary>
    public const string ExtensionId = "iobcablenibhmbnlpoicmihndbihffkp";

    /// <summary>Firefox identifies extensions by an addon id rather than a key hash.</summary>
    public const string FirefoxAddonId = "sluice@edenkabamba";

    public static readonly BrowserTarget[] Targets =
    {
        new("Chrome",   @"Software\Google\Chrome",                      new[] { "chrome.exe" }),
        new("Edge",     @"Software\Microsoft\Edge",                     new[] { "msedge.exe" }),
        new("Brave",    @"Software\BraveSoftware\Brave-Browser",        new[] { "brave.exe" }),
        new("Vivaldi",  @"Software\Vivaldi",                            new[] { "vivaldi.exe" }),
        new("Opera",    @"Software\Opera Software",                     new[] { "opera.exe", "launcher.exe" }),
        new("Chromium", @"Software\Chromium",                           new[] { "chromium.exe" }),
        new("Firefox",  @"Software\Mozilla",                            new[] { "firefox.exe" }, IsFirefox: true),
    };

    public static string BridgePath =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Sluice.Bridge.exe" : "Sluice.Bridge");

    public static bool IsInstalled(BrowserTarget target) =>
        target.Executables.Any(exe => FindExecutable(exe) is not null);

    private static string? FindExecutable(string exeName)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(
                    $@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                if (key?.GetValue(null) is string path && File.Exists(path)) return path;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Write the host manifests and register them. Returns one result per browser.</summary>
    public static IReadOnlyList<ConnectionResult> ConnectAll()
    {
        var results = new List<ConnectionResult>();

        string bridge = BridgePath;
        if (!File.Exists(bridge))
        {
            return Targets
                .Select(t => new ConnectionResult(t.Name, IsInstalled(t), false,
                    "Sluice.Bridge.exe is missing from the install folder."))
                .ToList();
        }

        // Not beside the app: build.ps1 clears dist\app on every build, and a manifest there
        // vanished with it, leaving the browser with "native messaging host not found".
        string chromiumManifest = ChromiumManifestPath;
        string firefoxManifest = FirefoxManifestPath;

        try
        {
            WriteManifests(bridge);
        }
        catch (Exception ex)
        {
            return Targets
                .Select(t => new ConnectionResult(t.Name, IsInstalled(t), false,
                    $"Could not write the host manifest: {ex.Message}"))
                .ToList();
        }

        foreach (var target in Targets)
        {
            bool installed = IsInstalled(target);
            if (!installed)
            {
                results.Add(new ConnectionResult(target.Name, false, false, null));
                continue;
            }

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(
                    $@"{target.RegistryKey}\NativeMessagingHosts\{HostName}");
                key.SetValue(null, target.IsFirefox ? firefoxManifest : chromiumManifest);
                results.Add(new ConnectionResult(target.Name, true, true, null));
            }
            catch (Exception ex)
            {
                results.Add(new ConnectionResult(target.Name, true, false, ex.Message));
            }
        }

        return results;
    }

    /// <summary>A folder no build or reinstall clears: %LOCALAPPDATA%\Sluice\native-host.</summary>
    public static string ManifestFolder => Ipc.HostRegistration.DefaultManifestFolder;
    public static string ChromiumManifestPath => Path.Combine(ManifestFolder, HostName + ".json");
    public static string FirefoxManifestPath => Path.Combine(ManifestFolder, HostName + ".firefox.json");

    private static void WriteManifests(string bridgePath)
    {
        Directory.CreateDirectory(ManifestFolder);
        File.WriteAllText(ChromiumManifestPath, Ipc.HostRegistration.ChromiumManifestJson(bridgePath, ExtensionId));
        File.WriteAllText(FirefoxManifestPath, Ipc.HostRegistration.FirefoxManifestJson(bridgePath, FirefoxAddonId));
    }

    /// <summary>
    /// Run at every start. For each browser that is already connected, make sure the manifest
    /// it points at still exists and names this copy's bridge; rewrite it if not. Browsers the
    /// user never connected are not touched, and a link an installed Sluice made is left alone.
    /// Returns the browsers it repaired.
    /// </summary>
    public static IReadOnlyList<string> RepairConnections()
    {
        var repaired = new List<string>();
        string bridge = BridgePath;
        bool bridgeExists = File.Exists(bridge);
        bool written = false;

        foreach (var target in Targets)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    $@"{target.RegistryKey}\NativeMessagingHosts\{HostName}", writable: true);
                if (key is null) continue;                       // never connected

                var registered = key.GetValue(null) as string;
                bool exists = registered is { Length: > 0 } && File.Exists(registered);
                string? named = exists ? Ipc.HostRegistration.BridgePathIn(File.ReadAllText(registered!)) : null;

                if (!Ipc.HostRegistration.NeedsRepair(registered, exists, named, ManifestFolder, bridge, bridgeExists))
                    continue;

                if (!written)
                {
                    WriteManifests(bridge);
                    written = true;
                }
                key.SetValue(null, target.IsFirefox ? FirefoxManifestPath : ChromiumManifestPath);
                repaired.Add(target.Name);
            }
            catch
            {
                // One browser's registry key failing must not stop the app starting.
            }
        }
        return repaired;
    }

    /// <summary>Remove the registrations again, for a clean uninstall or a reset.</summary>
    public static void DisconnectAll()
    {
        foreach (var target in Targets)
        {
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(
                    $@"{target.RegistryKey}\NativeMessagingHosts", writable: true);
                parent?.DeleteSubKeyTree(HostName, throwOnMissingSubKey: false);
            }
            catch { }
        }
    }

    /// <summary>The unpacked extension folder shipped beside the app.</summary>
    public static string ExtensionFolder =>
        Path.Combine(AppContext.BaseDirectory, "extension");
}
