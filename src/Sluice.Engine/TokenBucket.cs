using System.Diagnostics;

namespace Sluice.Engine;

/// <summary>
/// Aggregate rate limiter shared by every segment worker of one download.
///
/// One bucket per download, not per connection. Per-connection limits are the common bug:
/// eight connections capped at 100 KB/s each is 800 KB/s, not 100.
/// </summary>
public sealed class TokenBucket
{
    private readonly object _sync = new();
    private readonly long _ratePerSecond;
    private readonly long _capacity;
    private double _tokens;
    private long _lastTimestamp;

    public TokenBucket(long bytesPerSecond)
    {
        if (bytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        _ratePerSecond = bytesPerSecond;
        _capacity = bytesPerSecond;          // allow at most one second of burst
        _tokens = bytesPerSecond;
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Reserve up to <paramref name="want"/> bytes, waiting if the bucket is dry.
    /// Returns how many bytes the caller may transfer now (always at least 1).
    /// </summary>
    public async Task<int> AcquireAsync(int want, CancellationToken ct)
    {
        while (true)
        {
            int granted;
            double deficit;
            lock (_sync)
            {
                Refill();
                if (_tokens >= 1)
                {
                    granted = (int)Math.Min(want, (long)_tokens);
                    _tokens -= granted;
                    return Math.Max(granted, 1);
                }
                deficit = 1 - _tokens;
            }

            int waitMs = (int)Math.Ceiling(deficit / _ratePerSecond * 1000);
            await Task.Delay(Math.Clamp(waitMs, 5, 250), ct).ConfigureAwait(false);
        }
    }

    private void Refill()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;
        _tokens = Math.Min(_capacity, _tokens + elapsed * _ratePerSecond);
    }
}
