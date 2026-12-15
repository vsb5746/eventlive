using System.Globalization;

namespace EventStudio.Media.Cloud;

/// <summary>
/// D-099: what the cloud upload did over the last minute, for the log, so a guest's stall can be traced to the PC's
/// uploads or not (the 15 Dec test: the phone and FFmpeg were fine while a guest stalled, and nothing said why).
/// "Behind" is how long after FFmpeg finished a chunk its playlist was in the cloud, i.e. when guests could load it.
/// "Busy" is how much of the minute was spent uploading (one upload at a time): near 100% the PC can't keep up.
/// </summary>
internal sealed class UploadStats
{
    private readonly List<double> _behind = [];
    private int _uploads;
    private long _bytes;
    private double _busyS, _slowestS;

    public void Upload(long bytes, double seconds)
    {
        _uploads++;
        _bytes += bytes;
        _busyS += seconds;
        _slowestS = Math.Max(_slowestS, seconds);
    }

    public void Behind(double seconds) => _behind.Add(Math.Max(0, seconds));

    /// <summary>The line for the past <paramref name="period"/>, then starts over; null when nothing was uploaded.</summary>
    public string? Take(TimeSpan period)
    {
        if (_uploads == 0 || period <= TimeSpan.Zero) return null;
        _behind.Sort();
        var median = _behind.Count == 0 ? 0 : _behind[_behind.Count / 2];
        var worst = _behind.Count == 0 ? 0 : _behind[^1];
        var line = string.Format(CultureInfo.InvariantCulture,
            "{0} new chunks were in the cloud {1:0.0} s after the PC made them (worst {2:0.0} s); {3} uploads, slowest {4:0.0} s; " +
            "sent {5:0.0} Mbps, busy uploading {6:0}% of the time",
            _behind.Count, median, worst, _uploads, _slowestS, _bytes * 8 / 1e6 / period.TotalSeconds,
            Math.Min(100, 100 * _busyS / period.TotalSeconds));
        _behind.Clear();
        _uploads = 0;
        _bytes = 0;
        _busyS = _slowestS = 0;
        return line;
    }
}
