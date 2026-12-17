using System.Net;
using System.Text;
using System.Text.Json;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Data;
using EventStudio.Web.Engagement;
using EventStudio.Web.GuestSite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>D-117: the PC's side of the guest site — keys, what it publishes, the room it follows, the video it serves.</summary>
public sealed class GuestSiteTests : IAsyncLifetime
{
    private const string Key = "test-upload-key-0123456789";
    private static readonly GuestSiteTarget Site = GuestSiteTarget.From("https://watch.example.com/anything", Key)!;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
    private AppPaths _paths = null!;
    private EventService _events = null!;
    private EngagementStore _store = null!;
    private ChatService _chat = null!;
    private ViewerTracker _viewers = null!;
    private GuestPlaybackTracker _playback = null!;
    private readonly FakeSite _site = new();
    private GuestSiteSync _sync = null!;
    private GuestSiteTarget? _target = Site;

    public async ValueTask InitializeAsync()
    {
        _paths = new AppPaths(Directory.CreateTempSubdirectory("es-site").FullName);
        Directory.CreateDirectory(_paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(_paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, _paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(_paths.SecretsFile), _paths, _time, NullLogger<EventService>.Instance);
        _store = new EngagementStore(factory, _time);
        _chat = new ChatService(_store, _events, _time);
        _viewers = new ViewerTracker(_store, _events, _time);
        _playback = new GuestPlaybackTracker(_time);
        _sync = new GuestSiteSync(new GuestSiteClient(new HttpClient(_site)), _events, _store, _chat, _viewers, _playback,
            NoCloudMedia.Instance, _paths, _time, NullLogger<GuestSiteSync>.Instance, new GuestSiteSettings
            {
                Target = () => _target,
                PcOrigin = () => "https://live.example.com",
                BusinessName = () => "Sparkle Events",
                Words = () => ["darn"],
            });
    }

    public async ValueTask DisposeAsync() => await _sync.DisposeAsync();

    private Task<LiveEvent> NewEventAsync(string title = "Sam & Alex", string? pin = null) => _events.CreateAsync(new LiveEvent
    {
        Title = title, StartsAtUtc = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc), ClientName = "Private Person",
        ClientEmail = "private@example.com", Notes = "private notes",
    }, pin);

    // ---- keys ----

    [Fact]
    public void A_ticket_made_by_the_Worker_is_accepted()
    {
        // From tools/cloudflare/guest-worker.js mediaTicket(Key, id, 2026-12-20T12:00:00Z): the PC and the Worker agree.
        const string fromWorker = "ASNFZ4mrze8BI0VniavN7wAAAABrJ8NAlUU04Yan3CPXdR5M9ZEjjA";
        var id = Guid.ParseExact("0123456789abcdef0123456789abcdef", "N");
        GuestSiteKeys.Verify(Key, fromWorker, id, _time.GetUtcNow()).Should().BeTrue();
        GuestSiteKeys.Create(Key, id, new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)).Should().Be(fromWorker);
        // The purpose keys match too (guest-worker.js purposeKey).
        Convert.ToHexStringLower(GuestSiteKeys.Derive(Key, "guest-cookie")).Should().Be("732871606e859cad17c7f409361b2d7c05651ab37668f42d091a9b51e46bf77f");
    }

    [Fact]
    public void A_ticket_is_refused_for_another_event_key_or_after_it_expires()
    {
        var id = Guid.NewGuid();
        var ticket = GuestSiteKeys.Create(Key, id, _time.GetUtcNow().AddHours(12));
        GuestSiteKeys.Verify(Key, ticket, id, _time.GetUtcNow()).Should().BeTrue();
        GuestSiteKeys.Verify(Key, ticket, Guid.NewGuid(), _time.GetUtcNow()).Should().BeFalse();
        GuestSiteKeys.Verify("another-key", ticket, id, _time.GetUtcNow()).Should().BeFalse();
        GuestSiteKeys.Verify(Key, ticket, id, _time.GetUtcNow().AddHours(13)).Should().BeFalse();
        GuestSiteKeys.Verify(Key, GuestSiteKeys.Create(Key, id, _time.GetUtcNow().AddDays(30)), id, _time.GetUtcNow()).Should().BeFalse("no tickets for longer than 12 h");
        GuestSiteKeys.Verify(Key, ticket[..^2] + (ticket.EndsWith("AA", StringComparison.Ordinal) ? "BB" : "AA"), id, _time.GetUtcNow()).Should().BeFalse();
        GuestSiteKeys.Verify(Key, "not a ticket", id, _time.GetUtcNow()).Should().BeFalse();
        GuestSiteKeys.Verify("", ticket, id, _time.GetUtcNow()).Should().BeFalse();
    }

    [Theory]
    [InlineData("https://watch.example.com", "set", "https://watch.example.com")]
    [InlineData(" https://watch.example.com/e/x ", "set", "https://watch.example.com")]
    [InlineData("http://watch.example.com", "set", null)]
    [InlineData("https://watch.example.com", "", null)]
    [InlineData("", "set", null)]
    public void The_guest_site_is_on_only_with_an_https_address_and_the_key(string url, string key, string? origin) =>
        GuestSiteTarget.From(url, key)?.Origin.Should().Be(origin);

    // ---- publishing ----

    [Fact]
    public async Task Events_are_published_with_link_hashes_only_and_nothing_private()
    {
        var e = await NewEventAsync(pin: "4821");
        await _sync.PassAsync(default);

        var put = _site.Requests.Single(r => r.Method == "PUT" && r.Path == $"/pc/events/{e.Id:N}");
        put.Auth.Should().Be("Bearer " + Key);
        var s = JsonDocument.Parse(put.Body).RootElement;
        s.GetProperty("slug").GetString().Should().Be(e.Slug);
        s.GetProperty("state").GetString().Should().Be("Scheduled");
        s.GetProperty("pcMediaUrl").GetString().Should().Be($"https://live.example.com/media/{e.Id:N}/live/index.m3u8");
        s.GetProperty("words")[0].GetString().Should().Be("darn");
        var access = (await _events.GetActiveAccessAsync(e.Id))!;
        var link = s.GetProperty("access")[0];
        link.GetProperty("tokenHash").GetString().Should().Be(access.TokenHash).And.MatchRegex("^[0-9a-f]{64}$");
        link.GetProperty("pinHash").GetString().Should().StartWith("pbkdf2-sha256$");
        put.Body.Should().NotContain("Private Person").And.NotContain("private@example.com").And.NotContain("private notes")
            .And.NotContain(_events.TokenFor(access)).And.NotContain("4821");
        _site.Requests.Should().Contain(r => r.Method == "PUT" && r.Path == "/pc/brand" && r.Body.Contains("Sparkle Events"));

        // Nothing changed: nothing sent again.
        _site.Requests.Clear();
        _time.Advance(GuestSiteSync.PublishEvery);
        await _sync.PassAsync(default);
        _site.Requests.Should().NotContain(r => r.Method == "PUT");
    }

    [Fact]
    public async Task A_new_link_is_published_at_once_and_a_deleted_event_is_deleted_there()
    {
        var e = await NewEventAsync();
        await _sync.PassAsync(default);
        var before = (await _events.GetActiveAccessAsync(e.Id))!;
        await _events.RegenerateLinkAsync(e.Id); // FR-EVT-04
        _site.Requests.Clear();
        await _sync.PassAsync(default);
        var put = _site.Requests.Single(r => r.Method == "PUT" && r.Path == $"/pc/events/{e.Id:N}");
        put.Body.Should().NotContain(before.TokenHash);

        await _events.DeleteAsync(e.Id, deleteRecordings: true);
        await _sync.PassAsync(default);
        _site.Requests.Should().Contain(r => r.Method == "DELETE" && r.Path == $"/pc/events/{e.Id:N}");
    }

    [Fact]
    public async Task Ended_with_a_replay_says_until_when()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        await _events.SetStateAsync(e.Id, EventState.Ended, "test");
        var ended = (await _events.GetAsync(e.Id))!;
        var s = GuestSnapshot.Build(ended, [], null, "/media/x", null, null, []);
        s.State.Should().Be("Ended");
        s.ReplayUntil.Should().Be(ended.ReplayExpiresAtUtc ?? new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        s.PcMediaUrl.Should().BeNull("no public address: no fallback to this PC");
        s.DataUntil.Should().Be(ended.ReplayExpiresAtUtc, "D-129: the guest site removes chat and viewers then, as the PC does");
        s.ToJson().Should().Contain("\"dataUntil\"");
        GuestSnapshot.Build(e, [], null, "/media/x", null, null, []).DataUntil.Should().BeNull("not ended yet");
    }

    [Fact]
    public async Task Nothing_is_sent_while_the_guest_site_is_off()
    {
        _target = null;
        await NewEventAsync();
        await _sync.PassAsync(default);
        _site.Requests.Should().BeEmpty();
        _sync.Handles(Guid.NewGuid()).Should().BeFalse();
    }

    // ---- following the room ----

    [Fact]
    public async Task The_room_feeds_chat_viewers_and_players_into_the_Studio_once()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        var posted = new List<ChatMessage>();
        _chat.MessagePosted += posted.Add;
        var counts = new List<int>();
        _viewers.CountChanged += (_, n) => counts.Add(n);
        _site.Room = new
        {
            now = 1_000_000L, viewerCount = 2, peak = 3, playback = new { watching = 2, buffering = 1 },
            messages = new[] { new { id = 1L, author = "Ann", text = "Hello", sentAtUtc = "2026-12-20T09:00:00Z", isHost = false, viewer = "abcdefghijklmnop", deleted = false } },
            viewers = new[] { new { id = "abcdefghijklmnop", name = "Ann", muted = false, firstSeenUtc = "2026-12-20T08:59:00Z", lastSeenUtc = "2026-12-20T09:00:00Z", watchS = 60L, ipHash = "h", ua = "Safari" } },
            beacons = new[] { new { session = "0123456789abcdef", firstFrameMs = 900.0, stalls = 1, stalledS = 2.0, watchedS = 60.0, source = "cloud", player = "hlsjs", fallbacks = 0 } },
        };
        await _sync.PassAsync(default);
        await _sync.PassAsync(default); // the same messages again: kept once

        posted.Should().ContainSingle().Which.Should().Match<ChatMessage>(m => m.CloudId == 1 && m.Text == "Hello" && m.AuthorName == "Ann");
        (await _chat.RecentAsync(e.Id)).Should().ContainSingle();
        _site.Requests.Where(r => r.Path.StartsWith($"/pc/events/{e.Id:N}/room", StringComparison.Ordinal)).Select(r => r.Query)
            .Should().Equal("?after=0&since=0", "?after=1&since=999000");
        _viewers.Count(e.Id).Should().Be(2);
        counts.Should().Equal(2);
        _playback.Summary(e.Id).Should().Be(new GuestPlayback(2, 1)); // D-086: the phone's health light
        _playback.Quality(e.Id).Sessions.Should().Be(1);                // D-088
        var viewer = (await _store.GetViewerAsync(e.Id, "abcdefghijklmnop"))!;
        viewer.WatchSeconds.Should().Be(60);
        viewer.UserAgentFamily.Should().Be("Safari");

        _time.Advance(GuestPlaybackTracker.RoomReportLifetime + TimeSpan.FromSeconds(1));
        _playback.Summary(e.Id).Should().Be(new GuestPlayback(0, 0), "an old report from the room is not trusted");
    }

    [Fact]
    public async Task Host_messages_and_moderation_go_to_the_room()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        _site.PostedId = 41;
        var host = (await _chat.PostHostAsync(e.Id, "Sam", "Thanks all")).Message!;
        await _chat.PinAsync(e.Id, host.Id);
        await _chat.DeleteAsync(e.Id, host.Id);
        await _chat.MuteAsync(e.Id, "abcdefghijklmnop", true);
        await _sync.PassAsync(default);

        var ops = _site.Requests.Where(r => r.Method == "POST").Select(r => (r.Path.Split('/')[^1], r.Body)).ToList();
        ops.Should().Equal(
            ("chat", """{"author":"Sam","text":"Thanks all"}"""),
            ("pin", """{"id":41}"""),
            ("delete", """{"id":41}"""), // the room unpins it there itself
            ("mute", """{"viewer":"abcdefghijklmnop","muted":true}"""));
        (await _store.GetMessageAsync(host.Id))!.CloudId.Should().Be(41);
    }

    private GuestSiteSync NewSync() => new(new GuestSiteClient(new HttpClient(_site)), _events, _store, _chat, _viewers, _playback,
        NoCloudMedia.Instance, _paths, _time, NullLogger<GuestSiteSync>.Instance, new GuestSiteSettings
        {
            Target = () => _target,
            PcOrigin = () => "https://live.example.com",
            BusinessName = () => "Sparkle Events",
            Words = () => ["darn"],
        });

    [Fact]
    public async Task D127_an_event_deleted_while_the_guest_site_was_off_is_deleted_there_once_it_is_on_again()
    {
        var keep = await NewEventAsync("Keep");
        var gone = await NewEventAsync("Gone");
        await _sync.PassAsync(default);
        _site.Held.Should().BeEquivalentTo([keep.Id, gone.Id]);

        _target = null; // switched off
        await _sync.PassAsync(default);
        await _events.DeleteAsync(gone.Id, deleteRecordings: true);
        _target = Site;
        await _sync.PassAsync(default);
        _site.Held.Should().BeEquivalentTo([keep.Id], "review item 5: the site no longer shows a deleted event");
    }

    [Fact]
    public async Task D127_an_event_deleted_while_the_site_could_not_be_reached_is_deleted_there_after_a_restart()
    {
        var gone = await NewEventAsync("Gone");
        await _sync.PassAsync(default);
        _site.Held.Should().Contain(gone.Id);
        _site.FailNext = 100;
        await _events.DeleteAsync(gone.Id, deleteRecordings: true);
        await _sync.PassAsync(default).ContinueWith(_ => { });
        await _sync.DisposeAsync(); // EventStudio closes; the next start knows nothing of what it had sent

        _site.FailNext = 0;
        await using var restarted = NewSync();
        await restarted.PassAsync(default);
        _site.Held.Should().NotContain(gone.Id);
        _site.Requests.Should().Contain(r => r.Method == "DELETE" && r.Path == $"/pc/events/{gone.Id:N}");

        // Then only every hour (listing costs against the free plan's daily limit).
        _site.Requests.Clear();
        _time.Advance(GuestSiteSync.PublishEvery);
        await restarted.PassAsync(default);
        _site.Requests.Should().NotContain(r => r.Method == "GET" && r.Path == "/pc/events");
        _time.Advance(GuestSiteSync.SweepEvery);
        await restarted.PassAsync(default);
        _site.Requests.Should().Contain(r => r.Method == "GET" && r.Path == "/pc/events");
    }

    [Fact]
    public async Task D132_an_empty_database_or_another_PC_never_deletes_the_site_s_events()
    {
        // The guest site already holds events this database has never had: a new or rebuilt PC, a restored or empty
        // database, a test laptop set to the same guest site and key.
        Guid[] others = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        foreach (var id in others) _site.Held.Add(id);

        await _sync.PassAsync(default); // empty database: first check right after start
        _site.Held.Should().BeEquivalentTo(others);

        var mine = await NewEventAsync("Mine");
        _time.Advance(GuestSiteSync.SweepEvery);
        await _sync.PassAsync(default);
        _site.Held.Should().BeEquivalentTo([.. others, mine.Id]);
        _site.Requests.Should().NotContain(r => r.Method == "DELETE" && others.Any(o => r.Path == $"/pc/events/{o:N}"));

        // Its own deletions still go, also across a restart, and the others still stay.
        await _events.DeleteAsync(mine.Id, deleteRecordings: true);
        await _sync.DisposeAsync();
        await using var restarted = NewSync();
        _site.Held.Add(mine.Id); // as if the delete had not reached the site before the restart
        await restarted.PassAsync(default);
        _site.Held.Should().BeEquivalentTo(others);
    }

    [Fact]
    public async Task D127_with_a_guest_site_that_cant_list_its_events_nothing_breaks()
    {
        _site.CanList = false;
        var e = await NewEventAsync();
        await _sync.PassAsync(default);
        _sync.Problem.Should().BeNull();
        _site.Held.Should().Contain(e.Id);
    }

    [Fact]
    public async Task D127_host_actions_waiting_for_the_site_survive_a_restart_and_go_out_in_order()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        await _sync.PassAsync(default);
        _site.PostedId = 41;
        var host = (await _chat.PostHostAsync(e.Id, "Sam", "Thanks all")).Message!;
        await _sync.PassAsync(default); // posted: number 41 there
        _site.FailNext = 100; // the site can't be reached
        await _chat.DeleteAsync(e.Id, host.Id);
        await _chat.MuteAsync(e.Id, "abcdefghijklmnop", true);
        await _sync.PassAsync(default).ContinueWith(_ => { });
        _sync.Waiting.Should().Be(2);
        await _sync.DisposeAsync(); // the PC turns off

        _site.FailNext = 0;
        _site.Requests.Clear();
        await using var restarted = NewSync();
        restarted.Waiting.Should().Be(2);
        await restarted.PassAsync(default);
        _site.Requests.Where(r => r.Method == "POST").Select(r => (r.Path.Split('/')[^1], r.Body)).Should().Equal(
            ("delete", """{"id":41}"""),
            ("mute", """{"viewer":"abcdefghijklmnop","muted":true}"""));
        restarted.Waiting.Should().Be(0);
        File.Exists(Path.Combine(_paths.DataRoot, "guest-site-outbox.json")).Should().BeFalse("nothing left to send");
    }

    [Fact]
    public async Task D127_an_action_the_site_will_never_take_is_dropped_instead_of_holding_up_the_rest()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        await _chat.MuteAsync(e.Id, "abcdefghijklmnop", true);
        _site.PostAnswer = HttpStatusCode.BadRequest;
        await _sync.PassAsync(default);
        _sync.Waiting.Should().Be(0);

        _site.PostAnswer = HttpStatusCode.TooManyRequests; // try again later
        await _chat.MuteAsync(e.Id, "abcdefghijklmnop", false);
        await _sync.PassAsync(default).ContinueWith(_ => { });
        _sync.Waiting.Should().Be(1);
        _site.PostAnswer = null;
        await _sync.PassAsync(default);
        _sync.Waiting.Should().Be(0);
    }

    [Fact]
    public void D127_a_damaged_waiting_list_is_set_aside_and_the_queue_starts_empty()
    {
        var file = Path.Combine(_paths.DataRoot, "outbox-test.json");
        File.WriteAllText(file, "{ not json");
        var box = new GuestSiteOutbox(file, NullLogger.Instance);
        box.Count.Should().Be(0);
        File.Exists(file + ".bad").Should().BeTrue();
        box.Enqueue(new GuestSiteOp(Guid.NewGuid(), "pin", 3));
        new GuestSiteOutbox(file, NullLogger.Instance).Count.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_request_is_tried_again_on_the_next_pass()
    {
        var e = await NewEventAsync();
        _site.FailNext = 1;
        await _sync.PassAsync(default).ContinueWith(_ => { }); // the loop logs it
        await _sync.PassAsync(default);
        _site.Requests.Should().Contain(r => r.Method == "PUT" && r.Path == $"/pc/events/{e.Id:N}");
    }

    // ---- the PC's web server with the guest site on ----

    [Fact]
    public async Task Old_links_go_to_the_guest_site_and_its_guests_get_the_video_with_a_ticket()
    {
        var e = await NewEventAsync();
        await _events.SetStateAsync(e.Id, EventState.Live, "test");
        var live = Directory.CreateDirectory(_paths.EventLiveDir(e.Id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(live, "index.m3u8"), "#EXTM3U\n#EXTINF:2,\nseg_00000.ts\n");
        await File.WriteAllBytesAsync(Path.Combine(live, "seg_00000.ts"), new byte[100]);

        var app = GuestWebHost.Build(new WebServerOptions
        {
            HttpPort = 0, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"), GuestSite = () => _target,
        }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(_paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton<ICloudMedia>(NoCloudMedia.Instance);
        });
        await app.StartAsync();
        try
        {
            var c = new HttpClient(app.GetTestServer().CreateHandler()) { BaseAddress = new Uri("http://localhost") };
            var link = new Uri(_events.LinkUrl("http://localhost", e, (await _events.GetActiveAccessAsync(e.Id))!)).AbsolutePath;
            var r = await c.GetAsync(link);
            r.StatusCode.Should().Be(HttpStatusCode.Redirect);
            r.Headers.Location!.AbsoluteUri.Should().Be("https://watch.example.com" + link);

            var ticket = GuestSiteKeys.Create(Key, e.Id, _time.GetUtcNow().AddHours(12));
            var pl = await c.GetAsync($"/media/{e.Id:N}/t/{ticket}/live/index.m3u8");
            pl.StatusCode.Should().Be(HttpStatusCode.OK);
            pl.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal("https://watch.example.com");
            (await c.GetAsync($"/media/{e.Id:N}/t/{ticket}/live/seg_00000.ts")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await c.GetAsync($"/media/{e.Id:N}/t/{GuestSiteKeys.Create("other", e.Id, _time.GetUtcNow().AddHours(1))}/live/index.m3u8"))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await c.GetAsync($"/media/{e.Id:N}/live/index.m3u8")).StatusCode.Should().Be(HttpStatusCode.NotFound, "no cookie, no ticket");

            await _events.SetStateAsync(e.Id, EventState.Ended, "test");
            await _events.UpdateAsync(await WithoutReplay(e.Id));
            (await c.GetAsync($"/media/{e.Id:N}/t/{ticket}/live/index.m3u8")).StatusCode.Should().Be(HttpStatusCode.NotFound, "no replay: no video");

            _target = null; // guest site off: links work here again
            (await c.GetAsync(link)).Headers.Location!.ToString().Should().Be("/e/" + e.Slug);
        }
        finally { await app.DisposeAsync(); }
    }

    private async Task<LiveEvent> WithoutReplay(Guid id)
    {
        var e = (await _events.GetAsync(id))!;
        e.ReplayEnabled = false;
        return e;
    }

    // ---- helpers ----

    private sealed record Sent(string Method, string Path, string Query, string Body, string? Auth);

    /// <summary>The guest site's PC API, as far as the PC uses it.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];
        public object Room { get; set; } = new { now = 0L, viewerCount = 0, peak = 0, playback = new { watching = 0, buffering = 0 }, messages = Array.Empty<object>(), viewers = Array.Empty<object>(), beacons = Array.Empty<object>() };
        public long PostedId { get; set; } = 1;
        public int FailNext { get; set; }
        /// <summary>D-127: the events the site holds (PUT adds, DELETE removes); false: an older Worker (GET /pc/events → 404).</summary>
        public HashSet<Guid> Held { get; } = [];
        public bool CanList { get; set; } = true;
        /// <summary>Answer this status to POSTs (moderation) instead of the usual one.</summary>
        public HttpStatusCode? PostAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : request.Content.Headers.ContentType?.MediaType == "application/json"
                ? await request.Content.ReadAsStringAsync(ct) : $"<{(await request.Content.ReadAsByteArrayAsync(ct)).Length} bytes>";
            lock (Requests) Requests.Add(new Sent(request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, body,
                request.Headers.Authorization?.ToString()));
            if (FailNext > 0) { FailNext--; return new HttpResponseMessage(HttpStatusCode.BadGateway); }
            var path = request.RequestUri.AbsolutePath;
            if (PostAnswer is { } answer && request.Method == HttpMethod.Post) return new HttpResponseMessage(answer);
            if (path == "/pc/events" && request.Method == HttpMethod.Get)
            {
                if (!CanList) return new HttpResponseMessage(HttpStatusCode.NotFound);
                lock (Held) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ids = Held.Select(g => g.ToString("N")) }), Encoding.UTF8, "application/json") };
            }
            if (System.Text.RegularExpressions.Regex.Match(path, "^/pc/events/([0-9a-f]{32})$") is { Success: true } one)
            {
                lock (Held)
                {
                    if (request.Method == HttpMethod.Put) Held.Add(Guid.ParseExact(one.Groups[1].Value, "N"));
                    else if (request.Method == HttpMethod.Delete) Held.Remove(Guid.ParseExact(one.Groups[1].Value, "N"));
                }
            }
            string? json = null;
            if (path.EndsWith("/room", StringComparison.Ordinal)) json = JsonSerializer.Serialize(Room);
            else if (path.EndsWith("/chat", StringComparison.Ordinal)) json = "{\"ok\":true,\"message\":{\"id\":" + PostedId + "}}";
            return json is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
