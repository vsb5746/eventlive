using System.Text;

namespace EventStudio.Core.Media;

/// <summary>Sliding-window view of the live playlist, shared by the cloud mirror and the guest web server (D-066, D-072).</summary>
public static class LivePlaylist
{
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
        foreach (var h in header) sb.Append(h).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append((mediaSequence + skip).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        if (discontinuitySequence > 0)
            sb.Append("#EXT-X-DISCONTINUITY-SEQUENCE:").Append(discontinuitySequence.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        for (var i = skip; i < blocks.Count; i++)
            foreach (var l in blocks[i]) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private static bool IsSegmentTag(string line) =>
        line.StartsWith("#EXTINF", StringComparison.Ordinal) || line.StartsWith("#EXT-X-PROGRAM-DATE-TIME", StringComparison.Ordinal)
        || line == "#EXT-X-DISCONTINUITY" || line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal) || line == "#EXT-X-GAP";


    /// <summary>The live window while live; the whole playlist once it has ended (the replay).</summary>
    public static string ForGuests(string playlist) =>
        playlist.Contains(EndTag, StringComparison.Ordinal) ? playlist : LiveWindow(playlist, LiveWindowSegments);
}
