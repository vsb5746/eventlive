using EventStudio.Core.Media;

namespace EventStudio.Media.Devices;

/// <summary>
/// FR-SRC-04: choose the device mode closest to what the operator asked for.
/// Exact size + fps wins; raw formats preferred over MJPEG (better quality, less CPU) when both fit;
/// otherwise the nearest size, then the nearest frame rate.
/// </summary>
public static class CapabilitySelector
{
    private static int FormatRank(VideoCapability c) => c.PixelFormat switch
    {
        "nv12" => 0,
        "yuyv422" => 1,
        "uyvy422" => 1,
        "yuv420p" => 1,
        null when c.Codec == "mjpeg" => 3,
        null => 4, // h264 etc.: works but adds decode latency
        _ => 2,
    };

    public static VideoCapability? Select(IReadOnlyList<VideoCapability> caps, int width, int height, double fps)
    {
        if (caps.Count == 0) return null;

        var exact = caps.Where(c => c.Width == width && c.Height == height && c.SupportsFps(fps))
            .OrderBy(FormatRank)
            .FirstOrDefault();
        if (exact is not null) return exact;

        var targetArea = (double)width * height;
        return caps
            .OrderBy(c => Math.Abs(Math.Log((double)c.Width * c.Height / targetArea)))
            .ThenBy(c => c.SupportsFps(fps) ? 0 : Math.Min(Math.Abs(c.MinFps - fps), Math.Abs(c.MaxFps - fps)))
            .ThenBy(FormatRank)
            .First();
    }

    /// <summary>The frame rate to request from a mode: the asked fps if supported, else the closest the device offers.</summary>
    public static double EffectiveFps(VideoCapability cap, double fps) =>
        cap.SupportsFps(fps) ? fps : Math.Clamp(fps, cap.MinFps, cap.MaxFps);
}
