using System.Net;
using System.Net.Sockets;

namespace Sluice.Engine.Tests;

public enum ServerMode
{
    /// <summary>Honours Range with 206 + Content-Range. The well-behaved case.</summary>
    Ranges,
    /// <summary>Ignores Range entirely and always returns 200 with the whole body.</summary>
    IgnoreRange,
    /// <summary>No Content-Length at all — chunked, so the size is unknown up front.</summary>
    NoContentLength,
    /// <summary>Drops the connection partway through the first few responses.</summary>
    FlakyAtFirst
}

/// <summary>
/// A real HTTP server on loopback. Uses HttpListener from the framework so the test suite
/// keeps its zero-dependency rule while still exercising genuine sockets, genuine range
/// requests and genuine mid-transfer connection drops.
/// </summary>
public sealed class TestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly byte[] _payload;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public ServerMode Mode { get; set; } = ServerMode.Ranges;
    public string? ContentDispositionFileName { get; set; }
    public int FlakyResponses { get; set; } = 2;
    public TimeSpan ChunkDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Request numbers (1-based, the probe is 1) that wait before answering.</summary>
    public HashSet<int> StallRequests { get; set; } = new();
    public TimeSpan StallFor { get; set; } = TimeSpan.FromSeconds(3);

    private int _requestCount;
    private int _flakyServed;

    public int RequestCount => Volatile.Read(ref _requestCount);
    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/file.bin";

    public TestServer(byte[] payload)
    {
        _payload = payload;
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        int number = Interlocked.Increment(ref _requestCount);
        if (StallRequests.Contains(number)) await Task.Delay(StallFor);
        var req = ctx.Request;
        var res = ctx.Response;

        try
        {
            long start = 0, end = _payload.LongLength - 1;
            bool rangeRequested = false;

            string? rangeHeader = req.Headers["Range"];
            if (rangeHeader is not null && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var spec = rangeHeader["bytes=".Length..];
                var bits = spec.Split('-');
                if (long.TryParse(bits[0], out long s))
                {
                    start = s;
                    rangeRequested = true;
                    if (bits.Length > 1 && long.TryParse(bits[1], out long e)) end = e;
                }
            }

            if (ContentDispositionFileName is { } cd)
                res.Headers["Content-Disposition"] = $"attachment; filename=\"{cd}\"";

            switch (Mode)
            {
                case ServerMode.IgnoreRange:
                    // Pretend not to understand Range: 200 with the entire body every time.
                    res.StatusCode = 200;
                    res.ContentLength64 = _payload.LongLength;
                    res.Headers["Accept-Ranges"] = "none";
                    await WriteAsync(res, 0, _payload.LongLength - 1, abortPartway: false);
                    return;

                case ServerMode.NoContentLength:
                    res.StatusCode = 200;
                    res.SendChunked = true;
                    await WriteAsync(res, 0, _payload.LongLength - 1, abortPartway: false);
                    return;

                case ServerMode.FlakyAtFirst:
                {
                    bool beFlaky = Interlocked.Increment(ref _flakyServed) <= FlakyResponses;
                    Respond(res, start, end, rangeRequested);
                    await WriteAsync(res, start, end, abortPartway: beFlaky);
                    return;
                }

                default:
                    Respond(res, start, end, rangeRequested);
                    await WriteAsync(res, start, end, abortPartway: false);
                    return;
            }
        }
        catch
        {
            try { res.Abort(); } catch { }
        }
    }

    private void Respond(HttpListenerResponse res, long start, long end, bool rangeRequested)
    {
        res.Headers["Accept-Ranges"] = "bytes";
        if (rangeRequested)
        {
            res.StatusCode = 206;
            res.Headers["Content-Range"] = $"bytes {start}-{end}/{_payload.LongLength}";
        }
        else
        {
            res.StatusCode = 200;
        }
        res.ContentLength64 = end - start + 1;
    }

    private async Task WriteAsync(
        HttpListenerResponse res, long start, long end, bool abortPartway)
    {
        long total = end - start + 1;
        long cutoff = abortPartway ? Math.Max(total / 3, 1) : total;
        const int chunk = 32 * 1024;

        long written = 0;
        var output = res.OutputStream;
        while (written < total)
        {
            int take = (int)Math.Min(chunk, total - written);
            if (abortPartway && written + take > cutoff) take = (int)(cutoff - written);
            if (take <= 0) break;

            await output.WriteAsync(_payload.AsMemory((int)(start + written), take));
            written += take;

            if (ChunkDelay > TimeSpan.Zero) await Task.Delay(ChunkDelay);

            if (abortPartway && written >= cutoff)
            {
                // Hard drop mid-transfer: the engine must retry this segment, not give up.
                res.Abort();
                return;
            }
        }

        await output.FlushAsync();
        res.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
