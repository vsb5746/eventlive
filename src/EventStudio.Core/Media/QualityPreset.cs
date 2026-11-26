namespace EventStudio.Core.Media;

/// <summary>FR-LIVE-03 plain-language presets.</summary>
public enum QualityPreset
{
    Weak,
    Normal,
    Strong,
}

public sealed record PresetSettings(
    QualityPreset Preset,
    string Label,
    int Width,
    int Height,
    int VideoKbps,
    int AudioKbps)
{
    /// <summary>Per-viewer bandwidth incl. ~5% overhead (§9.4), in Mbps.</summary>
    public double PerViewerMbps => Math.Round((VideoKbps + AudioKbps) * 1.05 / 1000.0, 2);
}

public static class QualityPresets
{
    public static readonly PresetSettings Weak = new(QualityPreset.Weak, "Weak internet (480p)", 854, 480, 1200, 128);
    public static readonly PresetSettings Normal = new(QualityPreset.Normal, "Normal (720p)", 1280, 720, 2500, 128);
    public static readonly PresetSettings Strong = new(QualityPreset.Strong, "Strong internet (1080p)", 1920, 1080, 4500, 160);

    public static IReadOnlyList<PresetSettings> All { get; } = [Weak, Normal, Strong];

    public static PresetSettings Get(QualityPreset preset) => preset switch
    {
        QualityPreset.Weak => Weak,
        QualityPreset.Normal => Normal,
        QualityPreset.Strong => Strong,
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };
}
