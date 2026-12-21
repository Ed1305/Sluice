using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace Sluice.Engine;

/// <summary>
/// The segmented download engine. Knows nothing about the UI, the catalog or the browser:
/// it takes a request, writes a file, and reports progress. That is what makes it testable.
/// </summary>
public sealed class DownloadEngine : IDisposable
{
    private readonly EngineOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public DownloadEngine(EngineOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new EngineOptions();
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxConnectionsPerServer = Math.Max(_options.MaxConnections * 2, 16),
                AutomaticDecompression = DecompressionMethods.None   // never re-encode the bytes
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
    }

    public async Task<DownloadResult> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var started = Stopwatch.StartNew();
        Directory.CreateDirectory(request.SaveFolder);

        ProbeResult? probe = null;
        try
        {
            progress?.Report(new DownloadProgress { State = DownloadState.Probing });
            probe = await RangeProbe.ProbeAsync(_http, request, ct).ConfigureAwait(false);

            string fileName = FileNames.Sanitize(
                request.FileName ?? probe.SuggestedFileName ?? FileNames.FromUrl(request.Url));

            string targetPath = Path.Combine(request.SaveFolder, fileName);
            string partPath = targetPath + ".part";
            string sidecarPath = targetPath + ".slpart";

            // Resume if there is a sidecar that still matches this URL and length.
            var map = SegmentMap.TryLoad(
                sidecarPath, request.Url, probe.LengthKnown ? probe.TotalLength : null);
            bool resuming = map is not null && File.Exists(partPath);

            if (!resuming)
            {
                if (!request.Overwrite && File.Exists(targetPath))
                {
                    fileName = FileNames.EnsureUnique(request.SaveFolder, fileName);
                    targetPath = Path.Combine(request.SaveFolder, fileName);
                    partPath = targetPath + ".part";
                    sidecarPath = targetPath + ".slpart";
                }

                map = SegmentMap.Create(
                    probe.TotalLength, probe.LengthKnown, probe.SupportsRanges, request.Url);

                // Pre-allocate so every worker can seek to its own absolute offset and write
                // without coordinating with the others.
                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (probe.LengthKnown && probe.TotalLength > 0) fs.SetLength(probe.TotalLength);
                }
                map.Save(sidecarPath);
            }

            var context = new TransferContext(
                request, map!, partPath, _options, _http,
                _options.SpeedLimitBytesPerSecond is long lim ? new TokenBucket(lim) : null);

            // The probe body is the first bytes of the file. Only usable if we are starting
            // from zero; on resume there is nothing to splice it into.
            if (!resuming) context.PrimeResponse = probe.Response;
            else probe.Response?.Dispose();
            probe = new ProbeResult
            {
                SupportsRanges = probe.SupportsRanges,
                LengthKnown = probe.LengthKnown,
                TotalLength = probe.TotalLength,
                SuggestedFileName = probe.SuggestedFileName,
                ContentType = probe.ContentType,
                ETag = probe.ETag,
                LastModified = probe.LastModified,
                StatusCode = probe.StatusCode,
                Response = null                       // ownership moved into the context
            };

            await RunAsync(context, progress, ct).ConfigureAwait(false);

            if (context.Failure is not null && !map!.IsComplete)
            {
                map!.Save(sidecarPath);
                progress?.Report(Snapshot(context, DownloadState.Failed, 0));
                return new DownloadResult
                {
                    Success = false,
                    ReceivedBytes = map.TotalReceived,
                    TotalBytes = map.LengthKnown ? map.TotalLength : null,
                    SupportedResume = map.SupportsRanges,
                    SegmentCount = map.Count,
                    Error = context.Failure.Message,
                    Duration = started.Elapsed
                };
            }

            progress?.Report(Snapshot(context, DownloadState.Completing, 0));

            // The length becomes known when the body actually ends. Still unknown here means
            // the stream never finished, so the .part is not the whole file.
            if (!map!.LengthKnown)
                throw new IOException(
                    $"The connection ended before the file did ({map.TotalReceived} bytes received).");
            map.Save(sidecarPath);

            long received = map.TotalReceived;
            if (map.LengthKnown && map.TotalLength > 0 && received != map.TotalLength)
                throw new IOException(
                    $"Incomplete transfer: {received} of {map.TotalLength} bytes on disk.");

            // Everything is on disk and verified: promote the .part and drop the sidecar.
            if (File.Exists(targetPath) && request.Overwrite) File.Delete(targetPath);
            File.Move(partPath, targetPath, overwrite: request.Overwrite);
            TryDelete(sidecarPath);

            progress?.Report(Snapshot(context, DownloadState.Complete, 0));

            return new DownloadResult
            {
                Success = true,
                FilePath = targetPath,
                ReceivedBytes = received,
                TotalBytes = map.LengthKnown ? map.TotalLength : null,
                SupportedResume = map.SupportsRanges,
                SegmentCount = map.Count,
                Duration = started.Elapsed
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;    // a pause is not a failure; the sidecar is already on disk
        }
        catch (Exception ex)
        {
            return new DownloadResult
            {
                Success = false,
                Error = ex.Message,
                Duration = started.Elapsed
            };
        }
        finally
        {
            probe?.Dispose();
        }
    }

    // ---- orchestration -----------------------------------------------------

    private async Task RunAsync(
        TransferContext ctx, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        int workerCount = ctx.Map.SupportsRanges && ctx.Map.LengthKnown
            ? Math.Max(1, _options.MaxConnections)
            : 1;

        var pump = Task.Run(() => PumpAsync(ctx, progress, token), CancellationToken.None);

        var workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(() => WorkerAsync(ctx, linked, token), CancellationToken.None))
            .ToArray();

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            linked.Cancel();
            try { await pump.ConfigureAwait(false); } catch (OperationCanceledException) { }
            ctx.DisposeStreams();
            ctx.Map.Save(ctx.SidecarPath);
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Periodic progress reports and sidecar persistence.</summary>
    private async Task PumpAsync(
        TransferContext ctx, IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        long lastBytes = ctx.Map.TotalReceived;
        var clock = Stopwatch.StartNew();
        var lastSave = TimeSpan.Zero;

        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(_options.ProgressInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            long now = ctx.Map.TotalReceived;
            double seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            double bps = (now - lastBytes) / Math.Max(_options.ProgressInterval.TotalSeconds, 0.001);
            lastBytes = now;

            progress?.Report(Snapshot(ctx, DownloadState.Downloading, bps));

            if (clock.Elapsed - lastSave >= _options.FlushInterval)
            {
                lastSave = clock.Elapsed;
                try { ctx.Map.Save(ctx.SidecarPath); } catch { /* best effort */ }
            }
        }
    }

    private static DownloadProgress Snapshot(TransferContext ctx, DownloadState state, double bps) =>
        new()
        {
            State = state,
            ReceivedBytes = ctx.Map.TotalReceived,
            TotalBytes = ctx.Map.LengthKnown ? ctx.Map.TotalLength : null,
            BytesPerSecond = bps,
            ActiveSegments = ctx.ActiveWorkers,
            SegmentCount = ctx.Map.Count,
            SupportsResume = ctx.Map.SupportsRanges,
            Segments = ctx.Map.Snapshot()
        };

    /// <summary>
    /// Claim work, transfer it, release it, repeat. A worker that runs out of claimable work
    /// while others are still going waits rather than exiting, so it can steal a split later.
    /// </summary>
    private async Task WorkerAsync(
        TransferContext ctx, CancellationTokenSource linked, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (ctx.Map.IsComplete) return;

            var segment = ctx.Map.ClaimWork(_options.MinSplitBytes);
            if (segment is null)
            {
                if (ctx.ActiveWorkers == 0) return;             // nothing running, nothing to steal
                try { await Task.Delay(100, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            Interlocked.Increment(ref ctx.ActiveWorkersField);
            try
            {
                await TransferWithRetryAsync(ctx, segment, token).ConfigureAwait(false);
                Interlocked.Exchange(ref ctx.ConsecutiveFailuresField, 0);
                ctx.Failure = null;              // recovered; do not report a stale error
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;                          // a pause, or another worker gave up
            }
            catch (Exception ex)
            {
                // Includes a request that timed out: that is a failure to retry and count,
                // not a pause, or a cut-off file could be reported as complete.
                int failures = Interlocked.Increment(ref ctx.ConsecutiveFailuresField);
                ctx.Failure ??= ex;
                if (failures >= _options.FailureBudget)
                {
                    linked.Cancel();
                    return;
                }
            }
            finally
            {
                Interlocked.Decrement(ref ctx.ActiveWorkersField);
                ctx.Map.Release(segment);
            }
        }
    }

    private async Task TransferWithRetryAsync(
        TransferContext ctx, Segment segment, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await TransferSegmentAsync(ctx, segment, token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt < _options.MaxRetriesPerSegment)
            {
                // Without Range support the retry re-requests the whole body, so the
                // recorded offset has to go back to the start with it.
                if (!ctx.Map.SupportsRanges) ctx.Map.ResetReceived(segment);

                var delay = TimeSpan.FromMilliseconds(
                    Math.Min(
                        _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt),
                        _options.RetryMaxDelay.TotalMilliseconds));
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
    }

    private async Task TransferSegmentAsync(
        TransferContext ctx, Segment segment, CancellationToken token)
    {
        long startOffset = segment.WriteOffset;
        if (ctx.Map.LengthKnown && startOffset > segment.End) return;    // already satisfied

        HttpResponseMessage? response = null;
        bool usedPrime = false;

        // Splice in the probe's body rather than paying for a second round trip.
        if (startOffset == 0 && ctx.TakePrimeResponse() is { } primed)
        {
            response = primed;
            usedPrime = true;
        }

        try
        {
            if (response is null)
            {
                var msg = new HttpRequestMessage(HttpMethod.Get, ctx.Request.Url);
                RangeProbe.ApplyHeaders(msg, ctx.Request);

                if (ctx.Map.SupportsRanges && ctx.Map.LengthKnown)
                    msg.Headers.Range = new RangeHeaderValue(startOffset, segment.End);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(_options.RequestTimeout);

                response = await _http
                    .SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"Segment {segment} got {(int)response.StatusCode} {response.StatusCode}");

                // A 200 where we asked for a mid-file range means the server ignored Range.
                // Writing that body at a non-zero offset would corrupt the file.
                if (startOffset > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException(
                        "Server ignored the Range header on resume; cannot continue this segment.");
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(token).ConfigureAwait(false);

            byte[] buffer = new byte[_options.BufferSize];
            long position = startOffset;
            long unflushed = 0;
            var sinceFlush = Stopwatch.StartNew();
            bool streamEnded = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();

                // Stop early if a split shrank this segment's End under us.
                int want = buffer.Length;
                if (ctx.Map.LengthKnown)
                {
                    long remaining = segment.End - position + 1;
                    if (remaining <= 0) break;
                    want = (int)Math.Min(want, remaining);
                }

                if (ctx.Limiter is not null)
                    want = await ctx.Limiter.AcquireAsync(want, token).ConfigureAwait(false);

                int read = await stream.ReadAsync(buffer.AsMemory(0, want), token).ConfigureAwait(false);
                if (read == 0) { streamEnded = true; break; }

                await ctx.WriteAsync(buffer.AsMemory(0, read), position, token).ConfigureAwait(false);
                position += read;
                unflushed += read;

                if (unflushed >= _options.FlushBytes || sinceFlush.Elapsed >= _options.FlushInterval)
                {
                    // Durable first, then advance the resumable offset. Never the other way.
                    ctx.FlushToDisk();
                    ctx.Map.AddReceived(segment, unflushed);
                    unflushed = 0;
                    sinceFlush.Restart();
                }
            }

            ctx.FlushToDisk();
            if (unflushed > 0) ctx.Map.AddReceived(segment, unflushed);

            // Unknown length: the end of the stream *is* the end of the file. Seal it, or the
            // segment stays forever incomplete and workers re-request the body for ever.
            if (streamEnded && !ctx.Map.LengthKnown)
                ctx.Map.SealLength(ctx.Map.TotalReceived);
        }
        finally
        {
            if (usedPrime || response is not null) response?.Dispose();
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // ---- per-download mutable state ---------------------------------------

    private sealed class TransferContext
    {
        public readonly DownloadRequest Request;
        public readonly SegmentMap Map;
        public readonly string PartPath;
        public readonly string SidecarPath;
        public readonly EngineOptions Options;
        public readonly HttpClient Http;
        public readonly TokenBucket? Limiter;

        public HttpResponseMessage? PrimeResponse;
        public Exception? Failure;

        public int ActiveWorkersField;
        public int ConsecutiveFailuresField;
        public int ActiveWorkers => Volatile.Read(ref ActiveWorkersField);

        private readonly SafeFileHandle _handle;

        public TransferContext(
            DownloadRequest request, SegmentMap map, string partPath,
            EngineOptions options, HttpClient http, TokenBucket? limiter)
        {
            Request = request;
            Map = map;
            PartPath = partPath;
            SidecarPath = Path.ChangeExtension(partPath, null) + ".slpart";
            Options = options;
            Http = http;
            Limiter = limiter;

            // One handle, written at explicit absolute offsets. The ranges are disjoint, so
            // no coordination is needed -- but the writes must not share a file *position*,
            // which is exactly what a seeking FileStream would do.
            _handle = File.OpenHandle(
                PartPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                FileOptions.Asynchronous);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, long offset, CancellationToken ct)
            => RandomAccess.WriteAsync(_handle, buffer, offset, ct);

        public void FlushToDisk()
        {
            try { RandomAccess.FlushToDisk(_handle); } catch (NotSupportedException) { }
        }

        public HttpResponseMessage? TakePrimeResponse() =>
            Interlocked.Exchange(ref PrimeResponse, null);

        public void DisposeStreams()
        {
            try { FlushToDisk(); } catch { /* best effort */ }
            try { _handle.Dispose(); } catch { }
            PrimeResponse?.Dispose();
            PrimeResponse = null;
        }
    }
}
