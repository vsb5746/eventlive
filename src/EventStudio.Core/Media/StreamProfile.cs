namespace EventStudio.Core.Media;

public enum SourceKind
{
    /// <summary>Webcam / HDMI capture dongle via DirectShow (Windows).</summary>
    DirectShow,
    /// <summary>Network camera: rtsp://, srt://, rtmp:// (FR-SRC-05).</summary>
    Network,
    /// <summary>Built-in colour bars + tone. Used for self-tests and CI.</summary>
    TestPattern,
    /// <summary>
    /// Phone camera page: the phone's browser sends H.264 + Opus over WebRTC to the bundled MediaMTX relay, and FFmpeg
    /// reads it locally over SRT (<see cref="SourceSpec.Url"/>; FR-PHONE-03, D-050, D-110).
    /// </summary>
    Phone,
}

public enum DeinterlaceMode { Auto, On, Off }

public enum EncoderKind
{
    /// <summary>NVIDIA h264_nvenc.</summary>
    Nvenc,
    /// <summary>Intel h264_qsv.</summary>
    Qsv,
    /// <summary>AMD h264_amf.</summary>
    Amf,
    /// <summary>Software libx264.</summary>
    X264,
}

public static class EncoderKindExtensions
{
    /// <summary>FR-LIVE-04 preference order.</summary>
    public static readonly IReadOnlyList<EncoderKind> PreferenceOrder =
        [EncoderKind.Nvenc, EncoderKind.Qsv, EncoderKind.Amf, EncoderKind.X264];

    public static string FfmpegName(this EncoderKind kind) => kind switch
    {
        EncoderKind.Nvenc => "h264_nvenc",
        EncoderKind.Qsv => "h264_qsv",
        EncoderKind.Amf => "h264_amf",
        EncoderKind.X264 => "libx264",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string DisplayName(this EncoderKind kind) => kind switch
    {
        EncoderKind.Nvenc => "NVIDIA (hardware)",
        EncoderKind.Qsv => "Intel Quick Sync (hardware)",
        EncoderKind.Amf => "AMD (hardware)",
        EncoderKind.X264 => "Software (CPU)",
        _ => kind.ToString(),
    };

    public static bool IsHardware(this EncoderKind kind) => kind != EncoderKind.X264;
}

/// <summary>Where the video comes from.</summary>
public sealed record SourceSpec
{
    public SourceKind Kind { get; init; } = SourceKind.DirectShow;

    /// <summary>DirectShow video device id (friendly or alternative name).</summary>
    public string? VideoDevice { get; init; }

    /// <summary>DirectShow audio device id; null = no audio device (silence is generated).</summary>
    public string? AudioDevice { get; init; }

    /// <summary>Network camera URL (Kind = Network).</summary>
    public string? Url { get; init; }

    /// <summary>Network/phone sources: whether the stream carries audio. If not, silence is generated.</summary>
    public bool NetworkHasAudio { get; init; } = true;

    /// <summary>Capture mode chosen by <c>CapabilitySelector</c>; null = let the driver decide.</summary>
    public VideoCapability? Capability { get; init; }

    /// <summary>
    /// Phone only (D-061): the phone's own H.264 goes to guests as is — no decode/re-encode on the PC (low CPU, the
    /// phone's quality). The guest bitrate is then set at the phone (Studio preset → phone limits). Audio is still
    /// converted to AAC. False: today's re-encode into a fixed 16:9 frame at the preset's bitrate.
    /// </summary>
    public bool PassThrough { get; init; }

    /// <summary>
    /// With <see cref="PassThrough"/> (D-097): the PC also makes the lower presets' sizes from the phone's picture, so
    /// guests with slow internet get a smaller copy instead of buffering (about half a core for 720p + 480p).
    /// </summary>
    public bool GuestRenditions { get; init; }

    public static SourceSpec TestPattern() => new() { Kind = SourceKind.TestPattern };
}

/// <summary>Everything the pipeline builder needs to produce an FFmpeg command line.</summary>
public sealed record StreamProfile
{
    public required SourceSpec Source { get; init; }

    /// <summary>Capture resolution/frame rate requested from the device (master is recorded at this size).</summary>
    public int CaptureWidth { get; init; } = 1920;
    public int CaptureHeight { get; init; } = 1080;

    /// <summary>FR-SRC-03: default 25 fps (50 Hz mains).</summary>
    public int Fps { get; init; } = 25;

    public QualityPreset Preset { get; init; } = QualityPreset.Normal;
    public EncoderKind Encoder { get; init; } = EncoderKind.X264;

    /// <summary>FR-SRC-06: −500…+500 ms. Positive delays the audio by N ms; negative delays the video by |N| ms.</summary>
    public int AudioDelayMs { get; init; }

    public DeinterlaceMode Deinterlace { get; init; } = DeinterlaceMode.Auto;

    /// <summary>FR-SRC-07: 0/90/180/270.</summary>
    public int RotationDegrees { get; init; }
    public bool Mirror { get; init; }

    /// <summary>FR-REC-01: record full-quality fragmented MP4 in parallel.</summary>
    public bool RecordMaster { get; init; } = true;
    public int MasterVideoKbps { get; init; } = 8000;
    public int MasterAudioKbps { get; init; } = 192;

    /// <summary>FR-SRC-08: preview frames to the desktop app.</summary>
    public bool EmitPreview { get; init; } = true;
    public int PreviewWidth { get; init; } = 640;
    public int PreviewFps { get; init; } = 10;

    /// <summary>HLS segment length in seconds (NFR-01).</summary>
    public int SegmentSeconds { get; init; } = 2;
}
