using EventStudio.Core.Media;

namespace EventStudio.Core.Planning;

/// <summary>Viewer cap (FR-NET-06) and disk estimate (FR-REC-06).</summary>
public static class CapacityPlanner
{
    /// <summary>Fraction of measured upload we allow viewers to use.</summary>
    public const double UsableUploadFraction = 0.75;

    /// <summary><c>floor(0.75 × upload / per_viewer)</c>.</summary>
    public static int MaxViewers(double uploadMbps, PresetSettings preset)
    {
        if (uploadMbps <= 0) return 0;
        return (int)Math.Floor(uploadMbps * UsableUploadFraction / preset.PerViewerMbps);
    }

    /// <summary>Estimated bytes for live HLS + master over <paramref name="duration"/>.</summary>
    public static long EstimateDiskBytes(PresetSettings preset, int masterVideoKbps, int masterAudioKbps, TimeSpan duration, bool recordMaster = true)
    {
        double kbps = preset.VideoKbps + preset.AudioKbps;
        if (recordMaster) kbps += masterVideoKbps + masterAudioKbps;
        return (long)(kbps * 1000 / 8 * duration.TotalSeconds);
    }

    /// <summary>FR-LIVE-01: free space must be ≥ estimate × 1.5.</summary>
    public static bool HasEnoughDisk(long freeBytes, long estimateBytes) => freeBytes >= estimateBytes * 1.5;
}
