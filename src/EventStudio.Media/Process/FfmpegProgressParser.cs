using System.Globalization;

namespace EventStudio.Media.Process;

/// <summary>One <c>-progress</c> block (FR-LIVE-05).</summary>
public sealed record FfmpegProgress(
    long Frame,
    double Fps,
    TimeSpan OutTime,
    long DupFrames,
    long DropFrames,
    double Speed,
    bool Ended);

/// <summary>Audio peak levels in dBFS (FR-SRC-08). <c>-inf</c> silence is reported as <see cref="Silence"/>.</summary>
public sealed record AudioLevels(double LeftDb, double RightDb)
{
    public const double Silence = -96;
}

/// <summary>
/// Stateful line parser for FFmpeg stderr, which carries three interleaved things:
/// <c>key=value</c> progress blocks, <c>lavfi.astats.N.Peak_level=x</c> meter lines, and log messages.
/// </summary>
public sealed class FfmpegStderrParser
{
    private readonly Dictionary<string, string> _block = new(StringComparer.Ordinal);
    private double? _left;

    public event Action<FfmpegProgress>? Progress;
    public event Action<AudioLevels>? Levels;
    public event Action<string>? LogLine;

    public void Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        if (line.StartsWith("lavfi.astats.", StringComparison.Ordinal))
        {
            ParseLevel(line);
            return;
        }
        // ametadata also prints "frame:N pts:N pts_time:x" headers — ignore.
        if (line.StartsWith("frame:", StringComparison.Ordinal)) return;

        var eq = line.IndexOf('=');
        if (eq > 0 && !line.Contains(' ') && IsProgressKey(line.AsSpan(0, eq)))
        {
            var key = line[..eq];
            var value = line[(eq + 1)..];
            _block[key] = value;
            if (key == "progress")
            {
                Progress?.Invoke(BuildProgress(value == "end"));
                _block.Clear();
            }
            return;
        }

        LogLine?.Invoke(line);
    }

    private static bool IsProgressKey(ReadOnlySpan<char> key)
    {
        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')) return false;
        }
        return true;
    }

    private void ParseLevel(string line)
    {
        // lavfi.astats.1.Peak_level=-21.07
        var eq = line.IndexOf('=');
        if (eq < 0) return;
        var key = line.AsSpan(0, eq);
        if (!key.EndsWith(".Peak_level")) return;
        var db = ParseDb(line[(eq + 1)..]);

        if (key.StartsWith("lavfi.astats.1.")) { _left = db; return; }
        if (key.StartsWith("lavfi.astats.2.") && _left is { } l)
        {
            Levels?.Invoke(new AudioLevels(l, db));
            _left = null;
        }
    }

    private static double ParseDb(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? Math.Max(v, AudioLevels.Silence)
            : AudioLevels.Silence;

    private FfmpegProgress BuildProgress(bool ended) => new(
        Long("frame"),
        Dbl("fps"),
        TimeSpan.FromMicroseconds(Long("out_time_us")),
        Long("dup_frames"),
        Long("drop_frames"),
        Dbl("speed", trimSuffix: 'x'),
        ended);

    private long Long(string key) =>
        _block.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0;

    private double Dbl(string key, char? trimSuffix = null)
    {
        if (!_block.TryGetValue(key, out var v)) return 0;
        if (trimSuffix is { } c) v = v.TrimEnd(c);
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 0;
    }
}
