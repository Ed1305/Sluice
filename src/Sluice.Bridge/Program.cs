using System.Diagnostics;
using System.Text.Json;
using Sluice.Ipc;

namespace Sluice.Bridge;

/// <summary>
/// The native-messaging host. Chrome spawns this process; it reads length-prefixed JSON on
/// stdin and relays it to the running app over a local named pipe.
///
/// It is deliberately a dumb relay with no state and no logic of its own. This is a process
/// a web browser can start, so the smaller its surface the better: it accepts one action,
/// validates it, forwards it, and answers.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Chrome passes the extension origin as argv[1]; not used for trust decisions
        // (the manifest's allowed_origins is what actually gates who may connect).
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var cts = new CancellationTokenSource();

        try
        {
            while (!cts.IsCancellationRequested)
            {
                string? raw;
                try { raw = await NativeMessaging.ReadMessageAsync(stdin, cts.Token); }
                catch (InvalidDataException ex)
                {
                    await Reply(stdout, false, ex.Message, cts.Token);
                    return 1;
                }

                if (raw is null) return 0;            // port closed, normal shutdown

                AddDownloadMessage? message;
                try { message = JsonSerializer.Deserialize<AddDownloadMessage>(raw); }
                catch (JsonException)
                {
                    await Reply(stdout, false, "malformed json", cts.Token);
                    continue;
                }

                // A reachability check from the extension's popup: answered here, never
                // relayed, so it cannot add a download or start the app.
                if (message is { Version: 1 } && string.Equals(message.Action, "ping", StringComparison.Ordinal))
                {
                    await Reply(stdout, true, "pong", cts.Token);
                    continue;
                }

                string reason = "invalid message";
                if (message is null || !message.IsValid(out reason))
                {
                    if (string.IsNullOrEmpty(reason)) reason = "invalid message";
                    await Reply(stdout, false, reason, cts.Token);
                    continue;
                }

                bool delivered = await PipeTransport.TrySendAsync(message, ct: cts.Token);
                if (!delivered && TryLaunchApp())
                {
                    // Give the app a moment to put its pipe up, then try once more.
                    for (int i = 0; i < 20 && !delivered; i++)
                    {
                        await Task.Delay(250, cts.Token);
                        delivered = await PipeTransport.TrySendAsync(message, 500, cts.Token);
                    }
                }

                await Reply(stdout, delivered, delivered ? "queued" : "app unavailable", cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* browser went away mid-write */ }

        return 0;
    }

    private static Task Reply(Stream stdout, bool ok, string detail, CancellationToken ct) =>
        NativeMessaging.WriteMessageAsync(stdout, new { ok, detail }, ct);

    /// <summary>
    /// Start the app if it is not already running. Only ever launches the executable sitting
    /// next to this one — never a path that arrived in a message.
    /// </summary>
    private static bool TryLaunchApp()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            foreach (var name in new[] { "Sluice.App.exe", "Sluice.App" })
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
                return true;
            }
        }
        catch { }
        return false;
    }
}
