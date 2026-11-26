using System.Globalization;
using System.Text.RegularExpressions;
using EventStudio.Core.Media;

namespace EventStudio.Media.Devices;

/// <summary>
/// Parses FFmpeg DirectShow listings. Handles both the FFmpeg ≥5 format
/// (<c>"Name" (video)</c>) and the older format with "DirectShow video devices" headers.
/// </summary>
public static partial class DshowParser
{
    // FFmpeg ≤ 7 prefixes lines with "[dshow @ 0x…]", FFmpeg ≥ 8 with "[in#0 @ 0x…]".
    [GeneratedRegex("""^\[(?:dshow|in#\d+) @ [^\]]+\]\s?(?<rest>.*)$""")]
    private static partial Regex Prefix();

    [GeneratedRegex("""^\s*"(?<name>.+)"\s*(\((?<types>[a-z ,]+)\))?\s*$""")]
    private static partial Regex DeviceLine();

    [GeneratedRegex("""^\s*Alternative name\s+"(?<alt>.+)"\s*$""")]
    private static partial Regex AltLine();

    [GeneratedRegex(
        """(?:pixel_format|vcodec)=(?<fmt>\S+)\s+min s=(?<w1>\d+)x(?<h1>\d+) fps=(?<f1>[\d.]+)\s+max s=(?<w2>\d+)x(?<h2>\d+) fps=(?<f2>[\d.]+)""")]
    private static partial Regex OptionLine();

    private static IEnumerable<string> Lines(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = Prefix().Match(line);
            if (m.Success) yield return m.Groups["rest"].Value;
        }
    }

    public static IReadOnlyList<CaptureDevice> ParseDevices(string ffmpegStderr)
    {
        var result = new List<CaptureDevice>();
        var legacySection = DeviceKind.None;

        foreach (var line in Lines(ffmpegStderr))
        {
            if (line.Contains("DirectShow video devices", StringComparison.OrdinalIgnoreCase)) { legacySection = DeviceKind.Video; continue; }
            if (line.Contains("DirectShow audio devices", StringComparison.OrdinalIgnoreCase)) { legacySection = DeviceKind.Audio; continue; }

            var alt = AltLine().Match(line);
            if (alt.Success)
            {
                if (result.Count > 0)
                {
                    result[^1] = result[^1] with { AlternativeName = alt.Groups["alt"].Value };
                }
                continue;
            }

            var dev = DeviceLine().Match(line);
            if (!dev.Success) continue;

            var kind = DeviceKind.None;
            if (dev.Groups["types"].Success)
            {
                foreach (var t in dev.Groups["types"].Value.Split(',', StringSplitOptions.TrimEntries))
                {
                    kind |= t switch { "video" => DeviceKind.Video, "audio" => DeviceKind.Audio, _ => DeviceKind.None };
                }
            }
            else
            {
                kind = legacySection;
            }

            if (kind == DeviceKind.None) continue; // "(none)" devices cannot be captured
            result.Add(new CaptureDevice(dev.Groups["name"].Value, null, kind));
        }
        return result;
    }

    public static IReadOnlyList<VideoCapability> ParseVideoOptions(string ffmpegStderr)
    {
        var result = new List<VideoCapability>();
        foreach (var line in Lines(ffmpegStderr))
        {
            var m = OptionLine().Match(line);
            if (!m.Success) continue;

            var fmt = m.Groups["fmt"].Value;
            var isCodec = line.TrimStart().StartsWith("vcodec=", StringComparison.Ordinal);
            int w1 = Int(m, "w1"), h1 = Int(m, "h1"), w2 = Int(m, "w2"), h2 = Int(m, "h2");
            double f1 = Dbl(m, "f1"), f2 = Dbl(m, "f2");

            // DirectShow reports one size per line in practice (min s == max s). If not, keep the max size.
            var cap = new VideoCapability(
                isCodec ? null : fmt,
                isCodec ? fmt : null,
                Math.Max(w1, w2), Math.Max(h1, h2),
                Math.Min(f1, f2), Math.Max(f1, f2));

            if (!result.Contains(cap)) result.Add(cap);
        }
        return result;
    }

    private static int Int(Match m, string g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
    private static double Dbl(Match m, string g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
}
