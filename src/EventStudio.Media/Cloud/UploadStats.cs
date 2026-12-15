using System.Globalization;

namespace EventStudio.Media.Cloud;

/// <summary>
/// D-099: what the cloud upload did over the last minute, for the log, so a guest's stall can be traced to the PC's
/// uploads or not (the 15 Dec test: the phone and FFmpeg were fine while a guest stalled, and nothing said why).
/// "Behind" is how long after FFmpeg finished a chunk its playlist was in the cloud, i.e. when guests could load it.
/// "Upload time" adds up how long each upload took (D-101: the qualities upload at the same time, so it can exceed the
/// minute); "behind" is what matters for guests.
/// </summary>
/// D-101: the qualities upload at the same time, so every call takes a lock.
internal sealed class UploadStats
{
    private readonly Lock _lock = new();
    private readonly List<double> _behind = [];
    private int _uploads;
    private long _bytes;
    private double _busyS, _slowestS;

    public void Upload(long bytes, double seconds)
    {
        lock (_lock) Add(bytes, seconds);
    }

    private void Add(long bytes, double seconds)
    {
        _uploads++;
        _bytes += bytes;
        _busyS += seconds;
        _slowestS = Math.Max(_slowestS, seconds);
    }

    public void Behind(double seconds)
    {
        lock (_lock) _behind.Add(Math.Max(0, seconds));
    }

    /// <summary>The line for the past <paramref name="period"/>, then starts over; null when nothing was uploaded.</summary>
    public string? Take(TimeSpan period)
    {
        lock (_lock) return TakeLocked(period);
    }

    private string? TakeLocked(TimeSpan period)
    {
        if (_uploads == 0 || period <= TimeSpan.Zero) return null;
        _behind.Sort();
        var median = _behind.Count == 0 ? 0 : _behind[_behind.Count / 2];
        var worst = _behind.Count == 0 ? 0 : _behind[^1];
        var line = string.Format(CultureInfo.InvariantCulture,
            "{0} new chunks were in the cloud {1:0.0} s after the PC made them (worst {2:0.0} s); {3} uploads, slowest {4:0.0} s; " +
            "sent {5:0.0} Mbps, upload time {6:0} s",
            _behind.Count, median, worst, _uploads, _slowestS, _bytes * 8 / 1e6 / period.TotalSeconds,
            _busyS);
        _behind.Clear();
        _uploads = 0;
        _bytes = 0;
        _busyS = _slowestS = 0;
        return line;
    }
}
