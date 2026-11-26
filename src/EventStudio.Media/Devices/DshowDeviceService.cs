using EventStudio.Core.Media;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media.Devices;

/// <summary>DirectShow enumeration via FFmpeg (FR-SRC-01/02/04). Returns nothing on non-Windows.</summary>
public sealed class DshowDeviceService(FfmpegLocator locator, ILogger<DshowDeviceService> logger) : IDeviceService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public async Task<IReadOnlyList<CaptureDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var r = await FfmpegRunner.RunAsync(locator.RequireFfmpeg(),
            ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"], Timeout, ct).ConfigureAwait(false);
        var devices = DshowParser.ParseDevices(r.Stderr);
        logger.LogInformation("Found {Count} DirectShow devices: {Devices}", devices.Count, string.Join(", ", devices.Select(d => $"{d.Name} ({d.Kind})")));
        return devices;
    }

    public async Task<IReadOnlyList<VideoCapability>> ListVideoCapabilitiesAsync(CaptureDevice device, bool nameIsAmbiguous, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var r = await FfmpegRunner.RunAsync(locator.RequireFfmpeg(),
            ["-hide_banner", "-list_options", "true", "-f", "dshow", "-i", "video=" + device.FfmpegId(nameIsAmbiguous)], Timeout, ct).ConfigureAwait(false);
        var caps = DshowParser.ParseVideoOptions(r.Stderr);
        if (caps.Count == 0)
        {
            logger.LogWarning("No capture modes parsed for {Device}. FFmpeg said: {Stderr}", device.Name, r.Stderr);
        }
        return caps;
    }
}
