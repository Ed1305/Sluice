using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Sluice.Ipc;

/// <summary>Line-delimited JSON over a local named pipe, bridge -> app.</summary>
public static class PipeTransport
{
    public static async Task<bool> TrySendAsync(
        AddDownloadMessage message, int timeoutMs = 2000, CancellationToken ct = default)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", IpcNames.Pipe, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

            var line = JsonSerializer.Serialize(message) + "\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;       // the app is not running; the caller launches it and retries
        }
    }

    /// <summary>
    /// Server side, run by the app. Each connection carries one message; the callback is
    /// only invoked for messages that pass <see cref="AddDownloadMessage.IsValid"/>.
    /// </summary>
    public static async Task ListenAsync(
        Func<AddDownloadMessage, Task> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    IpcNames.Pipe, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Length > NativeMessaging.MaxMessageBytes) continue;

                AddDownloadMessage? message;
                try { message = JsonSerializer.Deserialize<AddDownloadMessage>(line); }
                catch { continue; }

                if (message is null || !message.IsValid(out _)) continue;
                await onMessage(message).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch { await Task.Delay(250, ct).ConfigureAwait(false); }
        }
    }
}
