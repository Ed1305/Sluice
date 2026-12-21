using System.Net;
using System.Net.Sockets;

namespace Sluice.Engine.Tests;

/// <summary>Serves a directory over loopback, with Range support. For the media tests.</summary>
public sealed class StaticFileServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _root;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    public int RequestCount;

    public StaticFileServer(string root)
    {
        _root = root;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(ctx));
        }
    }

    private async Task ServeAsync(HttpListenerContext ctx)
    {
        Interlocked.Increment(ref RequestCount);
        try
        {
            var relative = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath.TrimStart('/'));
            var path = Path.GetFullPath(Path.Combine(_root, relative));

            // Never serve outside the root, even in a test.
            if (!path.StartsWith(Path.GetFullPath(_root), StringComparison.Ordinal) || !File.Exists(path))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            var bytes = await File.ReadAllBytesAsync(path);
            long start = 0, end = bytes.LongLength - 1;

            var range = ctx.Request.Headers["Range"];
            if (range is not null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var bits = range["bytes=".Length..].Split('-');
                if (long.TryParse(bits[0], out long s)) start = s;
                if (bits.Length > 1 && long.TryParse(bits[1], out long e)) end = e;
                end = Math.Min(end, bytes.LongLength - 1);
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{bytes.LongLength}";
            }

            ctx.Response.ContentType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".html" or ".htm" => "text/html; charset=utf-8",
                ".txt" => "text/plain; charset=utf-8",
                ".m3u8" => "application/vnd.apple.mpegurl",
                ".mpd" => "application/dash+xml",
                ".ts" => "video/mp2t",
                ".mp4" or ".m4s" => "video/mp4",
                _ => "application/octet-stream"
            };

            long count = end - start + 1;
            ctx.Response.ContentLength64 = count;
            await ctx.Response.OutputStream.WriteAsync(bytes.AsMemory((int)start, (int)count));
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
