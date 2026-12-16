using EventStudio.Web.Engagement;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>D-086: guests' player states, summed per event for the phone's health light.</summary>
public class GuestPlaybackTrackerTests
{
    [Fact]
    public void Counts_watching_and_buffering_guests_per_event()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var t = new GuestPlaybackTracker(clock);
        Guid ev = Guid.NewGuid(), other = Guid.NewGuid();
        t.Set("a", ev, "playing").Should().BeTrue();
        t.Set("b", ev, "holding");
        t.Set("c", ev, "recovering");
        t.Set("d", ev, "away");                       // page in the background: not watching
        t.Set("e", ev, "loading");                    // just started: not buffering yet
        t.Set("f", other, "recovering");
        t.Set("g", ev, "<script>").Should().BeFalse();
        t.Set("h", ev, null).Should().BeFalse();
        t.Summary(ev).Should().Be(new EventStudio.Core.Media.GuestPlayback(4, 2));

        clock.Advance(TimeSpan.FromSeconds(9));
        t.Summary(ev).Buffering.Should().Be(3, "a first load taking more than 8 s counts as buffering");
        t.Set("e", ev, "loading");
        t.Summary(ev).Buffering.Should().Be(3, "repeating the same state keeps its start time");

        t.Remove("b");
        t.Summary(ev).Should().Be(new EventStudio.Core.Media.GuestPlayback(3, 2));
    }
}

/// <summary>D-088: what guests' pages measured, totalled per event for the log and the Studio.</summary>
public class GuestPlaybackMeasureTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private static readonly Guid Ev = Guid.NewGuid();

    private static PlaybackBeacon B(string session, double? ff = 2000, int stalls = 0, double stalled = 0, double watched = 60,
        string source = "cloud", string player = "hlsjs") => new(session, ff, stalls, stalled, watched, source, player);

    [Fact]
    public void Totals_per_page_load_with_first_picture_percentiles()
    {
        var t = new GuestPlaybackTracker(_clock);
        for (var i = 0; i < 10; i++)
            t.Measure(Ev, B($"{i:x16}", ff: (i + 1) * 1000, stalls: i == 9 ? 3 : 0, stalled: i == 9 ? 6 : 0, watched: 54,
                source: i < 8 ? "cloud" : "pc", player: i % 2 == 0 ? "native" : "hlsjs")).Should().BeTrue();
        t.Measure(Ev, B("aaaaaaaaaaaaaaaa", ff: null, watched: 0)); // opened, no picture yet
        t.Measure(Guid.NewGuid(), B("bbbbbbbbbbbbbbbb", ff: 99_000)); // another event

        var q = t.Quality(Ev);
        q.Sessions.Should().Be(11);
        q.FirstFrameMedianMs.Should().Be(5000);
        q.FirstFrameP90Ms.Should().Be(9000);
        q.Stalls.Should().Be(3);
        q.StalledS.Should().Be(6);
        q.WatchedS.Should().Be(540);
        q.StalledShare.Should().BeApproximately(6.0 / 546, 1e-9);
        (q.Cloud, q.Pc, q.Native, q.HlsJs).Should().Be((9, 2, 5, 6));
    }

    [Fact]
    public void A_reconnecting_page_replaces_its_totals_instead_of_adding_them()
    {
        var t = new GuestPlaybackTracker(_clock);
        t.Measure(Ev, B("0123456789abcdef", stalls: 1, stalled: 2, watched: 30));
        t.Measure(Ev, B("0123456789abcdef", stalls: 2, stalled: 5, watched: 90)); // same page, new connection, totals so far
        var q = t.Quality(Ev);
        (q.Sessions, q.Stalls, q.StalledS, q.WatchedS).Should().Be((1, 2, 5.0, 90.0));
    }

    [Theory]
    [InlineData(null, 0, 0.0, 0.0, "cloud", "hlsjs")]               // no session id
    [InlineData("not-hex-at-all!!", 0, 0.0, 0.0, "cloud", "hlsjs")]
    [InlineData("0123456789abcdef", -1, 0.0, 0.0, "cloud", "hlsjs")]
    [InlineData("0123456789abcdef", 0, double.NaN, 0.0, "cloud", "hlsjs")]
    [InlineData("0123456789abcdef", 0, 0.0, 1e9, "cloud", "hlsjs")]
    [InlineData("0123456789abcdef", 0, 0.0, 0.0, "cdn", "hlsjs")]
    [InlineData("0123456789abcdef", 0, 0.0, 0.0, "cloud", "flash")]
    public void Malformed_or_out_of_range_reports_are_ignored(string? session, int stalls, double stalled, double watched, string source, string player)
    {
        var t = new GuestPlaybackTracker(_clock);
        t.Measure(Ev, new PlaybackBeacon(session, 1000, stalls, stalled, watched, source, player)).Should().BeFalse();
        t.Measure(Ev, null).Should().BeFalse();
        t.Quality(Ev).Sessions.Should().Be(0);
    }

    [Fact]
    public void Memory_is_bounded_and_forgotten_after_the_event()
    {
        var t = new GuestPlaybackTracker(_clock);
        for (var i = 0; i < GuestPlaybackTracker.MaxSessionsPerEvent + 5; i++)
        {
            t.Measure(Ev, B($"{i:x16}"));
            _clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        t.Quality(Ev).Sessions.Should().Be(GuestPlaybackTracker.MaxSessionsPerEvent);
        t.MeasuredEvents().Should().Equal(Ev);
        t.Forget(Ev);
        t.Quality(Ev).Sessions.Should().Be(0);
        t.MeasuredEvents().Should().BeEmpty();
    }

    [Fact]
    public void Players_that_left_the_cloud_are_counted_by_reason()
    {
        // D-089: why a guest's player moved itself to the PC, so the next real event tells us.
        var t = new GuestPlaybackTracker(_clock);
        t.Measure(Ev, B("00000000000000a1") with { Fallbacks = 1, FallbackWhy = "networkError:fragLoadError" }).Should().BeTrue();
        t.Measure(Ev, B("00000000000000a2") with { Fallbacks = 2, FallbackWhy = "networkError:fragLoadError" });
        t.Measure(Ev, B("00000000000000a3") with { Fallbacks = 1, FallbackWhy = "missing" });
        t.Measure(Ev, B("00000000000000a4")); // an older page, or one that stayed on the cloud
        t.Measure(Ev, B("00000000000000a5") with { Fallbacks = 1, FallbackWhy = "<b>bad</b>" }).Should().BeFalse();
        t.Measure(Ev, B("00000000000000a6") with { Fallbacks = -1 }).Should().BeFalse();

        var q = t.Quality(Ev);
        q.Fallbacks.Should().BeEquivalentTo(new Dictionary<string, int> { ["networkError:fragLoadError"] = 3, ["missing"] = 1 });
        GuestPlaybackTracker.Describe(null, q).Should().EndWith(
            " · players that left the cloud for the PC: 3× networkError:fragLoadError, 1× missing");
        GuestPlaybackTracker.Describe(null, t.Quality(Guid.NewGuid())).Should().NotContain("left the cloud");
    }

    [Fact]
    public void The_quality_each_guest_watches_is_counted()
    {
        // D-097: which of the qualities guests' players settled on (the short side of the picture).
        var t = new GuestPlaybackTracker(_clock);
        t.Measure(Ev, B("00000000000000b1") with { Quality = 1080 }).Should().BeTrue();
        t.Measure(Ev, B("00000000000000b2") with { Quality = 480 });
        t.Measure(Ev, B("00000000000000b3") with { Quality = 480 });
        t.Measure(Ev, B("00000000000000b4")); // an older page
        t.Measure(Ev, B("00000000000000b5") with { Quality = 0 }).Should().BeFalse();
        t.Measure(Ev, B("00000000000000b6") with { Quality = 99999 }).Should().BeFalse();

        var q = t.Quality(Ev);
        q.Qualities.Should().BeEquivalentTo(new Dictionary<int, int> { [1080] = 1, [480] = 2 });
        GuestPlaybackTracker.Describe(null, q).Should().EndWith(" · last seen at 1080p 1, 480p 2");
    }

    [Fact]
    public void The_quality_guests_pick_by_hand_is_counted()
    {
        // D-099: the page's quality menu. Auto (0) is the default and isn't listed.
        var t = new GuestPlaybackTracker(_clock);
        t.Measure(Ev, B("00000000000000c1") with { Quality = 480, Picked = 1080 }).Should().BeTrue();
        t.Measure(Ev, B("00000000000000c2") with { Quality = 720, Picked = 0 }).Should().BeTrue();
        t.Measure(Ev, B("00000000000000c3") with { Quality = 480, Picked = 480 });
        t.Measure(Ev, B("00000000000000c4") with { Picked = -1 }).Should().BeFalse();

        var q = t.Quality(Ev);
        q.Picked.Should().BeEquivalentTo(new Dictionary<int, int> { [1080] = 1, [480] = 1 });
        GuestPlaybackTracker.Describe(null, q).Should().EndWith(
            " · last seen at 720p 1, 480p 2 · picked by the guest (instead of Auto): 1080p 1, 480p 1");
    }

    [Fact]
    public void How_far_behind_live_guests_watch_is_measured()
    {
        // D-123: each page's median since its last report; the Studio shows the guests reporting in the last 90 s.
        var t = new GuestPlaybackTracker(_clock);
        t.BehindLive(Ev).Should().BeNull();
        t.Measure(Ev, B("00000000000000d1") with { BehindS = 6 }).Should().BeTrue();
        t.Measure(Ev, B("00000000000000d2") with { BehindS = 8 });
        t.Measure(Ev, B("00000000000000d3") with { BehindS = 30 });
        t.Measure(Ev, B("00000000000000d4")); // an older page, or a replay
        t.Measure(Ev, B("00000000000000d5") with { BehindS = -1 }).Should().BeFalse();
        t.Measure(Ev, B("00000000000000d6") with { BehindS = 601 }).Should().BeFalse();
        t.Measure(Ev, B("00000000000000d7") with { BehindS = double.NaN }).Should().BeFalse();
        t.BehindLive(Ev).Should().Be(8);
        t.Quality(Ev).BehindMedianS.Should().Be(8);
        t.Quality(Ev).BehindP90S.Should().Be(30);
        GuestPlaybackTracker.Describe(null, t.Quality(Ev)).Should().Contain(" · behind live median 8.0 s, worst 10% 30.0 s · ");

        _clock.Advance(TimeSpan.FromSeconds(100));
        t.Measure(Ev, B("00000000000000d1") with { BehindS = 5 });
        t.BehindLive(Ev).Should().Be(5, "only the guests that reported lately");
        _clock.Advance(TimeSpan.FromSeconds(100));
        t.BehindLive(Ev).Should().BeNull("nobody reported lately");
        t.Quality(Ev).BehindMedianS.Should().Be(8, "the event's summary uses all when none are recent");
    }

    [Fact]
    public void Log_line_reads_like_the_Studio()
    {
        var q = new PlaybackQuality(40, 2100, 5800, 7, 9, 2391, 35, 5, 21, 19);
        GuestPlaybackTracker.Describe(new EventStudio.Core.Media.GuestPlayback(38, 2), q).Should().Be(
            "38 watching, 2 buffering · first picture median 2.1 s, slowest 10% 5.8 s (40 page loads) · " +
            "stalled 0.4% of 40 min watched, 7 stalls · page loads from cloud 35, PC 5; Safari player 21, hls.js 19");
        var before = q with { Stalls = 6, StalledS = 6, WatchedS = 2391 - 57 }; // last minute: 3 s stalled, 57 s played
        GuestPlaybackTracker.Describe(new EventStudio.Core.Media.GuestPlayback(38, 0), q, before).Should().Contain(
            "last minute: stalled 5.0% of 1 min watched, 1 stall ·");
    }
}
