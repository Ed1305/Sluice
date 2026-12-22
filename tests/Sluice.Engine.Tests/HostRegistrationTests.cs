using Sluice.Ipc;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

/// <summary>
/// After a rebuild the button said "Specified native messaging host not found": Chrome's
/// registry entry named a host manifest in dist\app, which build.ps1 had just deleted.
/// </summary>
public static class HostRegistrationTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("browser link to the bridge");
        await RunAsync("a link to a deleted manifest is repaired", MissingManifestIsRepaired);
        await RunAsync("Sluice's own manifest naming an old bridge is repaired", StaleBridgeIsRepaired);
        await RunAsync("an up-to-date link is left alone", CurrentLinkIsLeftAlone);
        await RunAsync("an installed copy's link is never taken over", ForeignManifestIsLeftAlone);
        await RunAsync("nothing is pointed at a bridge that is not there", NoBridgeNoRepair);
        await RunAsync("the manifest names the bridge and only Sluice's extension", ManifestContents);
    }

    private static readonly string Own = Path.Combine(Path.GetTempPath(), "sl-own", "native-host");
    private static readonly string Bridge = Path.Combine(Path.GetTempPath(), "sl-dist", "app", "Sluice.Bridge.exe");

    private static Task MissingManifestIsRepaired()
    {
        var oldPath = Path.Combine(Path.GetTempPath(), "sl-dist", "app", "com.sluice.bridge.json");
        True(HostRegistration.NeedsRepair(oldPath, false, null, Own, Bridge, true), "the rebuild case");
        True(HostRegistration.NeedsRepair(null, false, null, Own, Bridge, true), "an empty registry value");
        return Task.CompletedTask;
    }

    private static Task StaleBridgeIsRepaired()
    {
        var manifest = Path.Combine(Own, "com.sluice.bridge.json");
        var moved = Path.Combine(Path.GetTempPath(), "old-place", "Sluice.Bridge.exe");
        True(HostRegistration.NeedsRepair(manifest, true, moved, Own, Bridge, true), "the bridge moved");
        True(HostRegistration.NeedsRepair(manifest, true, null, Own, Bridge, true), "an unreadable manifest");
        return Task.CompletedTask;
    }

    private static Task CurrentLinkIsLeftAlone()
    {
        var manifest = Path.Combine(Own, "com.sluice.bridge.json");
        True(!HostRegistration.NeedsRepair(manifest, true, Bridge, Own, Bridge, true), "nothing to do");
        return Task.CompletedTask;
    }

    private static Task ForeignManifestIsLeftAlone()
    {
        var installed = Path.Combine(Path.GetTempPath(), "Program Files", "Sluice", "com.sluice.bridge.json");
        var installedBridge = Path.Combine(Path.GetTempPath(), "Program Files", "Sluice", "Sluice.Bridge.exe");
        True(!HostRegistration.NeedsRepair(installed, true, installedBridge, Own, Bridge, true),
            "a dev build does not steal an installed Sluice's link");
        return Task.CompletedTask;
    }

    private static Task NoBridgeNoRepair()
    {
        True(!HostRegistration.NeedsRepair(null, false, null, Own, Bridge, false), "no bridge, no change");
        return Task.CompletedTask;
    }

    private static Task ManifestContents()
    {
        var json = HostRegistration.ChromiumManifestJson(Bridge, "iobcablenibhmbnlpoicmihndbihffkp");
        Equal(Bridge, HostRegistration.BridgePathIn(json), "it names this bridge");
        True(json.Contains("\"chrome-extension://iobcablenibhmbnlpoicmihndbihffkp/\""), "only Sluice's extension may connect");
        True(json.Contains("\"name\": \"com.sluice.bridge\""), "under the host name the extension asks for");
        Equal(null, HostRegistration.BridgePathIn("not json"), "garbage reads as unreadable");
        return Task.CompletedTask;
    }
}
