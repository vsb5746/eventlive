namespace EventStudio.Core.Media;

/// <summary>Enumerates capture devices and their modes (§10.3 DeviceService).</summary>
public interface IDeviceService
{
    Task<IReadOnlyList<CaptureDevice>> ListDevicesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<VideoCapability>> ListVideoCapabilitiesAsync(CaptureDevice device, bool nameIsAmbiguous, CancellationToken ct = default);
}

public sealed record EncoderProbeResult(EncoderKind Encoder, bool Available, string? Error);

/// <summary>Detects usable H.264 encoders (FR-LIVE-04).</summary>
public interface IEncoderProbe
{
    Task<IReadOnlyList<EncoderProbeResult>> ProbeAsync(CancellationToken ct = default);
}
