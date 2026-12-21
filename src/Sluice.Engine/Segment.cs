namespace Sluice.Engine;

/// <summary>
/// One contiguous byte range of the target file, owned by at most one worker at a time.
/// All mutation goes through <see cref="SegmentMap"/> under its lock.
/// </summary>
public sealed class Segment
{
    public long Start { get; internal set; }
    public long End { get; internal set; }          // inclusive
    public long Received { get; internal set; }
    internal bool Claimed { get; set; }

    public long Length => End - Start + 1;
    public long Outstanding => Length - Received;
    public bool IsComplete => Outstanding <= 0;

    /// <summary>Absolute file offset the next byte for this segment is written at.</summary>
    public long WriteOffset => Start + Received;

    public Segment(long start, long end, long received = 0)
    {
        Start = start;
        End = end;
        Received = received;
    }

    public override string ToString() => $"[{Start}..{End}] recv={Received} out={Outstanding}";
}
