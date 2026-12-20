using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Phone;
using EventStudio.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>
/// D-090/D-092: the control page's routes on the PC (control key, HTTPS only): status, events, guest PIN, camera links.
/// The PC's own host page is gone.
/// </summary>
public sealed class ControlPageTests : IAsyncLifetime
{
    private const string Site = "https://localhost";
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    private readonly string _key = new('k', 64);
    private string? _controlKey;
    private EventService _events = null!;
    private WebApplication _app = null!;
    private LiveEvent _event = null!;
    private readonly PhoneOnOff _relay = new();
    private readonly FakeUpdater _updater = new();
    private AppPaths _paths = null!;

    public async ValueTask InitializeAsync()
    {
        _controlKey = _key;
        _paths = new AppPaths(Directory.CreateTempSubdirectory("es-control").FullName);
        Directory.CreateDirectory(_paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(_paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, _paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(_paths.SecretsFile), _paths, _time, NullLogger<EventService>.Instance);
        _event = await _events.CreateAsync(new LiveEvent { Title = "Wedding", StartsAtUtc = new DateTime(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc) }, "4321");
        _app = GuestWebHost.Build(new WebServerOptions
        {
            HttpPort = 0, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"), BusinessName = "Pure Heart Events",
            ControlKey = () => _controlKey,
        }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(_paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton<IPhoneCameraController>(NullPhoneCameraController.Instance);
            b.Services.AddSingleton<EventStudio.Core.Phone.IPhoneRelay>(_relay);
            b.Services.AddSingleton<EventStudio.Core.Updates.IAppUpdater>(_updater);
        });
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Client(string site = Site, CookieContainer? jar = null) =>
        new(new CookieHandler(jar ?? new CookieContainer()) { InnerHandler = _app.GetTestServer().CreateHandler() }) { BaseAddress = new Uri(site) };

    private async Task<HttpResponseMessage> Control(HttpMethod method, string path, object? body = null, string? key = "", string site = Site,
        string? home = "https://control.example.com")
    {
        var req = new HttpRequestMessage(method, path);
        if (body is not null) req.Content = JsonContent.Create(body);
        var k = key == "" ? _key : key;
        if (k is not null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", k);
        if (home is not null) req.Headers.Add("X-Control-Home", home);
        return await Client(site).SendAsync(req, Ct);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement;

    [Fact]
    public async Task Control_routes_need_the_control_key_over_https_and_are_off_without_one()
    {
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/control/status"), (HttpMethod.Get, "/control/events"),
                     (HttpMethod.Post, $"/control/events/{_event.Id}/camera-link") })
        {
            (await Control(method, path, key: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await Control(method, path, key: new string('x', 64))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await Control(method, path, site: "http://localhost")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        var ok = await Json(await Control(HttpMethod.Get, "/control/status"));
        ok.GetProperty("studio").GetString().Should().Be("ready");
        ok.GetProperty("onAir").ValueKind.Should().Be(JsonValueKind.Null);
        ok.GetProperty("upcoming").GetInt32().Should().Be(1);
        ok.GetProperty("nextStartsAt").ValueKind.Should().Be(JsonValueKind.Null, "D-103: the only event's planned time is over");
        var soon = DateTime.UtcNow.AddHours(1);
        soon = new DateTime(soon.Ticks - soon.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        await _events.CreateAsync(new LiveEvent { Title = "Party", StartsAtUtc = soon }, null, Ct);
        (await Json(await Control(HttpMethod.Get, "/control/status"))).GetProperty("nextStartsAt").GetDateTime().ToUniversalTime()
            .Should().Be(soon, "the control Worker keeps the PC on before it (auto-off)");
        ok.GetProperty("cameraConnected").GetBoolean().Should().BeFalse();
        _relay.Connected = true;
        (await Json(await Control(HttpMethod.Get, "/control/status"))).GetProperty("cameraConnected").GetBoolean()
            .Should().BeTrue("D-105: a camera test keeps the PC on");

        _controlKey = null; // no control address in Settings
        (await Control(HttpMethod.Get, "/control/status")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Update_now_reports_the_update_and_refuses_with_why()
    {
        var update = (await Json(await Control(HttpMethod.Get, "/control/status"))).GetProperty("update");
        update.GetProperty("current").GetString().Should().Be("0.22.0");
        update.GetProperty("latest").GetString().Should().Be("0.23.0");
        update.GetProperty("state").GetString().Should().Be("available");

        _updater.Answer = new(false, "An event is live. Update after it ends.");
        var refused = await Control(HttpMethod.Post, "/control/update");
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Json(refused)).GetProperty("error").GetString().Should().Contain("live");

        _updater.Answer = new(true, "Installing EventStudio 0.23.0.");
        var ok = await Control(HttpMethod.Post, "/control/update");
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(ok)).GetProperty("started").GetBoolean().Should().BeTrue();
        _updater.Calls.Should().Be(2);

        (await Control(HttpMethod.Post, "/control/update", key: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _updater.Calls.Should().Be(2, "SEC-01: only with the control key");
    }

    [Fact]
    public async Task The_old_host_page_is_gone()
    {
        foreach (var path in new[] { "/host", "/host/api/events", "/host/login/abc" })
            (await Client().GetAsync(path, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Lists_and_creates_events_with_guest_link_and_pin()
    {
        var list = await Json(await Control(HttpMethod.Get, "/control/events"));
        var first = list.GetProperty("events")[0];
        first.GetProperty("title").GetString().Should().Be("Wedding");
        first.GetProperty("pin").GetString().Should().Be("4321");
        first.GetProperty("guestUrl").GetString().Should().StartWith("https://localhost/e/");

        var created = await Control(HttpMethod.Post, "/control/events",
            new { title = "Asha's 1st birthday", type = "Birthday", startsAt = "2026-12-07T05:00:00Z", durationMin = 120, pin = "2468" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var e = await Json(created);
        e.GetProperty("type").GetString().Should().Be("Birthday");
        e.GetProperty("pin").GetString().Should().Be("2468");
        e.GetProperty("durationMin").GetInt32().Should().Be(120);

        (await Control(HttpMethod.Post, "/control/events", new { title = "", type = "Other" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Control(HttpMethod.Post, "/control/events", new { title = "x", pin = "12" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(await Control(HttpMethod.Get, "/control/events"))).GetProperty("events").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Changes_and_removes_the_guest_pin()
    {
        var r = await Control(HttpMethod.Post, $"/control/events/{_event.Id}/pin", new { pin = "98765" });
        (await Json(r)).GetProperty("pin").GetString().Should().Be("98765");
        (await Control(HttpMethod.Post, $"/control/events/{_event.Id}/pin", new { pin = "12" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(await Control(HttpMethod.Post, $"/control/events/{_event.Id}/pin", new { pin = (string?)null })))
            .GetProperty("pin").ValueKind.Should().Be(JsonValueKind.Null);
        (await _events.GetActiveAccessAsync(_event.Id, AccessKind.View, Ct))!.PinHash.Should().BeNull();
        (await Control(HttpMethod.Post, $"/control/events/{Guid.NewGuid()}/pin", new { pin = "1234" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Camera_link_pairs_one_device_once_and_its_page_links_back_to_the_control_page()
    {
        var link = await Json(await Control(HttpMethod.Post, $"/control/events/{_event.Id}/camera-link"));
        var url = link.GetProperty("url").GetString()!;
        url.Should().StartWith("https://localhost/camera/pair/");
        link.GetProperty("qr").GetString().Should().StartWith("data:image/png;base64,");

        var jar = new CookieContainer();
        var phone = Client(jar: jar);
        var pair = new HttpRequestMessage(HttpMethod.Post, new Uri(url).AbsolutePath) { Content = new FormUrlEncodedContent([]) };
        pair.Headers.Add("Origin", Site);
        (await phone.SendAsync(pair, Ct)).Headers.Location!.ToString().Should().Be("/camera");
        var session = await Json(await phone.GetAsync("/camera/api/session", Ct));
        session.GetProperty("home").GetString().Should().Be("https://control.example.com");

        var again = new HttpRequestMessage(HttpMethod.Post, new Uri(url).AbsolutePath) { Content = new FormUrlEncodedContent([]) };
        again.Headers.Add("Origin", Site);
        (await Client().SendAsync(again, Ct)).Headers.Location!.ToString().Should().Be("/camera?pair=failed");
    }

    [Fact]
    public async Task Only_a_plain_https_address_is_kept_as_the_control_page()
    {
        var home = _app.Services.GetRequiredService<EventStudio.Web.Host.ControlHome>();
        foreach (var bad in new[] { "http://control.example.com", "javascript:alert(1)", "https://x.example.com/path", "https://x.example.com/?a=1" })
        {
            await Control(HttpMethod.Get, "/control/status", home: bad);
            home.Url.Should().BeNull(bad);
        }
        await Control(HttpMethod.Get, "/control/status", key: new string('x', 64), home: "https://evil.example.com");
        home.Url.Should().BeNull();
        await Control(HttpMethod.Get, "/control/status", home: "https://control.example.com");
        home.Url.Should().Be("https://control.example.com");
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
                foreach (var v in values) jar.SetCookies(request.RequestUri!, WithoutExpiry(v));
            return response;
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }

    /// <summary>D-139: an updater that answers what the test says.</summary>
    private sealed class FakeUpdater : EventStudio.Core.Updates.IAppUpdater
    {
        public EventStudio.Core.Updates.UpdateStartResult Answer { get; set; } = new(false, "");
        public int Calls { get; private set; }
        public EventStudio.Core.Updates.UpdateStatus Status { get; } =
            new(EventStudio.Core.Updates.UpdateState.Available, "0.22.0", "0.23.0", "EventStudio 0.23.0 is available.", null);
        public Task<EventStudio.Core.Updates.UpdateStatus> CheckAsync(CancellationToken ct = default) => Task.FromResult(Status);
        public Task<EventStudio.Core.Updates.UpdateStartResult> UpdateNowAsync(CancellationToken ct = default) { Calls++; return Task.FromResult(Answer); }
    }

    /// <summary>A phone relay that is only connected or not (D-105).</summary>
    private sealed class PhoneOnOff : EventStudio.Core.Phone.IPhoneRelay
    {
        public bool Connected { get; set; }
        public EventStudio.Core.Phone.PhoneFeedStatus Status => new(Connected, "H264", null, null, 0, false);
        public string? UnavailableReason => null;
        public EventStudio.Core.Phone.PhoneLimits? Limits => null;
        public event Action? StatusChanged { add { } remove { } }
        public event Action<EventStudio.Core.Phone.CameraRole>? CameraRestartRequested { add { } remove { } }
        public event Action? LimitsChanged { add { } remove { } }
        public void SetLimits(EventStudio.Core.Phone.PhoneLimits? limits) { }
        public EventStudio.Core.Phone.PhoneFeeds Feeds => new(Status, EventStudio.Core.Phone.PhoneFeedStatus.None, EventStudio.Core.Phone.CameraRole.Main);
        public string ReadUrl => "srt://127.0.0.1:1";
        public Task<EventStudio.Core.Phone.WhipResult> PublishAsync(string offerSdp, string? userAgent, EventStudio.Core.Phone.CameraRole role, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task EndPublishAsync(string sessionId, EventStudio.Core.Phone.CameraRole role, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
