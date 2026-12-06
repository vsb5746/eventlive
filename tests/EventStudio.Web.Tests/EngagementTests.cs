using System.Collections.Concurrent;
using System.Net;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Data;
using EventStudio.Web.Engagement;
using EventStudio.Web.Guest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>Chat, moderation, viewer count/cap, reactions, .ics (M2; AT-M2 #1–3).</summary>
public sealed class EngagementTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private EventService _events = null!;
    private WebApplication _app = null!;
    private LiveEvent _event = null!;
    private string _link = null!;
    private readonly List<IAsyncDisposable> _disposables = [];

    public async ValueTask InitializeAsync()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-eng").FullName);
        Directory.CreateDirectory(paths.DataRoot);
        var opts = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(paths.DatabaseFile)).Options;
        var factory = new Factory(opts);
        await DatabaseSetup.InitializeAsync(factory, paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(paths.SecretsFile), paths, _time, NullLogger<EventService>.Instance);
        _event = await _events.CreateAsync(new LiveEvent { Title = "Garden party", StartsAtUtc = DateTime.UtcNow, ChatEnabled = true });
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        _link = new Uri(_events.LinkUrl("http://localhost", _event, (await _events.GetActiveAccessAsync(_event.Id))!)).AbsolutePath;

        _app = GuestWebHost.Build(new WebServerOptions { HttpPort = 0, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"), BusinessName = "Pure Heart Events" }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton(new EngagementStore(factory, _time));
        });
        await _app.StartAsync();
        _app.Services.GetRequiredService<ChatService>().WordFilter = () => ["darn"];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables) await d.DisposeAsync();
        await _app.DisposeAsync();
    }

    private ChatService Chat => _app.Services.GetRequiredService<ChatService>();
    private ViewerTracker Tracker => _app.Services.GetRequiredService<ViewerTracker>();

    /// <summary>A guest browser: cookie jar + hub connection; records everything pushed to it.</summary>
    private sealed class Guest : IAsyncDisposable
    {
        public HubConnection Hub = null!;
        public HttpClient Http = null!;
        public ConcurrentQueue<ChatDto> Chat = new();
        public ConcurrentQueue<long> Deleted = new();
        public ConcurrentQueue<int> Counts = new();
        public ConcurrentQueue<string> Reactions = new();
        public ConcurrentQueue<ChatSettingsDto> Settings = new();
        public ValueTask DisposeAsync() => Hub.DisposeAsync();
    }

    private async Task<(Guest G, JoinResult Join)> NewGuestAsync(string? name = "Ana")
    {
        var server = _app.GetTestServer();
        var jar = new CookieContainer();
        var http = new HttpClient(new JarHandler(jar) { InnerHandler = server.CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
        (await http.GetAsync(_link)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await http.GetAsync("/e/" + _event.Slug)).StatusCode.Should().Be(HttpStatusCode.OK); // sets the viewer cookie

        var g = new Guest { Http = http };
        g.Hub = new HubConnectionBuilder().WithUrl("http://localhost/hubs/guest", o =>
        {
            o.HttpMessageHandlerFactory = _ => server.CreateHandler();
            o.Transports = HttpTransportType.LongPolling;
            o.Headers["Cookie"] = jar.GetCookieHeader(new Uri("http://localhost/"));
        }).Build();
        g.Hub.On<ChatDto>("Chat", m => g.Chat.Enqueue(m));
        g.Hub.On<long>("ChatDeleted", id => g.Deleted.Enqueue(id));
        g.Hub.On<int>("ViewerCount", n => g.Counts.Enqueue(n));
        g.Hub.On<string>("Reaction", k => g.Reactions.Enqueue(k));
        g.Hub.On<ChatSettingsDto>("ChatSettings", s => g.Settings.Enqueue(s));
        await g.Hub.StartAsync();
        _disposables.Add(g);
        var join = await g.Hub.InvokeAsync<JoinResult>("Join", _event.Slug, name);
        return (g, join);
    }

    private static async Task EventuallyAsync(Func<bool> cond, int ms = 5000)
    {
        for (var i = 0; i < ms / 20 && !cond(); i++) await Task.Delay(20);
        cond().Should().BeTrue();
    }

    [Fact]
    public async Task Chat_reaches_everyone_and_deletion_disappears_within_a_second()
    {
        var (a, joinA) = await NewGuestAsync("Ana");
        var (b, _) = await NewGuestAsync("Ben");
        joinA.State.Should().Be("live");
        joinA.Full.Should().BeFalse();
        await EventuallyAsync(() => Tracker.Count(_event.Id) == 2);

        var sent = await a.Hub.InvokeAsync<SendResult>("SendChat", "Happy birthday! <script>x</script> https://example.com");
        sent.Ok.Should().BeTrue(sent.Error);
        await EventuallyAsync(() => b.Chat.Count == 1);
        var msg = b.Chat.Single();
        msg.Author.Should().Be("Ana");
        msg.Text.Should().Contain("<script>", "stored as plain text; the page renders with textContent (SEC-07)");

        // AT-M2 #2: operator deletes → gone for everyone ≤ 1 s.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Chat.DeleteAsync(_event.Id, msg.Id);
        await EventuallyAsync(() => a.Deleted.Contains(msg.Id) && b.Deleted.Contains(msg.Id), 1000);
        sw.ElapsedMilliseconds.Should().BeLessThan(1000);

        // A late joiner gets history without the deleted message, plus host messages.
        await Chat.PostHostAsync(_event.Id, "Pure Heart Events", "Welcome everyone!");
        var (_, joinC) = await NewGuestAsync("Cleo");
        joinC.Messages.Should().ContainSingle().Which.IsHost.Should().BeTrue();
    }

    [Fact]
    public async Task Muted_guest_cannot_post_and_word_filter_masks()
    {
        var (a, _) = await NewGuestAsync("Ana");
        var r = await a.Hub.InvokeAsync<SendResult>("SendChat", "darn it, Darn!");
        r.Ok.Should().BeTrue();
        var stored = (await Chat.RecentAsync(_event.Id)).Single();
        stored.Text.Should().Be("**** it, ****!");

        await Chat.MuteAsync(_event.Id, stored.ViewerId!, true);
        _time.Advance(TimeSpan.FromSeconds(5));
        var muted = await a.Hub.InvokeAsync<SendResult>("SendChat", "hello?");
        muted.Ok.Should().BeFalse();
        muted.Error.Should().Contain("can't post");
    }

    [Fact]
    public async Task Slow_mode_and_rate_limit()
    {
        var (a, _) = await NewGuestAsync("Ana");
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "one")).Ok.Should().BeTrue();
        var fast = await a.Hub.InvokeAsync<SendResult>("SendChat", "two");
        fast.Ok.Should().BeFalse("SEC-06: 1 message per 2 s");
        fast.Error.Should().Contain("Slow mode");
        _time.Advance(TimeSpan.FromSeconds(2));
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "three")).Ok.Should().BeTrue();

        var e = (await _events.GetAsync(_event.Id))!;
        e.SlowModeSec = 30;
        await _events.UpdateAsync(e);
        await EventuallyAsync(() => a.Settings.Any(s => s.SlowModeSec == 30));
        _time.Advance(TimeSpan.FromSeconds(10));
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "four")).Ok.Should().BeFalse("FR-MOD-02 slow mode 30 s");
    }

    [Fact]
    public async Task Names_are_required_and_chat_can_be_turned_off()
    {
        var (a, _) = await NewGuestAsync(name: null);
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "hi")).Error.Should().Contain("name");
        (await a.Hub.InvokeAsync<SendResult>("SetName", "  Nana   Rose ")).Ok.Should().BeTrue();
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "hi")).Ok.Should().BeTrue();
        (await Chat.RecentAsync(_event.Id)).Single().AuthorName.Should().Be("Nana Rose");

        var e = (await _events.GetAsync(_event.Id))!;
        e.ChatEnabled = false;
        await _events.UpdateAsync(e);
        await EventuallyAsync(() => a.Settings.Any(s => !s.Enabled));
        _time.Advance(TimeSpan.FromSeconds(5));
        (await a.Hub.InvokeAsync<SendResult>("SendChat", "still here?")).Error.Should().Contain("turned off");
        (await a.Hub.InvokeAsync<SendResult>("SendChat", new string('x', 301))).Ok.Should().BeFalse();
    }

    [Fact]
    public async Task Viewer_cap_shows_event_full_and_admits_when_someone_leaves()
    {
        var e = (await _events.GetAsync(_event.Id))!;
        e.ViewerCap = 2;
        await _events.UpdateAsync(e);

        var (a, ja) = await NewGuestAsync("A");
        var (_, jb) = await NewGuestAsync("B");
        var (c, jc) = await NewGuestAsync("C");
        ja.Full.Should().BeFalse();
        jb.Full.Should().BeFalse();
        jc.Full.Should().BeTrue("AT-M2 #3: cap reached");
        Tracker.Count(_event.Id).Should().Be(2);

        // A second tab of an admitted viewer is not blocked.
        (await a.Hub.InvokeAsync<JoinResult>("Join", _event.Slug, "A")).Full.Should().BeFalse();

        await a.Hub.StopAsync();
        await EventuallyAsync(() => Tracker.Count(_event.Id) == 1);
        var retry = await c.Hub.InvokeAsync<JoinResult>("Join", _event.Slug, "C"); // the page retries every 30 s
        retry.Full.Should().BeFalse();
        retry.ViewerCount.Should().Be(2);
    }

    [Fact]
    public async Task Guest_playback_reports_reach_the_log_each_minute_and_as_a_final_summary()
    {
        var (a, _) = await NewGuestAsync("A");
        var (b, _) = await NewGuestAsync("B");
        var playback = _app.Services.GetRequiredService<GuestPlaybackTracker>();
        await a.Hub.InvokeAsync("PlayerState", "playing");
        await b.Hub.InvokeAsync("PlayerState", "holding");
        await a.Hub.InvokeAsync("PlayerStats", new PlaybackBeacon("00000000000000aa", 1800, 0, 0, 30, "cloud", "native"));
        await b.Hub.InvokeAsync("PlayerStats", new PlaybackBeacon("00000000000000bb", 4200, 2, 3, 27, "pc", "hlsjs"));
        await b.Hub.InvokeAsync("PlayerStats", new PlaybackBeacon("not a session", 1, 0, 0, 0, "pc", "hlsjs")); // ignored
        await EventuallyAsync(() => playback.Quality(_event.Id).Sessions == 2);

        var log = new ListLogger<GuestQualityLog>();
        var writer = new GuestQualityLog(playback, _events, _time, log);
        await writer.TickAsync(TestContext.Current.CancellationToken);
        log.Lines.Should().ContainSingle().Which.Should().Be("Guest playback: 2 watching, 1 buffering · " +
            "first picture median 1.8 s, slowest 10% 4.2 s (2 page loads) · stalled 5.0% of 1 min watched, 2 stalls · " +
            "page loads from cloud 1, PC 1; Safari player 1, hls.js 1");

        await _events.SetStateAsync(_event.Id, EventState.Ended, "test");
        await writer.TickAsync(TestContext.Current.CancellationToken);
        log.Lines.Should().HaveCount(1, "the final summary waits one pass for the guests' last reports");
        await writer.TickAsync(TestContext.Current.CancellationToken);
        log.Lines[^1].Should().Be("Guest playback for \"Garden party\", whole event: " +
            "first picture median 1.8 s, slowest 10% 4.2 s (2 page loads) · stalled 5.0% of 1 min watched, 2 stalls · " +
            "page loads from cloud 1, PC 1; Safari player 1, hls.js 1");
        playback.MeasuredEvents().Should().BeEmpty("forgotten once summarised");
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Information) lock (Lines) Lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task Watch_time_is_counted_for_guests_still_watching()
    {
        await NewGuestAsync("A");
        await EventuallyAsync(() => Tracker.Count(_event.Id) == 1);
        _time.Advance(TimeSpan.FromMinutes(10));
        await Tracker.FlushWatchTimeAsync(_event.Id);
        var store = _app.Services.GetRequiredService<EngagementStore>();
        (await store.BuildReportAsync(_event.Id))!.TotalWatchTime.Should().BeCloseTo(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromMinutes(5));
        await Tracker.FlushWatchTimeAsync(_event.Id);
        (await store.BuildReportAsync(_event.Id))!.TotalWatchTime.Should().BeCloseTo(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(2), "no double counting");
    }

    [Fact]
    public async Task Reactions_are_broadcast_and_rate_limited()
    {
        var (a, _) = await NewGuestAsync("A");
        var (b, _) = await NewGuestAsync("B");
        await a.Hub.InvokeAsync("SendReaction", "heart");
        await a.Hub.InvokeAsync("SendReaction", "party"); // too soon: dropped
        await a.Hub.InvokeAsync("SendReaction", "<img>"); // unknown kind: dropped
        await EventuallyAsync(() => b.Reactions.Count == 1);
        await Task.Delay(300);
        b.Reactions.Should().Equal("heart");
    }

    [Fact]
    public async Task Calendar_file_for_guests_only()
    {
        var (g, _) = await NewGuestAsync();
        var r = await g.Http.GetAsync($"/e/{_event.Slug}/event.ics");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.Should().Be("text/calendar");
        var ics = await r.Content.ReadAsStringAsync();
        ics.Should().StartWith("BEGIN:VCALENDAR\r\n").And.Contain("SUMMARY:Garden party (live stream)").And.Contain($"URL:http://localhost/e/{_event.Slug}");
        ics.Split("\r\n").Should().OnlyContain(l => System.Text.Encoding.UTF8.GetByteCount(l) <= 75, "RFC 5545 line folding");

        var anon = _app.GetTestServer().CreateClient();
        (await anon.GetAsync($"/e/{_event.Slug}/event.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>AT-M2 #1 (shortened): 20 viewers, chat at 1 msg/s; every viewer receives every message.</summary>
    [Fact]
    public async Task Twenty_viewers_with_chat_at_one_message_per_second()
    {
        var guests = new List<Guest>();
        for (var i = 0; i < 20; i++) guests.Add((await NewGuestAsync($"Guest {i}")).G);
        await EventuallyAsync(() => Tracker.Count(_event.Id) == 20);

        const int messages = 12;
        for (var i = 0; i < messages; i++)
        {
            var sender = guests[i % guests.Count];
            (await sender.Hub.InvokeAsync<SendResult>("SendChat", $"message {i}")).Ok.Should().BeTrue();
            await Task.Delay(1000);
        }
        await EventuallyAsync(() => guests.All(g => g.Chat.Count == messages), 10000);
        guests.Should().OnlyContain(g => g.Chat.Select(m => m.Text).SequenceEqual(Enumerable.Range(0, messages).Select(i => $"message {i}")),
            "messages arrive complete and in order");
    }

    [Fact]
    public void Text_rules()
    {
        ChatService.Mask("Scunthorpe is fine, darn is not", ["darn", "cunt"]).Should().Be("Scunthorpe is fine, **** is not");
        ChatService.CleanName("   ").Should().BeNull();
        ChatService.CleanName(new string('a', 60))!.Length.Should().Be(40);
        ChatService.CleanText("a\n\n\n\nb\u0007").Should().Be("a\n\nb");
        GuestHub.UaFamily("Mozilla/5.0 (iPhone) AppleWebKit Version/17 Mobile Safari/604.1").Should().Be("Safari");
        GuestHub.UaFamily("Mozilla/5.0 Chrome/130 Safari/537 Edg/130").Should().Be("Edge");
    }

    private sealed class JarHandler(CookieContainer jar) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = jar.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var v in values) jar.SetCookies(request.RequestUri!, v);
            return response;
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
