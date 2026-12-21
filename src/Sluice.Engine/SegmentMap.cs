using System.Buffers.Binary;

namespace Sluice.Engine;

/// <summary>
/// The crash-safe segment map. Persisted beside the data file as a small binary sidecar.
///
/// The invariant that makes resume safe: a segment's Received is only ever increased
/// after the corresponding bytes are durably on disk. So the sidecar can only ever
/// *understate* progress, never overstate it. An understated offset re-downloads a few
/// bytes over data that is already correct; an overstated one would silently corrupt the
/// file, and the write ordering here makes that impossible.
/// </summary>
public sealed class SegmentMap
{
    private static readonly byte[] Magic = "SLUICE01"u8.ToArray();
    private const int SegmentRecordSize = 24;

    private readonly object _sync = new();
    private readonly List<Segment> _segments = new();

    public long TotalLength { get; private set; }
    public bool LengthKnown { get; private set; }
    public bool SupportsRanges { get; private set; }
    public ulong UrlHash { get; private set; }

    private SegmentMap() { }

    public static SegmentMap Create(long totalLength, bool lengthKnown, bool supportsRanges, string url)
    {
        var map = new SegmentMap
        {
            TotalLength = lengthKnown ? totalLength : -1,
            LengthKnown = lengthKnown,
            SupportsRanges = supportsRanges,
            UrlHash = Fnv1A64(url)
        };
        if (lengthKnown && totalLength > 0)
            map._segments.Add(new Segment(0, totalLength - 1));
        else if (!lengthKnown)
            map._segments.Add(new Segment(0, long.MaxValue - 1));
        // Known length of 0: nothing to fetch, so no segments, and IsComplete holds at once.
        return map;
    }

    public IReadOnlyList<Segment> Snapshot()
    {
        lock (_sync) return _segments.Select(s => new Segment(s.Start, s.End, s.Received)).ToList();
    }

    public int Count { get { lock (_sync) return _segments.Count; } }

    public long TotalReceived
    {
        get { lock (_sync) return _segments.Sum(s => s.Received); }
    }

    public bool IsComplete
    {
        get { lock (_sync) return _segments.All(s => s.IsComplete); }
    }

    /// <summary>
    /// Hand a worker some work: an unclaimed incomplete segment if one exists, otherwise
    /// split the largest outstanding claimed segment and take the second half. Returns null
    /// when there is nothing left worth parallelising.
    /// </summary>
    public Segment? ClaimWork(long minSplitBytes)
    {
        lock (_sync)
        {
            var free = _segments.FirstOrDefault(s => !s.Claimed && !s.IsComplete);
            if (free is not null)
            {
                free.Claimed = true;
                return free;
            }

            if (!SupportsRanges || !LengthKnown) return null;

            var biggest = _segments
                .Where(s => s.Claimed && !s.IsComplete)
                .OrderByDescending(s => s.Outstanding)
                .FirstOrDefault();

            if (biggest is null || biggest.Outstanding < minSplitBytes * 2) return null;

            // Split the *remaining* range, never the original span: the owning worker has
            // already written up to WriteOffset.
            long remainingStart = biggest.WriteOffset;
            long remainingEnd = biggest.End;
            long remaining = remainingEnd - remainingStart + 1;
            long splitAt = remainingStart + remaining / 2;

            if (splitAt <= remainingStart || splitAt > remainingEnd) return null;

            var created = new Segment(splitAt, remainingEnd) { Claimed = true };
            biggest.End = splitAt - 1;          // only ever shrinks; the owner stops early
            _segments.Add(created);
            _segments.Sort((a, b) => a.Start.CompareTo(b.Start));
            return created;
        }
    }

    /// <summary>Advance a segment's durable offset. Call only after the bytes are flushed.</summary>
    public void AddReceived(Segment segment, long bytes)
    {
        if (bytes <= 0) return;
        lock (_sync)
        {
            segment.Received += bytes;
            if (segment.Received > segment.Length && LengthKnown)
                segment.Received = segment.Length;
        }
    }

    /// <summary>Release a segment without completing it, so another worker can pick it up.</summary>
    public void Release(Segment segment)
    {
        lock (_sync) segment.Claimed = false;
    }

    /// <summary>
    /// Rewind a segment to its start. Needed when the transfer is not resumable: a retry
    /// there has to re-request the whole body from zero, so the recorded offset must go
    /// back with it or the retry would write the start of the file over the middle.
    /// </summary>
    public void ResetReceived(Segment segment)
    {
        lock (_sync) segment.Received = 0;
    }

    /// <summary>For the unknown-length case: the final length, once the stream has ended.</summary>
    public void SealLength(long finalLength)
    {
        lock (_sync)
        {
            TotalLength = finalLength;
            LengthKnown = true;
            if (finalLength <= 0)
            {
                // An empty body: a 1-byte segment here could never be satisfied and the
                // workers would re-request it for ever. No segments means complete.
                _segments.RemoveAll(s => s.End == long.MaxValue - 1);
                return;
            }
            foreach (var s in _segments)
                if (s.End == long.MaxValue - 1)
                    s.End = Math.Max(finalLength - 1, s.Start);
        }
    }

    // ---- persistence -------------------------------------------------------

    public void Save(string sidecarPath)
    {
        byte[] payload;
        lock (_sync)
        {
            payload = new byte[8 + 4 + 8 + 8 + 4 + _segments.Count * SegmentRecordSize + 4];
            var span = payload.AsSpan();
            Magic.CopyTo(span);
            int o = 8;

            uint flags = 0;
            if (SupportsRanges) flags |= 1;
            if (LengthKnown) flags |= 2;
            BinaryPrimitives.WriteUInt32LittleEndian(span[o..], flags); o += 4;
            BinaryPrimitives.WriteInt64LittleEndian(span[o..], LengthKnown ? TotalLength : -1); o += 8;
            BinaryPrimitives.WriteUInt64LittleEndian(span[o..], UrlHash); o += 8;
            BinaryPrimitives.WriteUInt32LittleEndian(span[o..], (uint)_segments.Count); o += 4;

            foreach (var s in _segments)
            {
                BinaryPrimitives.WriteInt64LittleEndian(span[o..], s.Start); o += 8;
                BinaryPrimitives.WriteInt64LittleEndian(span[o..], s.End); o += 8;
                BinaryPrimitives.WriteInt64LittleEndian(span[o..], s.Received); o += 8;
            }

            uint crc = Fnv1A32(span[..o]);
            BinaryPrimitives.WriteUInt32LittleEndian(span[o..], crc);
        }

        // Atomic: write a temp then move over the target, so a crash mid-write cannot
        // leave a torn sidecar.
        string tmp = sidecarPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(payload, 0, payload.Length);
            fs.Flush(true);
        }
        File.Move(tmp, sidecarPath, overwrite: true);
    }

    /// <summary>
    /// Load a sidecar. Returns null if it is missing, truncated, corrupt, or belongs to a
    /// different URL — in every one of those cases the safe answer is to start over rather
    /// than trust an offset.
    /// </summary>
    public static SegmentMap? TryLoad(string sidecarPath, string url, long? expectedLength)
    {
        try
        {
            if (!File.Exists(sidecarPath)) return null;
            byte[] data = File.ReadAllBytes(sidecarPath);
            if (data.Length < 8 + 4 + 8 + 8 + 4 + 4) return null;
            if (!data.AsSpan(0, 8).SequenceEqual(Magic)) return null;

            int o = 8;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o)); o += 4;
            long length = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(o)); o += 8;
            ulong urlHash = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)); o += 8;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o)); o += 4;

            long needed = (long)o + (long)count * SegmentRecordSize + 4;
            if (count > 100_000 || data.Length != needed) return null;

            int crcOffset = o + (int)count * SegmentRecordSize;
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(crcOffset));
            if (Fnv1A32(data.AsSpan(0, crcOffset)) != stored) return null;

            if (urlHash != Fnv1A64(url)) return null;
            if (expectedLength is long el && (flags & 2) != 0 && length != el) return null;

            var map = new SegmentMap
            {
                SupportsRanges = (flags & 1) != 0,
                LengthKnown = (flags & 2) != 0,
                TotalLength = length,
                UrlHash = urlHash
            };

            for (int i = 0; i < count; i++)
            {
                long start = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(o)); o += 8;
                long end = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(o)); o += 8;
                long recv = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(o)); o += 8;

                if (end < start || start < 0 || recv < 0) return null;
                // Drop an impossible claim rather than trusting it.
                if (recv > end - start + 1) recv = 0;
                map._segments.Add(new Segment(start, end, recv));
            }

            if (map._segments.Count == 0) return null;
            return map;
        }
        catch
        {
            return null;    // unreadable sidecar is the same as no sidecar
        }
    }

    // ---- hashing -----------------------------------------------------------

    internal static uint Fnv1A32(ReadOnlySpan<byte> data)
    {
        const uint offset = 2166136261, prime = 16777619;
        uint h = offset;
        foreach (byte b in data) { h ^= b; h *= prime; }
        return h;
    }

    internal static ulong Fnv1A64(string s)
    {
        const ulong offset = 14695981039346656037, prime = 1099511628211;
        ulong h = offset;
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(s)) { h ^= b; h *= prime; }
        return h;
    }
}
