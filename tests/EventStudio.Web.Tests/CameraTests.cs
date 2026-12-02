using System.Net;
using System.Net.WebSockets;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Phone;
using EventStudio.Data;
using EventStudio.Web.Camera;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>FR-PHONE-01…06: pairing, camera cookie, video WebSocket, control hub, revocation (docs/proposals/phone-camera.md).</summary>
public sealed class CameraTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    private readonly FakeSink _sink = new();
    private readonly FakeController _controller = new();
    private EventService _events = null!;
    private WebApplication _app = null!;
    private LiveEvent _event = null!;
    private LiveEvent _other = null!;
    private CameraAccessService _cameras = null!;

    public async ValueTask InitializeAsync()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-cam").FullName);
        Directory.CreateDirectory(paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(paths.SecretsFile), paths, _time, NullLogger<EventService>.Instance);
        _event = await _events.CreateAsync(new LiveEvent { Title = "Wedding", StartsAtUtc = new DateTime(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc) });
        _other = await _events.CreateAsync(new LiveEvent { Title = "Other", StartsAtUtc = new DateTime(2026, 12, 7, 7, 0, 0, DateTimeKind.Utc) });

        _app = GuestWebHost.Build(new WebServerOptions { HttpPort = 0, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"), BusinessName = "Pure Heart Events" }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton<IPhoneVideoSink>(_sink);
            b.Services.AddSingleton<IPhoneCameraController>(_controller);
        });
        await _app.StartAsync();
        _cameras = _app.Services.GetRequiredService<CameraAccessService>();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private TestServer Server => _app.GetTestServer();

    private (HttpClient Client, CookieContainer Jar) NewPhone()
    {
        var jar = new CookieContainer();
        return (new HttpClient(new CookieHandler(jar) { InnerHandler = Server.CreateHandler() }) { BaseAddress = new Uri("http://localhost") }, jar);
    }

    private async Task<(HttpClient Client, CookieContainer Jar)> PairedPhoneAsync(Guid? eventId = null)
    {
        var phone = NewPhone();
        var r = await phone.Client.GetAsync($"/camera/pair/{_cameras.CreatePairingCode(eventId ?? _event.Id)}", TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.Redirect);
        r.Headers.Location!.ToString().Should().Be("/camera");
        return phone;
    }

    [Fact]
    public async Task Pairing_code_signs_the_phone_in_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = _cameras.CreatePairingCode(_event.Id);
        var phone = NewPhone();
        (await phone.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var r = await phone.Client.GetAsync($"/camera/pair/{code}", ct);
        r.Headers.Location!.ToString().Should().Be("/camera");
        var setCookie = string.Join(";", r.Headers.GetValues("Set-Cookie"));
        setCookie.Should().Contain(CameraAccessService.CookieName).And.Contain("httponly").And.Contain("samesite=strict");
        var session = await phone.Client.GetStringAsync("/camera/api/session", ct);
        session.Should().Contain("\"paired\":true").And.Contain("Wedding");

        var again = await NewPhone().Client.GetAsync($"/camera/pair/{code}", ct);
        again.Headers.Location!.ToString().Should().Be("/camera?pair=failed", "pairing codes are single-use");
    }

    [Fact]
    public async Task Pairing_code_expires_after_ten_minutes()
    {
        var code = _cameras.CreatePairingCode(_event.Id);
        _time.Advance(TimeSpan.FromMinutes(11));
        var r = await NewPhone().Client.GetAsync($"/camera/pair/{code}", TestContext.Current.CancellationToken);
        r.Headers.Location!.ToString().Should().Be("/camera?pair=failed");
    }

    [Fact]
    public async Task Guest_link_cookie_is_not_a_camera_cookie()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = NewPhone();
        var access = (await _events.GetActiveAccessAsync(_event.Id, ct: ct))!;
        await phone.Client.GetAsync(new Uri(_events.LinkUrl("http://localhost", _event, access)).AbsolutePath, ct);
        (await phone.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Pairing_a_second_phone_replaces_the_first()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await PairedPhoneAsync();
        var second = await PairedPhoneAsync();
        (await first.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await second.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Disconnect_phone_and_ended_event_lock_the_phone_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        await _cameras.DisconnectAsync(_event.Id, ct);
        (await phone.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var again = await PairedPhoneAsync();
        await _events.SetStateAsync(_event.Id, EventState.Live, "Operator", ct);
        await _events.SetStateAsync(_event.Id, EventState.Ended, "Operator", ct);
        (await again.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var late = await NewPhone().Client.GetAsync($"/camera/pair/{_cameras.CreatePairingCode(_event.Id)}", ct);
        late.Headers.Location!.ToString().Should().Be("/camera?pair=failed", "no streaming into an ended event");
    }

    [Fact]
    public async Task Phone_page_problems_can_be_reported_to_the_pc_log()
    {
        var ct = TestContext.Current.CancellationToken;
        var r = await NewPhone().Client.PostAsync("/camera/api/log", new StringContent("error: x is not defined\nsecond line" + new string('a', 2000)), ct);
        r.StatusCode.Should().Be(HttpStatusCode.NoContent, "accepted, size-limited, one line");
    }

    [Fact]
    public async Task Page_scripts_are_revalidated_so_an_upgrade_takes_effect_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = NewPhone();
        var r = await phone.Client.GetAsync("/assets/camera.js", ct);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Headers.CacheControl!.NoCache.Should().BeTrue();
        var etag = r.Headers.ETag;
        etag.Should().NotBeNull("unchanged files are answered with 304");
        using var again = new HttpRequestMessage(HttpMethod.Get, "/assets/camera.js");
        again.Headers.IfNoneMatch.Add(etag!);
        (await phone.Client.SendAsync(again, ct)).StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task Only_camera_pages_may_use_the_camera()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = NewPhone();
        var cam = await phone.Client.GetAsync("/camera/api/session", ct);
        cam.Headers.GetValues("Permissions-Policy").Single().Should().Contain("camera=(self)").And.Contain("microphone=(self)");
        var guest = await phone.Client.GetAsync("/healthz", ct);
        guest.Headers.GetValues("Permissions-Policy").Single().Should().Contain("camera=()").And.Contain("microphone=()");
        var lookalike = await phone.Client.GetAsync("/cameraroll", ct);
        lookalike.Headers.GetValues("Permissions-Policy").Single().Should().Contain("camera=()");
    }

    private WebSocketClient Ws(CookieContainer? jar, string? origin = "http://localhost")
    {
        var c = Server.CreateWebSocketClient();
        c.ConfigureRequest = r =>
        {
            if (jar is not null) r.Headers.Cookie = jar.GetCookieHeader(new Uri("http://localhost/"));
            if (origin is not null) r.Headers.Origin = origin;
        };
        return c;
    }

    private static Uri IngestUri(string mime = "video/mp4") => new($"ws://localhost/camera/ingest?mime={Uri.EscapeDataString(mime)}");

    [Fact]
    public async Task Ingest_rejects_unpaired_cross_site_and_unknown_formats()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        await FluentActions.Awaiting(() => Ws(null).ConnectAsync(IngestUri(), ct)).Should().ThrowAsync<Exception>("no camera cookie");
        await FluentActions.Awaiting(() => Ws(phone.Jar, "https://evil.example").ConnectAsync(IngestUri(), ct)).Should().ThrowAsync<Exception>("cross-site");
        await FluentActions.Awaiting(() => Ws(phone.Jar).ConnectAsync(IngestUri("text/html"), ct)).Should().ThrowAsync<Exception>("only video/mp4 or video/webm");
        _sink.Begun.Should().BeEmpty();
    }

    [Fact]
    public async Task Ingest_passes_binary_chunks_to_the_pipeline_and_ends_the_stream_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        using var ws = await Ws(phone.Jar).ConnectAsync(IngestUri("video/webm;codecs=vp8,opus"), ct);
        await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, ct);
        await ws.SendAsync(new byte[] { 4, 5 }, WebSocketMessageType.Binary, false, ct); // one chunk in two frames
        await ws.SendAsync(new byte[] { 6 }, WebSocketMessageType.Binary, true, ct);
        await ws.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, ct); // ignored
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
        await WaitForAsync(() => _sink.Ended.Count == 1, ct);
        _sink.Begun.Should().Equal("video/webm;codecs=vp8,opus");
        _sink.Chunks.Select(c => c.Data).Should().BeEquivalentTo(new[] { new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 } }, o => o.WithStrictOrdering());
        _sink.Chunks.Should().OnlyContain(c => c.Gen == _sink.Ended[0]);
    }

    [Fact]
    public async Task Disconnect_phone_closes_the_open_video_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        using var ws = await Ws(phone.Jar).ConnectAsync(IngestUri(), ct);
        await _cameras.DisconnectAsync(_event.Id, ct);
        await WaitForAsync(() => _sink.Ended.Count == 1, ct);
        var buffer = new byte[16];
        var r = await ws.ReceiveAsync(buffer, ct);
        r.MessageType.Should().Be(WebSocketMessageType.Close);
    }

    private HubConnection CameraHub(CookieContainer jar) => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/camera", o =>
        {
            o.HttpMessageHandlerFactory = _ => Server.CreateHandler();
            o.Transports = HttpTransportType.LongPolling;
            o.Headers["Cookie"] = jar.GetCookieHeader(new Uri("http://localhost/"));
        }).Build();

    [Fact]
    public async Task Hub_controls_act_only_on_the_paired_event()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        await using var hub = CameraHub(phone.Jar);
        await hub.StartAsync(ct);
        var snap = await hub.InvokeAsync<CameraSnapshot>("Snapshot", ct);
        snap.Title.Should().Be("Wedding");
        snap.State.Should().Be("scheduled");

        (await hub.InvokeAsync<string?>("GoLive", ct)).Should().BeNull();
        (await hub.InvokeAsync<string?>("SetPaused", true, ct)).Should().BeNull();
        (await hub.InvokeAsync<string?>("End", ct)).Should().BeNull();
        _controller.Calls.Should().Equal($"live:{_event.Id}", $"pause:{_event.Id}:True", $"end:{_event.Id}");
        _controller.Calls.Should().NotContain(c => c.Contains(_other.Id.ToString()));

        (await hub.InvokeAsync<string?>("SendAsHost", "Ceremony starts in 5 minutes", ct)).Should().BeNull();
        var recent = await hub.InvokeAsync<CameraSnapshot>("Snapshot", ct);
        recent.Chat.Should().ContainSingle(m => m.IsHost && m.Author == "Pure Heart Events");
    }

    [Fact]
    public async Task Hub_refuses_unpaired_and_disconnected_phones()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stranger = CameraHub(new CookieContainer());
        await FluentActions.Awaiting(async () =>
        {
            await stranger.StartAsync(ct);
            await stranger.InvokeAsync<string?>("GoLive", ct);
        }).Should().ThrowAsync<Exception>();

        var phone = await PairedPhoneAsync();
        await using var hub = CameraHub(phone.Jar);
        await hub.StartAsync(ct);
        await _cameras.DisconnectAsync(_event.Id, ct);
        // Refused per call (HubException) or, if the disconnect lands while the connection is still being set up,
        // the connection itself is closed (the call is cancelled). Either way nothing reaches the controller.
        await FluentActions.Awaiting(() => hub.InvokeAsync<string?>("GoLive", ct)).Should().ThrowAsync<Exception>();
        _controller.Calls.Should().BeEmpty();
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 50 && !condition(); i++) await Task.Delay(100, ct);
        condition().Should().BeTrue();
    }

    private sealed class FakeSink : IPhoneVideoSink
    {
        private long _gen;
        public List<string> Begun { get; } = [];
        public List<(long Gen, byte[] Data)> Chunks { get; } = [];
        public List<long> Ended { get; } = [];
        public PhoneFeedStatus Status => new(Begun.Count > Ended.Count, Begun.LastOrDefault(), null, null, 0, false);
        public event Action? StatusChanged { add { } remove { } }
        public event Action? FreshStreamRequested { add { } remove { } }
        public Task<long> BeginStreamAsync(string mimeType, CancellationToken ct = default) { lock (this) { Begun.Add(mimeType); return Task.FromResult(++_gen); } }
        public Task WriteAsync(long generation, ReadOnlyMemory<byte> data, CancellationToken ct = default) { lock (this) Chunks.Add((generation, data.ToArray())); return Task.CompletedTask; }
        public void EndStream(long generation) { lock (this) Ended.Add(generation); }
    }

    private sealed class FakeController : IPhoneCameraController
    {
        public List<string> Calls { get; } = [];
        public Task<string?> GoLiveAsync(Guid eventId, CancellationToken ct = default) { Calls.Add($"live:{eventId}"); return Task.FromResult<string?>(null); }
        public Task<string?> SetPausedAsync(Guid eventId, bool paused, CancellationToken ct = default) { Calls.Add($"pause:{eventId}:{paused}"); return Task.FromResult<string?>(null); }
        public Task<string?> EndAsync(Guid eventId, CancellationToken ct = default) { Calls.Add($"end:{eventId}"); return Task.FromResult<string?>(null); }
    }

    private sealed class CookieHandler(CookieContainer jar) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = jar.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var v in values) jar.SetCookies(request.RequestUri!, v);
            }
            return response;
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
