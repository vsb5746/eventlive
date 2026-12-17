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

/// <summary>FR-PHONE-01…06: pairing, camera cookie, WebRTC (WHIP) relay, control hub, revocation (docs/proposals/phone-camera.md).</summary>
public sealed class CameraTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    private readonly FakeRelay _relay = new();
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
            b.Services.AddSingleton<IPhoneRelay>(_relay);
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
        var r = await Pair(phone.Client, _cameras.CreatePairingCode(eventId ?? _event.Id), TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        r.Headers.Location!.ToString().Should().Be("/camera");
        return phone;
    }

    /// <summary>Tapping "Use this phone as the camera" on the pairing page (a same-origin form POST).</summary>
    private static Task<HttpResponseMessage> Pair(HttpClient client, string code, CancellationToken ct, string origin = "http://localhost")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/camera/pair/{code}") { Content = new FormUrlEncodedContent([]) };
        req.Headers.Add("Origin", origin);
        return client.SendAsync(req, ct);
    }

    [Fact]
    public async Task Opening_the_pairing_link_only_shows_a_button_so_link_previews_cant_use_the_code()
    {
        // D-057: Skype's link preview opened a pairing link first and the phone then got "already used".
        var ct = TestContext.Current.CancellationToken;
        var code = _cameras.CreatePairingCode(_event.Id);
        var preview = await NewPhone().Client.GetAsync($"/camera/pair/{code}", ct);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        preview.Headers.CacheControl!.NoStore.Should().BeTrue();
        var html = await preview.Content.ReadAsStringAsync(ct);
        html.Should().Contain("id=\"pair-confirm\"").And.Contain("method=\"post\"").And.NotContain("<script").And.NotContain("style=");
        preview.Headers.Contains("Set-Cookie").Should().BeFalse("a preview is not paired");
        preview.Headers.GetValues("Referrer-Policy").Single().Should().Be("same-origin",
            "under no-referrer browsers send Origin: null with the form, and the same-origin check refuses it");

        var phone = NewPhone();
        (await Pair(phone.Client, code, ct, origin: "https://evil.example")).Headers.Location!.ToString().Should().Be("/camera?pair=failed");
        var r = await Pair(phone.Client, code, ct);
        r.Headers.Location!.ToString().Should().Be("/camera", "the code was still unused after the preview and the cross-site try");
        (await phone.Client.GetStringAsync("/camera/api/session", ct)).Should().Contain("\"paired\":true");
    }

    [Fact]
    public async Task Pairing_code_signs_the_phone_in_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = _cameras.CreatePairingCode(_event.Id);
        var phone = NewPhone();
        (await phone.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var r = await Pair(phone.Client, code, ct);
        r.Headers.Location!.ToString().Should().Be("/camera");
        var setCookie = string.Join(";", r.Headers.GetValues("Set-Cookie"));
        setCookie.Should().Contain(CameraAccessService.CookieName).And.Contain("httponly").And.Contain("samesite=strict");
        var session = await phone.Client.GetStringAsync("/camera/api/session", ct);
        session.Should().Contain("\"paired\":true").And.Contain("Wedding");

        var again = await Pair(NewPhone().Client, code, ct);
        again.Headers.Location!.ToString().Should().Be("/camera?pair=failed", "pairing codes are single-use");
    }

    [Fact]
    public async Task Pairing_code_expires_after_ten_minutes()
    {
        var code = _cameras.CreatePairingCode(_event.Id);
        _time.Advance(TimeSpan.FromMinutes(11));
        var r = await Pair(NewPhone().Client, code, TestContext.Current.CancellationToken);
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
    public async Task Two_phones_stay_paired_and_a_third_replaces_the_oldest()
    {
        // D-121: a main and a backup phone; a third pairing drops the phone paired longest ago.
        var ct = TestContext.Current.CancellationToken;
        var first = await PairedPhoneAsync();
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = await PairedPhoneAsync();
        (await first.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _time.Advance(TimeSpan.FromSeconds(1));
        var third = await PairedPhoneAsync();
        (await first.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await second.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await third.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_phone_pairing_again_replaces_only_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        var main = await PairedPhoneAsync();
        var backup = await PairedPhoneAsync();
        for (var i = 0; i < 3; i++)
            (await Pair(main.Client, _cameras.CreatePairingCode(_event.Id), ct)).StatusCode.Should().Be(HttpStatusCode.SeeOther);
        (await main.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await backup.Client.GetAsync("/camera/api/session", ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the other phone stays paired");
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
        var late = await Pair(NewPhone().Client, _cameras.CreatePairingCode(_event.Id), ct);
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

    private const string Offer = "v=0\r\no=- 1 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n";

    private static HttpRequestMessage Whip(string? origin = "http://localhost", string body = Offer, string type = "application/sdp")
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/camera/whip") { Content = new StringContent(body) };
        r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
        if (origin is not null) r.Headers.Add("Origin", origin);
        return r;
    }

    [Fact]
    public async Task Whip_rejects_unpaired_cross_site_and_non_sdp_requests()
    {
        var ct = TestContext.Current.CancellationToken;
        (await NewPhone().Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "no camera cookie");
        var phone = await PairedPhoneAsync();
        (await phone.Client.SendAsync(Whip("https://evil.example"), ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "cross-site");
        (await phone.Client.SendAsync(Whip(type: "text/plain"), ct)).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await phone.Client.SendAsync(Whip(body: "hello"), ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await phone.Client.SendAsync(Whip(body: "v=0" + new string('a', 64 * 1024)), ct)).StatusCode
            .Should().Be(HttpStatusCode.RequestEntityTooLarge);
        _relay.Offers.Should().BeEmpty();
    }

    [Fact]
    public async Task Whip_relays_the_offer_and_answer_and_only_the_owner_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        var r = await phone.Client.SendAsync(Whip(), ct);
        r.StatusCode.Should().Be(HttpStatusCode.Created);
        r.Content.Headers.ContentType!.MediaType.Should().Be("application/sdp");
        (await r.Content.ReadAsStringAsync(ct)).Should().Be(FakeRelay.Answer);
        r.Headers.Location!.ToString().Should().Be($"/camera/whip/{FakeRelay.Session}");
        _relay.Offers.Should().Equal(Offer);

        var other = await PairedPhoneAsync(_other.Id);
        (await other.Client.DeleteAsync($"/camera/whip/{FakeRelay.Session}", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a phone paired to another event can't end this phone's video");
        (await phone.Client.PatchAsync($"/camera/whip/{FakeRelay.Session}", new StringContent(""), ct)).StatusCode
            .Should().Be(HttpStatusCode.MethodNotAllowed, "no trickle ICE");
        (await phone.Client.DeleteAsync($"/camera/whip/{FakeRelay.Session}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _relay.Ended.Should().Equal(FakeRelay.Session);
    }

    [Fact]
    public async Task A_backup_phone_publishes_beside_the_main_one_and_ends_only_its_own_session()
    {
        // D-121: "?role=backup" goes to the backup path; anything else is the main camera.
        var ct = TestContext.Current.CancellationToken;
        var main = await PairedPhoneAsync();
        var backup = await PairedPhoneAsync();
        (await main.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var b = Whip();
        b.RequestUri = new Uri("/camera/whip?role=backup", UriKind.Relative);
        var r = await backup.Client.SendAsync(b, ct);
        r.StatusCode.Should().Be(HttpStatusCode.Created);
        r.Headers.Location!.ToString().Should().Be($"/camera/whip/{FakeRelay.BackupSession}");
        var odd = Whip();
        odd.RequestUri = new Uri("/camera/whip?role=director", UriKind.Relative);
        (await main.Client.SendAsync(odd, ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        _relay.Roles.Should().Equal(CameraRole.Main, CameraRole.Backup, CameraRole.Main);

        (await backup.Client.DeleteAsync($"/camera/whip/{FakeRelay.BackupSession}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _relay.Ended.Should().Equal(FakeRelay.BackupSession);
        _relay.EndedRoles.Should().Equal(CameraRole.Backup);
        (await main.Client.DeleteAsync($"/camera/whip/{FakeRelay.Session}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _relay.EndedRoles.Should().Equal(CameraRole.Backup, CameraRole.Main);
    }

    [Fact]
    public async Task D133_a_second_phone_left_on_main_does_not_knock_the_first_one_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await PairedPhoneAsync();
        var second = await PairedPhoneAsync();
        (await first.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        _relay.MainDataAt = _time.GetUtcNow(); // the first phone's video is arriving

        var r = await second.Client.SendAsync(Whip(), ct);
        r.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await r.Content.ReadAsStringAsync(ct)).Should().Be(CameraEndpoints.RoleTakenMain);
        _relay.Offers.Should().HaveCount(1, "the second phone's offer never reaches the relay");

        // The first phone itself reconnecting (network change) still replaces its own session.
        (await first.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Created);

        // Once the first phone sends nothing (gone, flat battery), the second takes over (FR-EVT-10).
        _time.Advance(TimeSpan.FromMinutes(1));
        (await second.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        _relay.Roles.Should().Equal(CameraRole.Main, CameraRole.Main, CameraRole.Main);

        // And now the first one is the one told to wait while the second sends.
        _relay.MainDataAt = _time.GetUtcNow();
        (await first.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Relay_errors_reach_the_phone_as_a_message()
    {
        var ct = TestContext.Current.CancellationToken;
        _relay.Unavailable = "The phone camera relay (MediaMTX) is missing. Reinstall EventStudio.";
        var phone = await PairedPhoneAsync();
        var r = await phone.Client.SendAsync(Whip(), ct);
        r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await r.Content.ReadAsStringAsync(ct)).Should().Contain("Reinstall EventStudio");
    }

    [Fact]
    public async Task Disconnect_phone_stops_its_video_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        (await phone.Client.SendAsync(Whip(), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        await _cameras.DisconnectAsync(_other.Id, ct);
        _relay.Disconnects.Should().Be(0, "another event's phone was disconnected");
        await _cameras.DisconnectAsync(_event.Id, ct);
        await WaitForAsync(() => _relay.Disconnects == 1, ct);
    }

    private HubConnection CameraHub(CookieContainer jar) => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/camera", o =>
        {
            o.HttpMessageHandlerFactory = _ => Server.CreateHandler();
            o.Transports = HttpTransportType.LongPolling;
            o.Headers["Cookie"] = jar.GetCookieHeader(new Uri("http://localhost/"));
        }).Build();

    [Fact]
    public async Task Health_light_is_for_the_paired_event()
    {
        // D-086: before the phone sends anything, the light is red; the answer is for this phone's event only.
        var ct = TestContext.Current.CancellationToken;
        var phone = await PairedPhoneAsync();
        await using var hub = CameraHub(phone.Jar);
        await hub.StartAsync(ct);
        var light = await hub.InvokeAsync<EventStudio.Core.Media.HealthLight>("Health", ct);
        light.Level.Should().Be("red");
        light.Text.Should().Be("No video reaching the PC yet");

        await _cameras.DisconnectAsync(_event.Id, ct);
        (await hub.InvokeAsync<EventStudio.Core.Media.HealthLight?>("Health", ct)).Should().BeNull("no light, and no error, once access is gone");
    }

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

    private sealed class FakeRelay : IPhoneRelay
    {
        public const string Answer = "v=0\r\no=- 3 4 IN IP4 127.0.0.1\r\n";
        public const string Session = "8d1d4f4e-6c2f-4f45-9d56-6f0e1f6b2a10";
        public const string BackupSession = "1b0c7a4e-2f3d-4c55-8e66-0a1b2c3d4e5f";
        public List<string> Offers { get; } = [];
        public List<CameraRole> Roles { get; } = [];
        public List<string> Ended { get; } = [];
        public List<CameraRole> EndedRoles { get; } = [];
        public int Disconnects;
        public string? Unavailable { get; set; }
        public PhoneFeedStatus Status => new(Offers.Count > Ended.Count, "H264 + Opus", null, null, 0, false);
        public string? UnavailableReason => Unavailable;
        public event Action? StatusChanged { add { } remove { } }
        public event Action<CameraRole>? CameraRestartRequested { add { } remove { } }
        public PhoneLimits? Limits => new(1280, 720, 2500);
        public event Action? LimitsChanged { add { } remove { } }
        public void SetLimits(PhoneLimits? limits) { }
        /// <summary>When the main phone last sent video (null: none), for D-133.</summary>
        public DateTimeOffset? MainDataAt { get; set; }
        public PhoneFeeds Feeds => new(MainDataAt is { } t ? new PhoneFeedStatus(true, "H264 + Opus", t, t, 1000, true) : Status, PhoneFeedStatus.None, CameraRole.Main);
        public string ReadUrl => "srt://127.0.0.1:1";
        public Task<WhipResult> PublishAsync(string offerSdp, string? userAgent, CameraRole role, CancellationToken ct = default)
        {
            if (Unavailable is { } why) return Task.FromResult(new WhipResult(503, null, null, why));
            lock (this) { Offers.Add(offerSdp); Roles.Add(role); }
            return Task.FromResult(new WhipResult(201, Answer, role == CameraRole.Backup ? BackupSession : Session, null));
        }
        public Task EndPublishAsync(string sessionId, CameraRole role, CancellationToken ct = default) { lock (this) { Ended.Add(sessionId); EndedRoles.Add(role); } return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken ct = default) { Interlocked.Increment(ref Disconnects); return Task.CompletedTask; }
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
        // The server dates its cookies with the fake clock, but CookieContainer drops them by the real one: keep them
        // as session cookies here. The server still checks the expiry inside the ticket against the fake clock.
        private static string WithoutExpiry(string setCookie) =>
            System.Text.RegularExpressions.Regex.Replace(setCookie, @";\s*expires=[^;]*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = jar.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var v in values) jar.SetCookies(request.RequestUri!, WithoutExpiry(v));
            }
            return response;
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
