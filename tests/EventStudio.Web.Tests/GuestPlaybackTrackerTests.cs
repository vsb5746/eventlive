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
