namespace EventStudio.Media.Pipeline;

/// <summary>A ready-to-run FFmpeg invocation plus the files it will produce.</summary>
public sealed record FfmpegCommand(
    IReadOnlyList<string> Arguments,
    string? HlsPlaylistPath,
    string? MasterPath,
    bool PreviewOnStdout,
    IReadOnlyList<EventStudio.Core.Media.GuestRendition>? Renditions = null)
{
    /// <summary>D-097: lower copies for guests, each in a folder of the live folder named after it (none: empty).</summary>
    public IReadOnlyList<EventStudio.Core.Media.GuestRendition> LowerCopies => Renditions ?? [];

    /// <summary>For logs/diagnostics only — not a valid shell command line on every OS.</summary>
    public override string ToString() =>
        string.Join(' ', Arguments.Select(a => a.Contains(' ') || a.Contains(';') ? $"\"{a}\"" : a));
}

/// <summary>Where a live pipeline writes its outputs.</summary>
public sealed record LiveOutputs
{
    /// <summary>Folder for <c>index.m3u8</c> + <c>seg_NNNNN.ts</c> (Mode A / Home Base).</summary>
    public string? HlsDir { get; init; }

    /// <summary>Folder for the master MP4 (FR-REC-01). Ignored when the profile disables master recording.</summary>
    public string? MasterDir { get; init; }

    /// <summary>Timestamp used in the master file name.</summary>
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// FR-LIVE-07 restart: append to the existing playlist. FFmpeg continues the segment numbering and inserts
    /// one #EXT-X-DISCONTINUITY by itself (D-019: <c>discont_start</c>/<c>-start_number</c> from §9.3 corrupt it).
    /// </summary>
    public bool AppendToPlaylist { get; init; }
}
