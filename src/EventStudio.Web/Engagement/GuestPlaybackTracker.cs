using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using EventStudio.Core.Media;

namespace EventStudio.Web.Engagement;

/// <summary>
/// D-088: what one guest page measured since it was opened (totals, sent every 30 s). No name, cookie or address:
/// <see cref="Session"/> is a random number made for the page and forgotten with it.
/// </summary>
/// <param name="Session">Random id of this page load (16 hex characters), so a reconnect doesn't count twice.</param>
/// <param name="FirstFrameMs">From starting the player to the first picture; null if none yet.</param>
/// <param name="Stalls">How many times the picture stopped after it had started.</param>
/// <param name="StalledS">Seconds the picture stood still (page in front of the guest).</param>
/// <param name="WatchedS">Seconds the picture played (page in front of the guest).</param>
/// <param name="Source">"cloud" or "pc": where the video comes from right now.</param>
/// <param name="Player">"native" (Safari's own player: iPhone, iPad, Mac Safari) or "hlsjs".</param>
/// <param name="Fallbacks">D-089: times this page's player gave up on the cloud and moved to the PC.</param>
/// <param name="FallbackWhy">D-089: what the player reported the last time, e.g. "networkError:fragLoadError".</param>
/// <param name="BehindS">D-123: how far behind live the guest watched since the page's last report (median, seconds):
/// the clock time FFmpeg wrote into the playlist for the picture on screen, against the page's clock corrected by the
/// server's. Null for replays and until measured.</param>
public sealed record PlaybackBeacon(string? Session, double? FirstFrameMs, int Stalls, double StalledS, double WatchedS,
    string? Source, string? Player, int Fallbacks = 0, string? FallbackWhy = null, int? Quality = null, int? Picked = null,
    double? BehindS = null);
// Quality (D-097): the short side of the picture the guest's player showed last (1080, 720, 480…): which quality it chose.
// Picked (D-099): the quality the guest chose in the page's menu (0 = Auto, the default; 1080 = at most 1080p…).

/// <summary>D-088: guests' playback for the log and the Studio, from the beacons.</summary>
/// <param name="Sessions">Page loads that played or tried to (since the event's numbers were last cleared).</param>
/// <param name="FirstFrameMedianMs">Median time to the first picture; null without data.</param>
/// <param name="FirstFrameP90Ms">Time to the first picture that 9 in 10 guests beat; null without data.</param>
/// <param name="Fallbacks">D-089: times players moved themselves from the cloud to the PC, by reason.</param>
/// <param name="BehindMedianS">D-123: how far behind live guests watch (median of each page's latest figure; the pages
/// that reported in the last <see cref="GuestPlaybackTracker.RecentFor"/> while there are any, else all).</param>
/// <param name="BehindP90S">D-123: the delay that 9 in 10 of those guests beat.</param>
public sealed record PlaybackQuality(int Sessions, double? FirstFrameMedianMs, double? FirstFrameP90Ms, int Stalls,
    double StalledS, double WatchedS, int Cloud, int Pc, int Native, int HlsJs, IReadOnlyDictionary<string, int>? Fallbacks = null,
    IReadOnlyDictionary<int, int>? Qualities = null, IReadOnlyDictionary<int, int>? Picked = null,
    double? BehindMedianS = null, double? BehindP90S = null)
{
    /// <summary>Share of the time on screen spent stalled (0–1).</summary>
    public double StalledShare => StalledS + WatchedS <= 0 ? 0 : StalledS / (StalledS + WatchedS);
}

/// <summary>
/// D-086: each guest page reports its player's state (D-085) so the phone's health light and the Studio can say whether
/// guests are watching smoothly. D-088: each page also sends what it measured (<see cref="PlaybackBeacon"/>) for the
/// log. Kept in memory only; nothing is stored.
/// </summary>
public sealed partial class GuestPlaybackTracker(TimeProvider time)
{
    /// <summary>States a guest page reports; anything else is ignored.</summary>
    public static readonly string[] States = ["loading", "playing", "holding", "recovering", "fallback", "away"];

    /// <summary>A first load taking longer than this counts as buffering.</summary>
    public static readonly TimeSpan SlowLoading = TimeSpan.FromSeconds(8);

    /// <summary>Page loads remembered per event (the oldest finished ones are dropped beyond this).</summary>
    public const int MaxSessionsPerEvent = 5000;

    private const double MaxSeconds = 2 * 24 * 3600, MaxFirstFrameMs = 10 * 60 * 1000, MaxBehindS = 600;

    /// <summary>D-123: pages that reported within this count as watching now for the delay (they report every 30 s).</summary>
    public static readonly TimeSpan RecentFor = TimeSpan.FromSeconds(90);

    private sealed record Report(Guid EventId, string State, DateTimeOffset At);
    private sealed record Measured(Guid EventId, PlaybackBeacon Beacon, DateTimeOffset At);
    private readonly ConcurrentDictionary<string, Report> _reports = new();
    private readonly ConcurrentDictionary<(Guid, string), Measured> _sessions = new();
    private readonly ConcurrentDictionary<Guid, (GuestPlayback Now, DateTimeOffset At)> _room = new();

    /// <summary>D-117: a room's report older than this is ignored (the PC lost touch with the guest site).</summary>
    public static readonly TimeSpan RoomReportLifetime = TimeSpan.FromSeconds(15);

    /// <summary>D-117: guests watching and buffering in the event's room on the guest site (it applies the same rules).</summary>
    public void SetRoom(Guid eventId, GuestPlayback now) => _room[eventId] = (now, time.GetUtcNow());

    public bool Set(string connectionId, Guid eventId, string? state)
    {
        if (state is null || !States.Contains(state)) return false;
        _reports.AddOrUpdate(connectionId, _ => new Report(eventId, state, time.GetUtcNow()),
            (_, old) => old.State == state && old.EventId == eventId ? old : new Report(eventId, state, time.GetUtcNow()));
        return true;
    }

    public void Remove(string connectionId) => _reports.TryRemove(connectionId, out _);

    public GuestPlayback Summary(Guid eventId)
    {
        var now = time.GetUtcNow();
        int watching = 0, buffering = 0;
        foreach (var r in _reports.Values)
        {
            if (r.EventId != eventId || r.State == "away") continue;
            watching++;
            if (r.State is "holding" or "recovering" or "fallback" || r.State == "loading" && now - r.At > SlowLoading) buffering++;
        }
        if (_room.TryGetValue(eventId, out var room) && now - room.At <= RoomReportLifetime)
        {
            watching += room.Now.Watching;
            buffering += room.Now.Buffering;
        }
        return new GuestPlayback(watching, buffering);
    }

    /// <summary>D-088: keeps a page's latest totals. Anything out of range or malformed is ignored (returns false).</summary>
    public bool Measure(Guid eventId, PlaybackBeacon? b)
    {
        if (b is null || b.Session is null || !SessionId().IsMatch(b.Session)) return false;
        if (b.Stalls is < 0 or > 100_000 || !InRange(b.StalledS, MaxSeconds) || !InRange(b.WatchedS, MaxSeconds)) return false;
        if (b.FirstFrameMs is { } ff && !InRange(ff, MaxFirstFrameMs)) return false;
        if (b.Source is not ("cloud" or "pc") || b.Player is not ("native" or "hlsjs")) return false;
        if (b.Fallbacks is < 0 or > 10_000 || b.FallbackWhy is { } why && !FallbackReason().IsMatch(why)) return false;
        if (b.Quality is < 1 or > 4320 || b.Picked is < 0 or > 4320) return false;
        if (b.BehindS is { } behind && !InRange(behind, MaxBehindS)) return false;
        var key = (eventId, b.Session);
        if (!_sessions.ContainsKey(key) && _sessions.Count(kv => kv.Key.Item1 == eventId) >= MaxSessionsPerEvent) DropOldest(eventId);
        _sessions[key] = new Measured(eventId, b, time.GetUtcNow());
        return true;
    }

    /// <summary>D-123: how far behind live the guests watching now are (median, seconds); null without a measurement.</summary>
    public double? BehindLive(Guid eventId) => Percentile(Behind(eventId, recentOnly: true), 0.5);

    private List<double> Behind(Guid eventId, bool recentOnly)
    {
        var now = time.GetUtcNow();
        var measured = _sessions.Values.Where(m => m.EventId == eventId && m.Beacon.BehindS is not null).ToList();
        var recent = measured.Where(m => now - m.At <= RecentFor).ToList();
        return [.. (recent.Count > 0 || recentOnly ? recent : measured).Select(m => m.Beacon.BehindS!.Value).Order()];
    }

    /// <summary>D-088: every page load of this event so far (since <see cref="Forget"/>).</summary>
    public PlaybackQuality Quality(Guid eventId)
    {
        var all = _sessions.Values.Where(m => m.EventId == eventId).Select(m => m.Beacon).ToList();
        var ff = all.Where(b => b.FirstFrameMs is not null).Select(b => b.FirstFrameMs!.Value).Order().ToList();
        var behind = Behind(eventId, recentOnly: false);
        return new PlaybackQuality(all.Count, Percentile(ff, 0.5), Percentile(ff, 0.9), all.Sum(b => b.Stalls),
            all.Sum(b => b.StalledS), all.Sum(b => b.WatchedS),
            all.Count(b => b.Source == "cloud"), all.Count(b => b.Source == "pc"),
            all.Count(b => b.Player == "native"), all.Count(b => b.Player == "hlsjs"),
            all.Where(b => b.Fallbacks > 0).GroupBy(b => b.FallbackWhy ?? "unknown")
                .ToDictionary(g => g.Key, g => g.Sum(b => b.Fallbacks), StringComparer.Ordinal),
            all.Where(b => b.Quality is not null).GroupBy(b => b.Quality!.Value).ToDictionary(g => g.Key, g => g.Count()),
            all.Where(b => b.Picked > 0).GroupBy(b => b.Picked!.Value).ToDictionary(g => g.Key, g => g.Count()),
            Percentile(behind, 0.5), Percentile(behind, 0.9));
    }

    /// <summary>Events with measurements.</summary>
    public IReadOnlyCollection<Guid> MeasuredEvents() => [.. _sessions.Keys.Select(k => k.Item1).Distinct()];

    /// <summary>Drops an event's measurements (after its final summary is logged).</summary>
    public void Forget(Guid eventId)
    {
        foreach (var key in _sessions.Keys.Where(k => k.Item1 == eventId).ToList()) _sessions.TryRemove(key, out _);
    }

    private void DropOldest(Guid eventId)
    {
        var oldest = _sessions.Where(kv => kv.Key.Item1 == eventId).MinBy(kv => kv.Value.At);
        _sessions.TryRemove(oldest.Key, out _);
    }

    private static bool InRange(double v, double max) => double.IsFinite(v) && v >= 0 && v <= max;

    internal static double? Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return null;
        var rank = (int)Math.Ceiling(p * sorted.Count) - 1; // nearest rank
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    /// <summary>One line for the log (D-088), e.g. "38 watching, 2 buffering · first picture median 2.1 s, slowest 10% 5.8 s …".</summary>
    /// <param name="now">Guests watching right now; null for the whole-event summary.</param>
    public static string Describe(GuestPlayback? now, PlaybackQuality q, PlaybackQuality? since = null)
    {
        var c = CultureInfo.InvariantCulture;
        var parts = new List<string>();
        if (now is not null) parts.Add($"{now.Watching} watching, {now.Buffering} buffering");
        if (q.FirstFrameMedianMs is { } med)
            parts.Add(string.Format(c, "first picture median {0:0.0} s, slowest 10% {1:0.0} s ({2} page loads)", med / 1000,
                q.FirstFrameP90Ms!.Value / 1000, q.Sessions));
        var stalledS = q.StalledS - (since?.StalledS ?? 0);
        var watchedS = q.WatchedS - (since?.WatchedS ?? 0);
        var stalls = q.Stalls - (since?.Stalls ?? 0);
        if (stalledS + watchedS > 0)
            parts.Add(string.Format(c, "{0}stalled {1:0.0}% of {2} watched, {3} stall{4}", since is null ? "" : "last minute: ",
                100 * Math.Max(0, stalledS) / (Math.Max(0, stalledS) + Math.Max(0, watchedS)), Duration(stalledS + watchedS),
                Math.Max(0, stalls), stalls == 1 ? "" : "s"));
        if (q.BehindMedianS is { } behind)
            parts.Add(string.Format(c, "behind live median {0:0.0} s, worst 10% {1:0.0} s", behind, q.BehindP90S!.Value));
        if (q.Sessions > 0) parts.Add($"page loads from cloud {q.Cloud}, PC {q.Pc}; Safari player {q.Native}, hls.js {q.HlsJs}");
        if (q.Qualities is { Count: > 0 } qs)
            parts.Add("last seen at " + string.Join(", ", qs.OrderByDescending(kv => kv.Key).Select(kv => $"{kv.Key}p {kv.Value}")));
        if (q.Picked is { Count: > 0 } ps)
            parts.Add("picked by the guest (instead of Auto): " + string.Join(", ", ps.OrderByDescending(kv => kv.Key).Select(kv => $"{kv.Key}p {kv.Value}")));
        if (q.Fallbacks is { Count: > 0 } f)
            parts.Add("players that left the cloud for the PC: " +
                string.Join(", ", f.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Value}× {kv.Key}")));
        return string.Join(" · ", parts);
    }

    private static string Duration(double s) => string.Format(CultureInfo.InvariantCulture,
        s >= 3600 ? "{0:0.0} h" : s >= 60 ? "{1:0} min" : "{2:0} s", s / 3600, s / 60, s);

    [GeneratedRegex("^[A-Za-z0-9:_-]{1,60}$")]
    private static partial Regex FallbackReason();

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex SessionId();
}
