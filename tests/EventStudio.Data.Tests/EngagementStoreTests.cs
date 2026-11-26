using EventStudio.Core.Events;

namespace EventStudio.Data.Tests;

public class EngagementStoreTests
{
    private static async Task<(DataFixture F, EngagementStore S, LiveEvent E)> SetupAsync()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(new LiveEvent { Title = "Party", StartsAtUtc = DateTime.UtcNow });
        return (f, new EngagementStore(f.Db, f.Time), e);
    }

    [Fact]
    public async Task Chat_recent_pin_delete()
    {
        var (_, s, e) = await SetupAsync();
        for (var i = 0; i < 205; i++) await s.AddMessageAsync(new ChatMessage { EventId = e.Id, AuthorName = "Ana", Text = $"m{i}" });

        var recent = await s.RecentAsync(e.Id);
        recent.Should().HaveCount(200, "FR-WEB-05");
        recent[0].Text.Should().Be("m5");
        recent[^1].Text.Should().Be("m204");

        var pinned = await s.PinAsync(e.Id, recent[0].Id);
        (await s.GetPinnedAsync(e.Id))!.Id.Should().Be(pinned!.Id);
        await s.PinAsync(e.Id, recent[1].Id);
        (await s.GetPinnedAsync(e.Id))!.Id.Should().Be(recent[1].Id, "only one pinned message");

        (await s.DeleteMessageAsync(recent[1].Id))!.DeletedAtUtc.Should().NotBeNull();
        (await s.GetPinnedAsync(e.Id)).Should().BeNull("deleting unpins");
        (await s.RecentAsync(e.Id)).Should().NotContain(m => m.Id == recent[1].Id);
        (await s.AllAsync(e.Id, includeDeleted: true)).Should().HaveCount(205);
    }

    [Fact]
    public async Task Viewers_watch_time_mute_and_report()
    {
        var (f, s, e) = await SetupAsync();
        await f.Events.SetStateAsync(e.Id, EventState.Live, "test");
        var session = await f.Events.StartSessionAsync(new StreamSession { EventId = e.Id, StartedAtUtc = f.Time.GetUtcNow().UtcDateTime });

        await s.TouchViewerAsync(e.Id, "v1", "Ana", "h1", "Chrome");
        await s.TouchViewerAsync(e.Id, "v2", null, "h2", "Safari");
        await s.TouchViewerAsync(e.Id, "v1", "Ana B", null, null);
        await s.AddWatchTimeAsync(e.Id, "v1", 600);
        await s.AddWatchTimeAsync(e.Id, "v2", 300);
        await s.RecordPeakAsync(e.Id, 2);
        await s.RecordPeakAsync(e.Id, 1);
        await s.SetMutedAsync(e.Id, "v2", true);
        (await s.GetViewerAsync(e.Id, "v2"))!.Muted.Should().BeTrue();
        (await s.GetViewerAsync(e.Id, "v1"))!.DisplayName.Should().Be("Ana B");

        await s.AddMessageAsync(new ChatMessage { EventId = e.Id, AuthorName = "Ana", Text = "hi" });
        f.Time.Advance(TimeSpan.FromMinutes(90));
        await f.Events.EndSessionAsync(session.Id);
        await f.Events.AddIncidentAsync(new Incident { SessionId = session.Id, Type = IncidentType.FfmpegCrash, Detail = "x" });

        var r = (await s.BuildReportAsync(e.Id))!;
        r.PeakViewers.Should().Be(2);
        r.TotalViewers.Should().Be(2);
        r.TotalWatchTime.Should().Be(TimeSpan.FromMinutes(15));
        r.ChatMessages.Should().Be(1);
        r.Incidents.Should().Be(1);
        r.LiveDuration.Should().Be(TimeSpan.FromMinutes(90));
    }

    [Fact]
    public async Task Deleting_the_event_removes_chat_and_viewers()
    {
        var (f, s, e) = await SetupAsync();
        await s.TouchViewerAsync(e.Id, "v1", "Ana", null, null);
        await s.AddMessageAsync(new ChatMessage { EventId = e.Id, AuthorName = "Ana", Text = "hi" });
        await f.Events.DeleteAsync(e.Id, deleteRecordings: true);
        (await s.GetViewerAsync(e.Id, "v1")).Should().BeNull("PRIV-03");
        (await s.AllAsync(e.Id, true)).Should().BeEmpty();
    }
}
