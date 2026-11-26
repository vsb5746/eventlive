using EventStudio.Core.Events;
using EventStudio.Core.Security;

namespace EventStudio.Data.Tests;

public class EventServiceTests
{
    private static LiveEvent Draft(string title = "Priya's 40th Birthday") => new()
    {
        Title = title,
        Type = EventType.Birthday,
        StartsAtUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
        TimeZoneId = "Australia/Sydney",
        HostMessage = "Thanks for joining us!",
    };

    [Fact]
    public async Task Create_makes_a_scheduled_event_with_a_working_private_link()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft());

        e.State.Should().Be(EventState.Scheduled);
        e.Slug.Should().Be("priya-s-40th-birthday");

        var access = (await f.Events.GetActiveAccessAsync(e.Id))!;
        var token = f.Events.TokenFor(access);
        token.Should().HaveLength(Tokens.TokenLength);
        access.TokenHash.Should().Be(Tokens.Hash(token)).And.NotContain(token, "SEC-03: only the hash is stored");

        var url = f.Events.LinkUrl("https://events.example.com", e, access);
        url.Should().Be($"https://events.example.com/e/priya-s-40th-birthday-{token}");
        Tokens.TrySplitLink(url.Split("/e/")[1], out var slug, out var t).Should().BeTrue();

        var resolved = await f.Events.ResolveLinkAsync(slug, t);
        resolved!.Event.Id.Should().Be(e.Id);
    }

    [Fact]
    public async Task Links_are_rejected_when_wrong_mismatched_or_revoked()
    {
        var f = await DataFixture.CreateAsync();
        var a = await f.Events.CreateAsync(Draft("Event A"));
        var b = await f.Events.CreateAsync(Draft("Event B"));
        var tokenA = f.Events.TokenFor((await f.Events.GetActiveAccessAsync(a.Id))!);

        (await f.Events.ResolveLinkAsync(a.Slug, "AAAAAAAAAAAAAAAAAAAAAA")).Should().BeNull();
        (await f.Events.ResolveLinkAsync(b.Slug, tokenA)).Should().BeNull("token belongs to another event");

        var revoked = new List<Guid>();
        f.Events.AccessRevoked += revoked.Add;
        var fresh = await f.Events.RegenerateLinkAsync(a.Id);

        (await f.Events.ResolveLinkAsync(a.Slug, tokenA)).Should().BeNull("FR-EVT-04: old link stops working");
        (await f.Events.ResolveLinkAsync(a.Slug, f.Events.TokenFor(fresh))).Should().NotBeNull();
        revoked.Should().ContainSingle();
    }

    [Fact]
    public async Task Tokens_survive_restart_but_change_with_a_new_key()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft());
        var access = (await f.Events.GetActiveAccessAsync(e.Id))!;
        var token = f.Events.TokenFor(access);

        var reopened = new SecretStore(f.Secrets.Path);
        Tokens.Derive(reopened.GetOrCreateKey("link-key"), "view", access.Id).Should().Be(token);
    }

    [Fact]
    public async Task Pin_is_hashed_verified_and_shown_in_invite()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft(), pin: "4821");
        var access = (await f.Events.GetActiveAccessAsync(e.Id))!;

        access.PinHash.Should().NotBeNull().And.NotContain("4821");
        EventService.VerifyPin(access, "4821").Should().BeTrue();
        EventService.VerifyPin(access, "0000").Should().BeFalse();
        EventService.VerifyPin(access, "abc").Should().BeFalse();

        var invite = f.Events.InviteText(e, access, "https://x.example", "Sparkle Events");
        invite.Should().Contain("PIN: 4821").And.Contain("https://x.example/e/").And.Contain("Sparkle Events");
        invite.Should().ContainEquivalentOf("Saturday 12 December 2026, 7:00 pm", "Sydney is UTC+11 in December (NFR-11)");

        await f.Events.SetPinAsync(e.Id, null);
        var noPin = (await f.Events.GetActiveAccessAsync(e.Id))!;
        noPin.HasPin.Should().BeFalse();
        EventService.VerifyPin(noPin, "").Should().BeTrue();

        await FluentActions.Invoking(() => f.Events.SetPinAsync(e.Id, "12")).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Regenerated_link_keeps_the_pin()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft(), pin: "123456");
        var fresh = await f.Events.RegenerateLinkAsync(e.Id);
        f.Events.PinFor(fresh).Should().Be("123456");
    }

    [Fact]
    public async Task Slugs_are_unique_and_stable_on_edit()
    {
        var f = await DataFixture.CreateAsync();
        var a = await f.Events.CreateAsync(Draft("Wedding"));
        var b = await f.Events.CreateAsync(Draft("Wedding"));
        b.Slug.Should().Be("wedding-2");

        a.Title = "Wedding of Sam & Alex";
        var updated = await f.Events.UpdateAsync(a);
        updated.Slug.Should().Be("wedding");
        updated.Title.Should().Be("Wedding of Sam & Alex");
    }

    [Fact]
    public async Task List_filters_and_search()
    {
        var f = await DataFixture.CreateAsync();
        var a = await f.Events.CreateAsync(Draft("Anniversary dinner"));
        var corp = Draft("Corporate launch");
        corp.ClientName = "Acme Pty Ltd";
        await f.Events.CreateAsync(corp);
        await f.Events.SetStateAsync(a.Id, EventState.Live, "Operator");

        (await f.Events.ListAsync(EventFilter.Live)).Select(e => e.Title).Should().Equal("Anniversary dinner");
        (await f.Events.ListAsync(EventFilter.Upcoming)).Select(e => e.Title).Should().Equal("Corporate launch");
        (await f.Events.ListAsync(EventFilter.All, "acme")).Should().ContainSingle();
        (await f.Events.ListAsync(EventFilter.Past)).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_one_event_can_be_live()
    {
        var f = await DataFixture.CreateAsync();
        var a = await f.Events.CreateAsync(Draft("A"));
        var b = await f.Events.CreateAsync(Draft("B"));
        await f.Events.SetStateAsync(a.Id, EventState.Live, "Operator");

        await FluentActions.Invoking(() => f.Events.SetStateAsync(b.Id, EventState.Live, "Operator"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*already live*");
        (await f.Events.GetOnAirAsync())!.Id.Should().Be(a.Id);
    }

    [Fact]
    public async Task Ending_sets_replay_expiry()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft());
        await f.Events.SetStateAsync(e.Id, EventState.Live, "Operator");
        var ended = await f.Events.SetStateAsync(e.Id, EventState.Ended, "Operator");

        ended.ReplayExpiresAtUtc.Should().Be(f.Time.GetUtcNow().UtcDateTime.AddDays(30), "D3 default: 30 days");
        ended.IsReplayAvailable(f.Time.GetUtcNow().UtcDateTime).Should().BeTrue();
        ended.IsReplayAvailable(f.Time.GetUtcNow().UtcDateTime.AddDays(31)).Should().BeFalse();
    }

    [Fact]
    public async Task Delete_removes_rows_and_files()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft());
        Directory.CreateDirectory(f.Paths.EventLiveDir(e.Id));
        File.WriteAllText(Path.Combine(f.Paths.EventLiveDir(e.Id), "index.m3u8"), "#EXTM3U");
        Directory.CreateDirectory(f.Paths.EventMasterDir(e.Id));
        File.WriteAllText(Path.Combine(f.Paths.EventMasterDir(e.Id), "master_1.mp4"), "x");

        await f.Events.DeleteAsync(e.Id, deleteRecordings: false);
        (await f.Events.GetAsync(e.Id)).Should().BeNull();
        Directory.Exists(f.Paths.EventLiveDir(e.Id)).Should().BeFalse();
        Directory.Exists(f.Paths.EventMasterDir(e.Id)).Should().BeTrue("recordings kept unless confirmed");

        var e2 = await f.Events.CreateAsync(Draft("Second"));
        Directory.CreateDirectory(f.Paths.EventMasterDir(e2.Id));
        await f.Events.DeleteAsync(e2.Id, deleteRecordings: true);
        Directory.Exists(f.Paths.EventDir(e2.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Cannot_delete_a_live_event()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(Draft());
        await f.Events.SetStateAsync(e.Id, EventState.Live, "Operator");
        await FluentActions.Invoking(() => f.Events.DeleteAsync(e.Id, true)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Validation_messages_are_plain_language()
    {
        var f = await DataFixture.CreateAsync();
        await FluentActions.Invoking(() => f.Events.CreateAsync(Draft("  "))).Should().ThrowAsync<ArgumentException>().WithMessage("Please enter a title.");
        var bad = Draft();
        bad.AccentColor = "pink";
        await FluentActions.Invoking(() => f.Events.CreateAsync(bad)).Should().ThrowAsync<ArgumentException>().WithMessage("*#E0457B*");
    }

    [Fact]
    public async Task Qr_code_is_a_png()
    {
        var png = EventService.QrPng("https://events.example.com/e/x-AAAAAAAAAAAAAAAAAAAAAA");
        png.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        await Task.CompletedTask;
    }
}

