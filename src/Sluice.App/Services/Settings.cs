using Microsoft.Win32;
using Sluice.Store;
using System.IO;

namespace Sluice.App.Services;

/// <summary>Typed view over the store's key/value settings, with sane defaults.</summary>
public sealed class Settings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly IDownloadStore _store;

    public Settings(IDownloadStore store) => _store = store;

    private string? Get(string key) => _store.GetSetting(key);
    private void Set(string key, string value) { _store.SetSetting(key, value); _store.Flush(); }

    public string DefaultSaveFolder
    {
        get => Get("saveFolder") is { Length: > 0 } v && Directory.Exists(Path.GetPathRoot(v) ?? "")
            ? v
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Sluice");
        set => Set("saveFolder", value);
    }

    public int MaxConnections
    {
        get => int.TryParse(Get("maxConnections"), out int v) ? Math.Clamp(v, 1, 32) : 8;
        set => Set("maxConnections", Math.Clamp(value, 1, 32).ToString());
    }

    public int MaxConcurrentDownloads
    {
        get => int.TryParse(Get("maxConcurrent"), out int v) ? Math.Clamp(v, 1, 10) : 3;
        set => Set("maxConcurrent", Math.Clamp(value, 1, 10).ToString());
    }

    public long? SpeedLimitBytesPerSecond
    {
        get => long.TryParse(Get("speedLimit"), out long v) && v > 0 ? v : null;
        set => Set("speedLimit", (value ?? 0).ToString());
    }

    public string Theme
    {
        get => Get("theme") is "light" ? "light" : "dark";
        set => Set("theme", value == "light" ? "light" : "dark");
    }

    public bool MinimiseToTray
    {
        get => Get("minimiseToTray") != "false";
        set => Set("minimiseToTray", value ? "true" : "false");
    }

    public bool ShowCompleteDialog
    {
        get => Get("showCompleteDialog") != "false";
        set => Set("showCompleteDialog", value ? "true" : "false");
    }

    public bool ShowFileInfoDialog
    {
        get => Get("showFileInfoDialog") != "false";
        set => Set("showFileInfoDialog", value ? "true" : "false");
    }

    public bool BrowserSetupOffered
    {
        get => Get("browserSetupOffered") == "true";
        set => Set("browserSetupOffered", value ? "true" : "false");
    }

    public string UserAgent
    {
        get => Get("userAgent") is { Length: > 0 } v
            ? v
            : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Sluice/" + Branding.Version;
        set => Set("userAgent", value);
    }

    /// <summary>
    /// Autostart via the per-user Run key: no admin rights needed, and it is the key users
    /// can actually find and remove themselves.
    /// </summary>
    public bool StartWithWindows
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(Branding.Name) is not null;
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                if (key is null) return;
                if (value)
                {
                    var exe = Environment.ProcessPath;
                    if (exe is { Length: > 0 }) key.SetValue(Branding.Name, $"\"{exe}\" --tray");
                }
                else
                {
                    key.DeleteValue(Branding.Name, throwOnMissingValue: false);
                }
            }
            catch { /* a locked-down machine is not a crash */ }
        }
    }
}
