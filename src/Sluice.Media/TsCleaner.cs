namespace Sluice.Media;

/// <summary>
/// Some video hosts disguise their MPEG-TS segments as images: each segment is served as
/// .png/.jpg with a small picture header in front of the real transport stream, so a
/// browser player (which hunts for the 0x47 sync byte) plays it but a plain concatenation
/// starts with an image. ffmpeg then reads the joined file as a picture, or loses the video
/// track and keeps only the sound. This trims anything before the first run of TS packets.
///
/// Only bytes in front of a clear run of 188-byte packets are dropped, and only from data
/// that does not already start like TS or fragmented MP4, so normal segments pass untouched.
/// </summary>
public static class TsCleaner
{
    private const byte Sync = 0x47;
    private const int PacketSize = 188;
    private const int MaxJunk = 64 * 1024;

    private static readonly string[] Mp4Boxes = { "ftyp", "styp", "moof", "sidx", "moov", "emsg", "prft" };

    /// <summary>The offset where the transport stream starts, or 0 if nothing should be cut.</summary>
    public static int JunkLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < PacketSize * 2) return 0;
        if (StartsLikeTs(data, 0)) return 0;
        if (LooksLikeMp4(data)) return 0;

        int limit = Math.Min(MaxJunk, data.Length - PacketSize * 2);
        for (int offset = 1; offset <= limit; offset++)
        {
            if (data[offset] == Sync && StartsLikeTs(data, offset)) return offset;
        }
        return 0;
    }

    /// <summary>The segment with any disguise removed (the same array when there was none).</summary>
    public static byte[] Clean(byte[] data)
    {
        int junk = JunkLength(data);
        return junk == 0 ? data : data[junk..];
    }

    /// <summary>Two or three packets in a row, each starting with the sync byte.</summary>
    private static bool StartsLikeTs(ReadOnlySpan<byte> data, int offset)
    {
        int packets = Math.Min(3, (data.Length - offset) / PacketSize);
        if (packets < 2) return false;
        for (int i = 0; i < packets; i++)
            if (data[offset + i * PacketSize] != Sync) return false;
        return true;
    }

    private static bool LooksLikeMp4(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return false;
        var type = System.Text.Encoding.ASCII.GetString(data.Slice(4, 4));
        return Array.IndexOf(Mp4Boxes, type) >= 0;
    }
}
