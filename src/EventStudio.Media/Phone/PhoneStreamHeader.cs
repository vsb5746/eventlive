using System.Buffers.Binary;

namespace EventStudio.Media.Phone;

/// <summary>
/// Finds where the container header ends in the first MediaRecorder chunk (FR-PHONE-03).
/// When FFmpeg is restarted while the phone keeps streaming, the new FFmpeg is given this header followed by the
/// next fragment. The header must not include the first chunk's media: a timestamp jump from that media to the
/// current fragment would make FFmpeg fill the gap with duplicated frames (verified with FFmpeg 6.1).
/// </summary>
public static class PhoneStreamHeader
{
    /// <summary>Length of the header (fragmented MP4: up to the first <c>moof</c>; WebM: up to the first Cluster).</summary>
    /// <returns>The header length, or the whole chunk when no media starts inside it. 0 if the format is unknown.</returns>
    public static int HeaderLength(ReadOnlySpan<byte> chunk)
    {
        if (LooksLikeMp4(chunk)) return Mp4HeaderLength(chunk);
        if (LooksLikeWebm(chunk)) return WebmHeaderLength(chunk);
        return 0;
    }

    public static bool LooksLikeMp4(ReadOnlySpan<byte> b) => b.Length >= 8 && b[4..8].SequenceEqual("ftyp"u8);

    public static bool LooksLikeWebm(ReadOnlySpan<byte> b) => b.Length >= 4 && b[..4].SequenceEqual(EbmlMagic);

    private static ReadOnlySpan<byte> EbmlMagic => [0x1A, 0x45, 0xDF, 0xA3];

    private static int Mp4HeaderLength(ReadOnlySpan<byte> b)
    {
        var pos = 0;
        while (pos + 8 <= b.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(b[pos..]);
            var type = b.Slice(pos + 4, 4);
            if (type.SequenceEqual("moof"u8) || type.SequenceEqual("mdat"u8)) return pos;
            if (size == 1)
            {
                if (pos + 16 > b.Length) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(b[(pos + 8)..]);
            }
            else if (size == 0)
            {
                return b.Length; // box runs to the end
            }
            if (size < 8 || pos + size > b.Length) break;
            pos += (int)size;
        }
        return b.Length;
    }

    private const uint SegmentId = 0x18538067;
    private const uint ClusterId = 0x1F43B675;

    private static int WebmHeaderLength(ReadOnlySpan<byte> b)
    {
        var pos = 0;
        while (pos < b.Length)
        {
            if (!TryReadId(b, pos, out var id, out var idLen)) break;
            if (id == ClusterId) return pos;
            if (!TryReadSize(b, pos + idLen, out var size, out var sizeLen)) break;
            var dataStart = pos + idLen + sizeLen;
            if (id == SegmentId)
            {
                pos = dataStart; // descend: Info, Tracks, … then Clusters
                continue;
            }
            if (size < 0 || dataStart + size > b.Length) break; // unknown size outside Segment/Cluster, or truncated
            pos = dataStart + (int)size;
        }
        return b.Length;
    }

    private static bool TryReadId(ReadOnlySpan<byte> b, int pos, out uint id, out int len)
    {
        id = 0;
        len = 0;
        if (pos >= b.Length) return false;
        var first = b[pos];
        len = first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;
        if (len == 0 || pos + len > b.Length) return false;
        for (var i = 0; i < len; i++) id = (id << 8) | b[pos + i];
        return true;
    }

    /// <param name="size">-1 for EBML "unknown size" (live streams).</param>
    private static bool TryReadSize(ReadOnlySpan<byte> b, int pos, out long size, out int len)
    {
        size = 0;
        len = 0;
        if (pos >= b.Length) return false;
        var first = b[pos];
        for (len = 1; len <= 8; len++)
        {
            if ((first & (0x80 >> (len - 1))) != 0) break;
        }
        if (len > 8 || pos + len > b.Length) return false;
        long value = first & (0xFF >> len);
        var allOnes = value == (0xFF >> len);
        for (var i = 1; i < len; i++)
        {
            value = (value << 8) | b[pos + i];
            allOnes &= b[pos + i] == 0xFF;
        }
        size = allOnes ? -1 : value;
        return true;
    }
}
