using System.Globalization;
using EventStudio.Media.Process;

namespace EventStudio.Media.Tests;

/// <summary>
/// D-076 (review F-15j): a recording that exists is not enough — it must play from start to end with a believable
/// length. The F-10 spike produced a master whose ~50 s of video claimed 118 s; size checks alone would have passed it.
/// </summary>
internal static class MasterCheck
{
    /// <summary>Decodes the whole file (any decode error fails) and returns its length in seconds.</summary>
    /// <remarks>Frames keep the file's own time base: a phone's uneven frame times would otherwise be rounded to the
    /// frame rate and the null output would warn about frames it rounded onto the same tick — the check's doing, not the
    /// recording's.</remarks>
    public static async Task<double> PlaysEndToEndAsync(FfmpegLocator locator, string file, CancellationToken ct)
    {
        var decode = await FfmpegRunner.RunAsync(locator.RequireFfmpeg(),
            ["-hide_banner", "-v", "error", "-xerror", "-i", file, "-enc_time_base", "demux", "-fps_mode", "passthrough", "-f", "null", "-"], TimeSpan.FromMinutes(1), ct);
        decode.ExitCode.Should().Be(0, "the recording must decode from start to end: " + decode.Stderr);
        decode.Stderr.Trim().Should().BeEmpty("no decode errors anywhere in the recording");

        var probe = locator.FindFfprobe() ?? throw new InvalidOperationException("ffprobe not found next to ffmpeg");
        var r = await FfmpegRunner.RunAsync(probe,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration:format=duration", "-of", "csv=p=0", file],
            TimeSpan.FromSeconds(30), ct);
        r.ExitCode.Should().Be(0, r.Stderr);
        var values = r.Stdout.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : (double?)null)
            .OfType<double>().ToList();
        values.Should().NotBeEmpty("ffprobe reports a length: " + r.Stdout);
        values.Max().Should().BeApproximately(values.Min(), 1.0, "video and file lengths agree (no broken timestamps)");
        return values.Max();
    }
}
