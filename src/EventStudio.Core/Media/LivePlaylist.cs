using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EventStudio.Core.Media;

/// <summary>
/// Sliding-window view of the live playlist, shared by the cloud mirror and the guest web server (D-066, D-072), and the
/// chunks a playlist lists (D-110: one parser for the cloud mirror and the live session).
/// </summary>
public static partial class LivePlaylist
{
    [GeneratedRegex(@"^seg_(\d{5,9})\.ts$")]
    private static partial Regex SegmentName();

    /// <summary>Chunk file names the playlist lists, in order, with their numbers.</summary>
    public static IEnumerable<(string Name, int Number)> Segments(string playlist)
    {
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var m = SegmentName().Match(line);
            if (m.Success) yield return (line, int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Number of the newest chunk listed (-1: none, or no playlist).</summary>
    public static int NewestSegment(string? playlist) =>
        playlist is null ? -1 : Segments(playlist).Select(s => s.Number).DefaultIfEmpty(-1).Last();

    /// <summary>Marks a finished playlist (the replay).</summary>
    public const string EndTag = "#EXT-X-ENDLIST";

    /// <summary>
    /// Chunks listed while live, for the cloud and for guests watching from this PC (D-066, D-072): 150 × 2 s = 5 minutes
    /// a guest can rewind; the full playlist (the replay) is used once the event ends. Keeps each playlist reload small
    /// (~15 KB instead of ~560 KB by hour 3 for the PC's own playlist).
    /// </summary>
    public const int LiveWindowSegments = 150;

    /// <summary>
    /// The newest <paramref name="keep"/> chunks of a live playlist as a sliding-window playlist. Chunk sequence numbers
    /// (EXT-X-MEDIA-SEQUENCE, EXT-X-DISCONTINUITY-SEQUENCE) stay those of the full playlist, so players move seamlessly
    /// to the full playlist uploaded at End. EXT-X-PLAYLIST-TYPE:EVENT is dropped (an EVENT playlist may not lose chunks).
    /// EXT-X-TARGETDURATION is that of the chunks in the window (D-080).
    /// </summary>
    public static string LiveWindow(string playlist, int keep)
    {
        var header = new List<string>();
        var blocks = new List<List<string>>();
        var current = new List<string>();
        long mediaSequence = 0, discontinuitySequence = 0;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (blocks.Count == 0 && current.Count == 0 && line[0] == '#' && !IsSegmentTag(line))
            {
                if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)) long.TryParse(line.AsSpan(22), System.Globalization.CultureInfo.InvariantCulture, out mediaSequence);
                else if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.Ordinal)) long.TryParse(line.AsSpan(30), System.Globalization.CultureInfo.InvariantCulture, out discontinuitySequence);
                else if (!line.StartsWith("#EXT-X-PLAYLIST-TYPE", StringComparison.Ordinal)) header.Add(line);
                continue;
            }
            if (line == EndTag) continue;
            current.Add(line);
            if (line[0] != '#')
            {
                blocks.Add(current);
                current = [];
            }
        }

        var skip = Math.Max(0, blocks.Count - Math.Max(1, keep));
        for (var i = 0; i < skip; i++)
            if (blocks[i].Contains("#EXT-X-DISCONTINUITY")) discontinuitySequence++;
        var sb = new StringBuilder();
        var target = TargetDuration(blocks, skip);
        foreach (var h in header)
            sb.Append(target is { } t && h.StartsWith(TargetTag, StringComparison.Ordinal) ? TargetTag + t.ToString(System.Globalization.CultureInfo.InvariantCulture) : h).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append((mediaSequence + skip).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        if (discontinuitySequence > 0)
            sb.Append("#EXT-X-DISCONTINUITY-SEQUENCE:").Append(discontinuitySequence.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        for (var i = skip; i < blocks.Count; i++)
            foreach (var l in blocks[i]) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private const string TargetTag = "#EXT-X-TARGETDURATION:";

    /// <summary>
    /// D-080 (review 0.13.0 item 4): the target duration of the chunks in the window — the longest, rounded to the
    /// nearest second (RFC 8216 §4.3.3.1). FFmpeg's playlist keeps the longest chunk of the whole event, so one 3–4 s
    /// chunk after a reconnect raised it for good, and Safari, which stays about three target durations behind live,
    /// fell ~6 s further behind. Null when no chunk has a duration (the header's value is kept).
    /// </summary>
    private static int? TargetDuration(List<List<string>> blocks, int skip)
    {
        int? longest = null;
        for (var i = skip; i < blocks.Count; i++)
            foreach (var l in blocks[i])
            {
                if (!l.StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
                var value = l.AsSpan(8);
                var comma = value.IndexOf(',');
                if (comma >= 0) value = value[..comma];
                if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) continue;
                var rounded = Math.Max(1, (int)Math.Round(d, MidpointRounding.AwayFromZero));
                longest = Math.Max(longest ?? 0, rounded);
            }
        return longest;
    }

    private static bool IsSegmentTag(string line) =>
        line.StartsWith("#EXTINF", StringComparison.Ordinal) || line.StartsWith("#EXT-X-PROGRAM-DATE-TIME", StringComparison.Ordinal)
        || line == "#EXT-X-DISCONTINUITY" || line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal) || line == "#EXT-X-GAP";


    /// <summary>The live window while live; the whole playlist once it has ended (the replay).</summary>
    public static string ForGuests(string playlist) =>
        playlist.Contains(EndTag, StringComparison.Ordinal) ? playlist : LiveWindow(playlist, LiveWindowSegments);
}
