using System.Diagnostics;
using Sluice.Engine;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

public static class Program
{
    public static async Task<int> Main()
    {
        Console.WriteLine();
        Console.WriteLine("Sluice.Engine test suite");
        Console.WriteLine();

        Console.WriteLine("segment map");
        await RunAsync("round-trips through the sidecar", MapRoundTrip);
        await RunAsync("rejects a corrupt sidecar", MapRejectsCorrupt);
        await RunAsync("rejects a sidecar for a different URL", MapRejectsWrongUrl);
        await RunAsync("rejects a sidecar with an impossible length", MapRejectsWrongLength);
        await RunAsync("splits the largest outstanding segment", MapSplits);
        await RunAsync("never splits below the floor", MapRespectsFloor);

        Console.WriteLine();
        Console.WriteLine("downloads");
        await RunAsync("multi-segment download matches the source", MultiSegment);
        await RunAsync("uses more than one connection", UsesSeveralConnections);
        await RunAsync("falls back to one connection when Range is ignored", IgnoresRange);
        await RunAsync("handles an unknown content length", UnknownLength);
        await RunAsync("retries a dropped connection and still gets it right", FlakyConnection);
        await RunAsync("honours Content-Disposition for the file name", ContentDisposition);
        await RunAsync("picks a free name when the target exists", UniqueName);
        await RunAsync("cleans up the sidecar on success", CleansUpSidecar);
        await RunAsync("finishes an empty file of known length", EmptyKnownLength);
        await RunAsync("finishes an empty file of unknown length", EmptyUnknownLength);
        await RunAsync("retries a timed-out request instead of ending early", TimeoutIsRetried);

        Console.WriteLine();
        Console.WriteLine("resume");
        await RunAsync("resumes from the saved offset after a kill", ResumeAfterKill);
        await RunAsync("restarts cleanly when the sidecar is unusable", ResumeWithBadSidecar);

        Console.WriteLine();
        Console.WriteLine("rate limiting");
        await RunAsync("caps aggregate throughput across connections", SpeedLimit);

        await StoreAndIpcTests.RunAllAsync();
        await MediaTests.RunAllAsync();
        await RequestContextTests.RunAllAsync();
        await VideoTrackTests.RunAllAsync();
        await SplitTrackTests.RunAllAsync();
        await HostRegistrationTests.RunAllAsync();
        await SpiderTests.RunAllAsync();

        return Summarise();
    }

    // ---- segment map -------------------------------------------------------

    private static Task MapRoundTrip()
    {
        var dir = FreshDir("map");
        var path = Path.Combine(dir, "x.slpart");
        const string url = "https://example.test/a.bin";

        var map = SegmentMap.Create(1000, true, true, url);
        var seg = map.ClaimWork(100)!;
        map.AddReceived(seg, 400);
        map.Save(path);

        var loaded = SegmentMap.TryLoad(path, url, 1000);
        True(loaded is not null, "sidecar loads");
        Equal(1000, loaded!.TotalLength, "length survives");
        Equal(true, loaded.SupportsRanges, "range flag survives");
        Equal(400, loaded.TotalReceived, "progress survives");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task MapRejectsCorrupt()
    {
        var dir = FreshDir("map");
        var path = Path.Combine(dir, "x.slpart");
        const string url = "https://example.test/a.bin";

        SegmentMap.Create(1000, true, true, url).Save(path);
        var bytes = File.ReadAllBytes(path);
        bytes[20] ^= 0xFF;                       // flip a byte inside the covered region
        File.WriteAllBytes(path, bytes);

        True(SegmentMap.TryLoad(path, url, 1000) is null, "corrupt sidecar is refused");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task MapRejectsWrongUrl()
    {
        var dir = FreshDir("map");
        var path = Path.Combine(dir, "x.slpart");
        SegmentMap.Create(1000, true, true, "https://example.test/a.bin").Save(path);
        True(SegmentMap.TryLoad(path, "https://example.test/b.bin", 1000) is null,
            "a .part left over from another URL is refused");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task MapRejectsWrongLength()
    {
        var dir = FreshDir("map");
        var path = Path.Combine(dir, "x.slpart");
        const string url = "https://example.test/a.bin";
        SegmentMap.Create(1000, true, true, url).Save(path);
        True(SegmentMap.TryLoad(path, url, 2000) is null,
            "a file that changed size on the server is refused");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task MapSplits()
    {
        var map = SegmentMap.Create(10_000_000, true, true, "u");
        var first = map.ClaimWork(1024)!;
        Equal(1, map.Count, "starts as one span");

        var second = map.ClaimWork(1024);
        True(second is not null, "a second worker gets a split");
        Equal(2, map.Count, "now two segments");
        True(second!.Start > first.Start, "the split takes the back half");
        Equal(first.End + 1, second.Start, "segments are contiguous with no gap");
        Equal(9_999_999, second.End, "the back half runs to the end of the file");
        return Task.CompletedTask;
    }

    private static Task MapRespectsFloor()
    {
        // 1000 bytes outstanding with a 1 MiB floor must never split: the per-request
        // overhead would cost more than the parallelism gains.
        var map = SegmentMap.Create(1000, true, true, "u");
        map.ClaimWork(1024 * 1024);
        True(map.ClaimWork(1024 * 1024) is null, "no split below the floor");
        Equal(1, map.Count, "still one segment");
        return Task.CompletedTask;
    }

    // ---- downloads ---------------------------------------------------------

    private static async Task MultiSegment()
    {
        var payload = Payload(4 * 1024 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("multi");

        using var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 8,
            MinSplitBytes = 64 * 1024
        });

        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal(payload.LongLength, result.ReceivedBytes, "all bytes received");
        True(result.SupportedResume, "server advertised ranges");
        SameBytes(payload, result.FilePath!, "reassembled file is byte-identical");
        Directory.Delete(dir, true);
    }

    private static async Task UsesSeveralConnections()
    {
        var payload = Payload(4 * 1024 * 1024);
        await using var server = new TestServer(payload) { ChunkDelay = TimeSpan.FromMilliseconds(2) };
        var dir = FreshDir("conns");

        using var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 8,
            MinSplitBytes = 64 * 1024
        });

        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        AtLeast(2, result.SegmentCount, "the file was actually split");
        AtLeast(2, server.RequestCount, "more than one HTTP request was made");
        SameBytes(payload, result.FilePath!, "parallel writes reassemble correctly");
        Directory.Delete(dir, true);
    }

    private static async Task IgnoresRange()
    {
        var payload = Payload(512 * 1024);
        await using var server = new TestServer(payload) { Mode = ServerMode.IgnoreRange };
        var dir = FreshDir("norange");

        using var engine = new DownloadEngine(new EngineOptions { MaxConnections = 8 });
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal(false, result.SupportedResume, "resume correctly reported as unsupported");
        Equal(1, result.SegmentCount, "exactly one connection was used");
        Equal(1, server.RequestCount, "no wasted second request — the probe body was reused");
        SameBytes(payload, result.FilePath!, "single-connection file is correct");
        Directory.Delete(dir, true);
    }

    private static async Task UnknownLength()
    {
        var payload = Payload(300 * 1024);
        await using var server = new TestServer(payload) { Mode = ServerMode.NoContentLength };
        var dir = FreshDir("chunked");

        using var engine = new DownloadEngine();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal(payload.LongLength, result.ReceivedBytes, "streamed the whole body");
        SameBytes(payload, result.FilePath!, "chunked file is correct");
        Directory.Delete(dir, true);
    }

    /// <summary>Fails the test instead of hanging the suite when a download never ends.</summary>
    private static async Task<DownloadResult> WithinAsync(Task<DownloadResult> work, int seconds = 15)
    {
        var done = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(seconds)));
        if (done != work) throw new Exception($"download still running after {seconds}s");
        return await work;
    }

    private static async Task EmptyKnownLength()
    {
        await using var server = new TestServer(Array.Empty<byte>()) { Mode = ServerMode.IgnoreRange };
        var dir = FreshDir("empty");
        using var engine = new DownloadEngine();
        var result = await WithinAsync(engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        }));
        True(result.Success, $"download succeeded: {result.Error}");
        Equal(0L, new FileInfo(result.FilePath!).Length, "file is empty");
        True(server.RequestCount <= 2, $"stopped asking ({server.RequestCount} requests)");
        Directory.Delete(dir, true);
    }

    private static async Task EmptyUnknownLength()
    {
        await using var server = new TestServer(Array.Empty<byte>()) { Mode = ServerMode.NoContentLength };
        var dir = FreshDir("empty-chunked");
        using var engine = new DownloadEngine();
        var result = await WithinAsync(engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        }));
        True(result.Success, $"download succeeded: {result.Error}");
        Equal(0L, new FileInfo(result.FilePath!).Length, "file is empty");
        Directory.Delete(dir, true);
    }

    private static async Task TimeoutIsRetried()
    {
        // One connection: the first body drops partway, the retry's request then hangs past
        // the timeout, and the one after that works. The timeout used to be taken for a
        // pause, so the worker quit and the download ended there unfinished.
        var payload = Payload(300 * 1024);
        await using var server = new TestServer(payload)
        {
            Mode = ServerMode.FlakyAtFirst,
            FlakyResponses = 1,
            StallRequests = new() { 2 },
            StallFor = TimeSpan.FromSeconds(3)
        };
        var dir = FreshDir("timeout");
        using var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 1,
            RequestTimeout = TimeSpan.FromMilliseconds(400),
            RetryBaseDelay = TimeSpan.FromMilliseconds(50)
        });
        var result = await WithinAsync(engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        }));
        True(result.Success, $"download succeeded: {result.Error}");
        SameBytes(payload, result.FilePath!, "the whole file, not the part before the timeout");
        Directory.Delete(dir, true);
    }

    private static async Task FlakyConnection()
    {
        var payload = Payload(1024 * 1024);
        await using var server = new TestServer(payload)
        {
            Mode = ServerMode.FlakyAtFirst,
            FlakyResponses = 3
        };
        var dir = FreshDir("flaky");

        using var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 2,
            MinSplitBytes = 128 * 1024,
            MaxRetriesPerSegment = 8,
            RetryBaseDelay = TimeSpan.FromMilliseconds(20)
        });

        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"recovered from dropped connections: {result.Error}");
        SameBytes(payload, result.FilePath!, "file is correct despite mid-transfer drops");
        AtLeast(4, server.RequestCount, "retries actually happened");
        Directory.Delete(dir, true);
    }

    private static async Task ContentDisposition()
    {
        var payload = Payload(64 * 1024);
        await using var server = new TestServer(payload)
        {
            ContentDispositionFileName = "quarterly report.pdf"
        };
        var dir = FreshDir("cd");

        using var engine = new DownloadEngine();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal("quarterly report.pdf", Path.GetFileName(result.FilePath!),
            "Content-Disposition beat the URL path");
        Directory.Delete(dir, true);
    }

    private static async Task UniqueName()
    {
        var payload = Payload(32 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("unique");
        File.WriteAllText(Path.Combine(dir, "file.bin"), "already here");

        using var engine = new DownloadEngine();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal("file (1).bin", Path.GetFileName(result.FilePath!), "existing file was not clobbered");
        Equal("already here", File.ReadAllText(Path.Combine(dir, "file.bin")), "original intact");
        Directory.Delete(dir, true);
    }

    private static async Task CleansUpSidecar()
    {
        var payload = Payload(128 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("cleanup");

        using var engine = new DownloadEngine();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        Equal(0, Directory.GetFiles(dir, "*.slpart").Length, "sidecar removed");
        Equal(0, Directory.GetFiles(dir, "*.part").Length, "temp file promoted");
        Directory.Delete(dir, true);
    }

    // ---- resume ------------------------------------------------------------

    private static async Task ResumeAfterKill()
    {
        var payload = Payload(8 * 1024 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("resume");

        var request = new DownloadRequest { Url = server.Url, SaveFolder = dir };

        // Throttle so the cancellation lands mid-transfer, then cut it dead.
        using (var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 4,
            MinSplitBytes = 256 * 1024,
            SpeedLimitBytesPerSecond = 1024 * 1024,
            FlushBytes = 64 * 1024,
            FlushInterval = TimeSpan.FromMilliseconds(100)
        }))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
            try
            {
                await engine.DownloadAsync(request, null, cts.Token);
                throw new Exception("expected the download to be cancelled, but it finished");
            }
            catch (OperationCanceledException) { /* this is the kill */ }
        }

        var sidecars = Directory.GetFiles(dir, "*.slpart");
        Equal(1, sidecars.Length, "a sidecar was left behind for the resume");

        var partial = SegmentMap.TryLoad(sidecars[0], server.Url, payload.LongLength);
        True(partial is not null, "the sidecar is readable after the kill");
        long savedOffset = partial!.TotalReceived;
        AtLeast(1, savedOffset, "some progress was recorded");
        AtMost(payload.LongLength - 1, savedOffset, "it did not claim to be finished");

        var partFile = Directory.GetFiles(dir, "*.part").Single();
        AtMost(new FileInfo(partFile).Length, savedOffset,
            "the sidecar never claims more bytes than are on disk");

        // Resume: a fresh engine, same request, no throttle.
        using (var engine = new DownloadEngine(new EngineOptions { MaxConnections = 4 }))
        {
            var result = await engine.DownloadAsync(request);
            True(result.Success, $"resumed download succeeded: {result.Error}");
            SameBytes(payload, result.FilePath!,
                "the resumed file is byte-identical to the source");
        }

        Console.WriteLine($"        (resumed from {savedOffset:N0} of {payload.Length:N0} bytes)");
        Directory.Delete(dir, true);
    }

    private static async Task ResumeWithBadSidecar()
    {
        var payload = Payload(512 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("badsidecar");

        // A leftover .part with a sidecar that cannot be trusted: start over, do not guess.
        File.WriteAllBytes(Path.Combine(dir, "file.bin.part"), new byte[1024]);
        File.WriteAllText(Path.Combine(dir, "file.bin.slpart"), "not a sidecar at all");

        using var engine = new DownloadEngine();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });

        True(result.Success, $"download succeeded: {result.Error}");
        SameBytes(payload, result.FilePath!, "restarted from scratch and got a correct file");
        Directory.Delete(dir, true);
    }

    // ---- rate limiting -----------------------------------------------------

    private static async Task SpeedLimit()
    {
        var payload = Payload(3 * 1024 * 1024);
        await using var server = new TestServer(payload);
        var dir = FreshDir("limit");

        using var engine = new DownloadEngine(new EngineOptions
        {
            MaxConnections = 8,
            MinSplitBytes = 64 * 1024,
            SpeedLimitBytesPerSecond = 1024 * 1024      // 1 MiB/s aggregate
        });

        var sw = Stopwatch.StartNew();
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.Url,
            SaveFolder = dir
        });
        sw.Stop();

        True(result.Success, $"download succeeded: {result.Error}");
        SameBytes(payload, result.FilePath!, "throttled file is still correct");

        // 3 MiB at 1 MiB/s with a 1 s burst allowance should take appreciably over a second.
        // The point is that the cap is an aggregate, not per-connection: eight connections
        // must not each get the full allowance.
        AtLeast(1200, (long)sw.ElapsedMilliseconds, "the limiter actually slowed the transfer");
        Console.WriteLine($"        (3 MiB at a 1 MiB/s cap took {sw.ElapsedMilliseconds} ms)");
        Directory.Delete(dir, true);
    }
}
