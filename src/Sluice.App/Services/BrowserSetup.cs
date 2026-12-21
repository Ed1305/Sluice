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

        string chromiumManifest = Path.Combine(AppContext.BaseDirectory, HostName + ".json");
        string firefoxManifest = Path.Combine(AppContext.BaseDirectory, HostName + ".firefox.json");

        try
        {
            WriteManifest(chromiumManifest, bridge, firefox: false);
            WriteManifest(firefoxManifest, bridge, firefox: true);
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

    private static void WriteManifest(string path, string bridgePath, bool firefox)
    {
        object manifest = firefox
            ? new
            {
                name = HostName,
                description = "Sluice native messaging bridge",
                path = bridgePath,
                type = "stdio",
                allowed_extensions = new[] { FirefoxAddonId }
            }
            : new
            {
                name = HostName,
                description = "Sluice native messaging bridge",
                path = bridgePath,
                type = "stdio",
                allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" }
            };

        File.WriteAllText(path,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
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
