using System.Globalization;
using System.Text;

namespace EventStudio.Core.Media;

/// <summary>One lower-quality copy of the guest stream, made by the PC from the phone's picture (D-097).</summary>
public sealed record GuestRendition(string Name, int Width, int Height, int VideoKbps, int AudioKbps)
{
    /// <summary>Peak bits per second for the master playlist's BANDWIDTH: video + audio + ~10% container overhead.</summary>
    public int Bandwidth => (VideoKbps + AudioKbps) * 1100;

    /// <summary>Playlist of this copy, relative to the live folder (and to the master playlist).</summary>
    public string PlaylistPath => $"{Name}/{GuestRenditions.PlaylistName}";
}

/// <summary>
/// D-097 (owner request: smoother viewing): with phone pass-through, guests used to get only the phone's own video, so a
/// guest whose internet couldn't carry it buffered. The PC now also makes the lower presets' sizes (1080p → 720p and 480p,
/// 720p → 480p), and guests' players pick the best one their connection can carry (HLS master playlist). The top quality
/// stays the phone's own picture, copied as before (index.m3u8 in the live folder); each lower copy has its own folder.
/// </summary>
public static class GuestRenditions
{
    /// <summary>The playlist guests open when there are lower copies; it lists every quality.</summary>
    public const string MasterName = "master.m3u8";
    public const string PlaylistName = "index.m3u8";

    /// <summary>The copies made below <paramref name="top"/>: the smaller presets, best first.</summary>
    public static IReadOnlyList<GuestRendition> Below(QualityPreset top)
    {
        var topKbps = QualityPresets.Get(top).VideoKbps;
        return QualityPresets.All
            .Where(p => p.VideoKbps < topKbps)
            .OrderByDescending(p => p.VideoKbps)
            .Select(p => new GuestRendition(FolderName(p), p.Width, p.Height, p.VideoKbps, p.AudioKbps))
            .ToList();
    }

    /// <summary>Every folder name a copy can have (the web server serves only these).</summary>
    public static IReadOnlyList<string> AllNames { get; } = QualityPresets.All.Select(FolderName).ToList();

    private static string FolderName(PresetSettings p) => p.Height.ToString(CultureInfo.InvariantCulture) + "p";

    /// <summary>
    /// The master playlist: the phone's own picture (<paramref name="top"/>, at <paramref name="topUri"/>) and the lower
    /// copies (each at <paramref name="uriOf"/>). Listed first is the one a player starts with when it doesn't choose by
    /// itself (Safari): the 720p copy when there is one — a 1080p start on a weak connection would stall at once.
    /// </summary>
    public static string Master(PresetSettings top, IReadOnlyList<GuestRendition> lower, string topUri, Func<GuestRendition, string> uriOf)
    {
        var entries = new List<(int Kbps, string Line, string Uri)>
        {
            (top.VideoKbps, Inf((top.VideoKbps + top.AudioKbps) * 1100, top.Width, top.Height), topUri),
        };
        entries.AddRange(lower.Select(r => (r.VideoKbps, Inf(r.Bandwidth, r.Width, r.Height), uriOf(r))));
        var start = entries.FindIndex(e => e.Kbps == QualityPresets.Normal.VideoKbps);
        if (start > 0) (entries[0], entries[start]) = (entries[start], entries[0]);

        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-INDEPENDENT-SEGMENTS\n");
        foreach (var e in entries) sb.Append(e.Line).Append('\n').Append(e.Uri).Append('\n');
        return sb.ToString();
    }

    private static string Inf(int bandwidth, int width, int height) =>
        string.Create(CultureInfo.InvariantCulture, $"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},RESOLUTION={width}x{height}");

    /// <summary>The playlists a master lists, in its order (the cloud mirror uploads each of them).</summary>
    public static IReadOnlyList<string> Uris(string master) =>
        master.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToList();
}
