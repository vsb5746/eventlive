namespace EventStudio.Core.Media;

[Flags]
public enum DeviceKind
{
    None = 0,
    Video = 1,
    Audio = 2,
}

/// <summary>A DirectShow device as enumerated by FFmpeg (FR-SRC-01/02).</summary>
/// <param name="Name">Friendly name shown to the operator.</param>
/// <param name="AlternativeName">Unique moniker (<c>@device_pnp_...</c>); used when two devices share a name.</param>
public sealed record CaptureDevice(string Name, string? AlternativeName, DeviceKind Kind)
{
    /// <summary>The identifier to pass to FFmpeg: the friendly name unless it is ambiguous.</summary>
    public string FfmpegId(bool nameIsAmbiguous) =>
        nameIsAmbiguous && !string.IsNullOrEmpty(AlternativeName) ? AlternativeName : Name;

    public override string ToString() => Name;
}

/// <summary>One mode a video device supports (FR-SRC-04).</summary>
/// <param name="PixelFormat">Raw pixel format (e.g. <c>yuyv422</c>, <c>nv12</c>) or null if compressed.</param>
/// <param name="Codec">Compressed codec (e.g. <c>mjpeg</c>, <c>h264</c>) or null if raw.</param>
public sealed record VideoCapability(
    string? PixelFormat,
    string? Codec,
    int Width,
    int Height,
    double MinFps,
    double MaxFps)
{
    public bool SupportsFps(double fps) => fps >= MinFps - 0.01 && fps <= MaxFps + 0.01;
    public string FormatLabel => PixelFormat ?? Codec ?? "unknown";
}
