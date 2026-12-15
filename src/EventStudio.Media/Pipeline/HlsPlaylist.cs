namespace EventStudio.Media.Pipeline;

/// <summary>Small helpers for the event playlist (FR-REC-03).</summary>
public static class HlsPlaylist
{
    public const string EndTag = EventStudio.Core.Media.LivePlaylist.EndTag;

    /// <summary>Appends <c>#EXT-X-ENDLIST</c> if FFmpeg did not (e.g. after a kill) → playlist becomes the replay.</summary>
    public static async Task EnsureEndedAsync(string playlistPath, CancellationToken ct = default)
    {
        if (!File.Exists(playlistPath)) return;
        var text = await File.ReadAllTextAsync(playlistPath, ct).ConfigureAwait(false);
        if (text.Contains(EndTag, StringComparison.Ordinal)) return;
        var suffix = text.EndsWith('\n') ? "" : "\n";
        await File.AppendAllTextAsync(playlistPath, suffix + EndTag + "\n", ct).ConfigureAwait(false);
    }

    /// <summary>The same for each lower copy for guests in the live folder (D-097), so the whole replay is finished.</summary>
    public static async Task EnsureCopiesEndedAsync(string liveDir, CancellationToken ct = default)
    {
        foreach (var name in EventStudio.Core.Media.GuestRenditions.AllNames)
            await EnsureEndedAsync(Path.Combine(liveDir, name, PipelineBuilder.PlaylistName), ct).ConfigureAwait(false);
    }

    /// <summary>Next segment number to use when restarting FFmpeg into an existing playlist (FR-LIVE-07).</summary>
    public static int NextSegmentNumber(string hlsDir)
    {
        if (!Directory.Exists(hlsDir)) return 0;
        var max = -1;
        foreach (var f in Directory.EnumerateFiles(hlsDir, "seg_*.ts"))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            if (int.TryParse(name.AsSpan(4), out var n) && n > max) max = n;
        }
        return max + 1;
    }

    /// <summary>Total bytes of all segments — used to compute outgoing bitrate (HLS progress reports N/A).</summary>
    public static long TotalSegmentBytes(string hlsDir) =>
        Directory.Exists(hlsDir)
            ? Directory.EnumerateFiles(hlsDir, "seg_*.ts").Sum(f => new FileInfo(f).Length)
            : 0;

}
