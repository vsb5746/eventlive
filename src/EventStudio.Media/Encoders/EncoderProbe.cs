using EventStudio.Core.Media;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media.Encoders;

/// <summary>
/// FR-LIVE-04: test-encode one second with each encoder; the first that works (in preference
/// order NVENC → QSV → AMF → x264) is used. Listing an encoder in <c>-encoders</c> is not enough —
/// hardware encoders are compiled in but fail without the matching GPU/driver.
/// </summary>
public sealed class EncoderProbe(FfmpegLocator locator, ILogger<EncoderProbe> logger) : IEncoderProbe
{
    public async Task<IReadOnlyList<EncoderProbeResult>> ProbeAsync(CancellationToken ct = default)
    {
        var exe = locator.RequireFfmpeg();
        var results = new List<EncoderProbeResult>();
        foreach (var enc in EncoderKindExtensions.PreferenceOrder)
        {
            var r = await FfmpegRunner.RunAsync(exe,
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=25",
                "-t", "1", "-pix_fmt", "yuv420p", "-c:v", enc.FfmpegName(), "-f", "null", "-",
            ], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

            var ok = r.ExitCode == 0 && !r.TimedOut;
            var err = ok ? null : (r.TimedOut ? "timed out" : FirstLine(r.Stderr));
            logger.LogInformation("Encoder {Encoder}: {Result}", enc.FfmpegName(), ok ? "available" : $"unavailable ({err})");
            results.Add(new EncoderProbeResult(enc, ok, err));
        }
        return results;
    }

    public static EncoderKind Best(IReadOnlyList<EncoderProbeResult> results) =>
        results.FirstOrDefault(r => r.Available)?.Encoder ?? EncoderKind.X264;

    private static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "failed";
}
