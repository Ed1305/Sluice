using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Sluice.Media;

public sealed class SegmentProgress
{
    public int Completed { get; init; }
    public int Total { get; init; }
    public long BytesWritten { get; init; }
    public double BytesPerSecond { get; init; }
    public string? Stage { get; init; }

    public double Percent => Total > 0 ? Completed * 100.0 / Total : 0;
}

/// <summary>
/// Downloads an ordered segment list into one contiguous file.
///
/// Segments are fetched concurrently but written strictly in order: a completed segment
/// that arrives early waits in a bounded window until its turn. That keeps the output
/// correct without needing the whole video in memory or a second copy on disk, which is
/// what a download-everything-then-concatenate approach costs.
/// </summary>
public sealed class SegmentDownloader
{
    private readonly HttpClient _http;
    private readonly SegmentCrypto _crypto;
    private readonly int _concurrency;
    private readonly int _window;

    private readonly RequestContext? _context;

    public SegmentDownloader(HttpClient http, int concurrency = 6, RequestContext? context = null)
    {
        _http = http;
        _context = context;
        _crypto = new SegmentCrypto(http, context);
        _concurrency = Math.Max(1, concurrency);
        _window = Math.Max(_concurrency * 3, 12);
    }

    public async Task<long> DownloadAsync(
        IReadOnlyList<MediaSegment> segments,
        string outputPath,
        IProgress<SegmentProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (segments.Count == 0) throw new InvalidOperationException("No segments to download.");

        string statePath = outputPath + ".slmedia";
        var state = ResumeState.Load(statePath, segments.Count);

        // Resume means: keep the first N segments already on disk and carry on from there.
        if (state.CompletedSegments > 0 && File.Exists(outputPath))
        {
            var info = new FileInfo(outputPath);
            if (info.Length < state.BytesWritten) state = new ResumeState(0, 0);
        }
        else
        {
            state = new ResumeState(0, 0);
        }

        await using var output = new FileStream(
            outputPath,
            state.CompletedSegments > 0 ? FileMode.Open : FileMode.Create,
            FileAccess.Write, FileShare.Read);

        if (state.CompletedSegments > 0) output.Seek(state.BytesWritten, SeekOrigin.Begin);
        else output.SetLength(0);

        var cursor = new WriteCursor
        {
            Next = state.CompletedSegments,
            Written = state.BytesWritten,
            Completed = state.CompletedSegments
        };

        var pending = new Dictionary<int, byte[]>();
        var pendingLock = new object();
        using var slots = new SemaphoreSlim(_concurrency);
        var clock = Stopwatch.StartNew();
        long baseline = cursor.Written;

        var workers = new List<Task>();
        Exception? failure = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            for (int index = state.CompletedSegments; index < segments.Count; index++)
            {
                linked.Token.ThrowIfCancellationRequested();

                // Do not race ahead of the writer: bound how far out of order we may get.
                // Keep draining while we wait, or the cursor never moves and this never ends.
                while (index - cursor.Next >= _window)
                {
                    await DrainAsync(pending, pendingLock, output, cursor, statePath).ConfigureAwait(false);
                    if (index - cursor.Next < _window) break;
                    await Task.Delay(20, linked.Token).ConfigureAwait(false);
                }

                await slots.WaitAsync(linked.Token).ConfigureAwait(false);

                int captured = index;
                workers.Add(Task.Run(async () =>
                {
                    try
                    {
                        var bytes = await FetchAsync(segments[captured], linked.Token).ConfigureAwait(false);
                        lock (pendingLock) pending[captured] = bytes;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        try { linked.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, CancellationToken.None));

                // Drain whatever is now writable, in order.
                await DrainAsync(pending, pendingLock, output, cursor, statePath).ConfigureAwait(false);

                progress?.Report(new SegmentProgress
                {
                    Completed = cursor.Completed,
                    Total = segments.Count,
                    BytesWritten = cursor.Written,
                    BytesPerSecond =
                        (cursor.Written - baseline) / Math.Max(clock.Elapsed.TotalSeconds, 0.001),
                    Stage = "downloading"
                });
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not a pause: a worker failed and cancelled the others. Its error is reported below.
        }
        finally
        {
            // Workers never throw (they record failures instead), so this only waits for them.
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        // A real pause wins over whatever the cancelled workers recorded.
        ct.ThrowIfCancellationRequested();
        if (failure is OperationCanceledException timedOut)
            throw new IOException("A segment request timed out.", timedOut);
        if (failure is not null) throw failure;

        await DrainAsync(pending, pendingLock, output, cursor, statePath).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);

        if (cursor.Completed < segments.Count)
            throw new IOException(
                $"Only {cursor.Completed} of {segments.Count} segments were written.");

        progress?.Report(new SegmentProgress
        {
            Completed = cursor.Completed,
            Total = segments.Count,
            BytesWritten = cursor.Written,
            Stage = "complete"
        });

        TryDelete(statePath);
        return cursor.Written;
    }

    private sealed class WriteCursor
    {
        public int Next;
        public long Written;
        public int Completed;
    }

    private static async Task DrainAsync(
        Dictionary<int, byte[]> pending, object sync, FileStream output,
        WriteCursor cursor, string statePath)
    {
        while (true)
        {
            byte[]? chunk;
            lock (sync)
            {
                if (!pending.TryGetValue(cursor.Next, out chunk)) return;
                pending.Remove(cursor.Next);
            }

            await output.WriteAsync(chunk).ConfigureAwait(false);
            cursor.Written += chunk.Length;
            cursor.Next++;
            cursor.Completed++;

            // Flush and record progress every so often, so a kill resumes near where it died.
            if (cursor.Completed % 10 == 0)
            {
                await output.FlushAsync().ConfigureAwait(false);
                new ResumeState(cursor.Completed, cursor.Written).Save(statePath);
            }
        }
    }

    /// <summary>One segment, fetched, decrypted and cleaned as the download would.</summary>
    public Task<byte[]> FetchSegmentAsync(MediaSegment segment, CancellationToken ct = default)
        => FetchAsync(segment, ct);

    private async Task<byte[]> FetchAsync(MediaSegment segment, CancellationToken ct)
    {
        const int maxAttempts = 4;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, segment.Url);
                _context?.Apply(request);
                if (segment.ByteRangeOffset is long offset && segment.ByteRangeLength is long length)
                    request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);

                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

                if (segment.Encryption is { Kind: ProtectionKind.Aes128 } encryption)
                    bytes = await _crypto
                        .DecryptAsync(bytes, encryption, segment.SequenceNumber, ct)
                        .ConfigureAwait(false);

                // A segment dressed up as an image keeps its picture header in front of the
                // transport stream; joined as-is, the video track gets lost.
                if (!segment.IsInitialisation) bytes = TsCleaner.Clean(bytes);

                return bytes;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ProtectedContentException) { throw; }      // never worth retrying
            catch when (attempt < maxAttempts - 1)
            {
                await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed record ResumeState(int CompletedSegments, long BytesWritten)
    {
        public void Save(string path)
        {
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this));
                File.Move(tmp, path, overwrite: true);
            }
            catch { /* best effort */ }
        }

        public static ResumeState Load(string path, int totalSegments)
        {
            try
            {
                if (!File.Exists(path)) return new ResumeState(0, 0);
                var state = JsonSerializer.Deserialize<ResumeState>(File.ReadAllText(path));
                if (state is null || state.CompletedSegments < 0 ||
                    state.CompletedSegments > totalSegments || state.BytesWritten < 0)
                    return new ResumeState(0, 0);
                return state;
            }
            catch
            {
                return new ResumeState(0, 0);
            }
        }
    }
}
