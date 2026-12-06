using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Phone;
using EventStudio.Data;
using EventStudio.Web.Camera;
using EventStudio.Web.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>D-062: host page — one-time sign-in link from the PC, events, pair this same phone as the camera.</summary>
public sealed class HostPageTests : IAsyncLifetime
{
    private const string Site = "https://localhost";
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    private EventService _events = null!;
    private WebApplication _app = null!;
    private LiveEvent _event = null!;
    private HostAccessService _hosts = null!;
    private AppPaths _paths = null!;
    private string? _controlKey = new('k', 64);

    public async ValueTask InitializeAsync()
    {
        _paths = new AppPaths(Directory.CreateTempSubdirectory("es-host").FullName);
        Directory.CreateDirectory(_paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(_paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, _paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(_paths.SecretsFile), _paths, _time, NullLogger<EventService>.Instance);
        _event = await _events.CreateAsync(new LiveEvent { Title = "Wedding", StartsAtUtc = new DateTime(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc) }, "4321");
        await StartAsync();
    }

    private async Task StartAsync()
    {
        _app = GuestWebHost.Build(new WebServerOptions { HttpPort = 0, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"), BusinessName = "Pure Heart Events", ControlKey = () => _controlKey }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(_paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton<IPhoneCameraController>(NullPhoneCameraController.Instance);
        });
        await _app.StartAsync();
        _hosts = _app.Services.GetRequiredService<HostAccessService>();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (HttpClient Client, CookieContainer Jar) NewPhone(string site = Site)
    {
        var jar = new CookieContainer();
        return (new HttpClient(new CookieHandler(jar) { InnerHandler = _app.GetTestServer().CreateHandler() }) { BaseAddress = new Uri(site) }, jar);
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string path, object? body = null, string origin = Site)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = body is null ? new FormUrlEncodedContent([]) : JsonContent.Create(body),
        };
        req.Headers.Add("Origin", origin);
        return client.SendAsync(req, Ct);
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var (client, jar) = NewPhone();
        _jars[client] = jar;
        var r = await Post(client, $"/host/login/{_hosts.CreateLoginCode()}");
        r.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        r.Headers.Location!.ToString().Should().Be("/host");
        return client;
    }

    [Fact]
    public async Task Opening_the_login_link_only_shows_a_button_so_link_previews_cant_use_it()
    {
        var code = _hosts.CreateLoginCode();
        var (client, _) = NewPhone();
        var page = await client.GetAsync($"/host/login/{code}", Ct);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await page.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("id=\"host-confirm\"").And.Contain($"action=\"/host/login/{code}\"").And.NotContain("<script");
        page.Headers.GetValues("Referrer-Policy").Should().Equal("same-origin");

        (await Post(client, $"/host/login/{code}")).Headers.Location!.ToString().Should().Be("/host");
        (await client.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Login_code_works_once_only_same_site_and_only_over_https()
    {
        var code = _hosts.CreateLoginCode();
        var (attacker, _) = NewPhone();
        (await Post(attacker, $"/host/login/{code}", origin: "https://evil.example")).Headers.Location!.ToString().Should().Be("/host?login=failed");

        var (plain, _) = NewPhone("http://localhost");
        var code2 = _hosts.CreateLoginCode();
        (await Post(plain, $"/host/login/{code2}", origin: "http://localhost")).Headers.Location!.ToString().Should().Be("/host?login=failed");

        var (phone, _) = NewPhone();
        (await Post(phone, $"/host/login/{code}")).Headers.Location!.ToString().Should().Be("/host");
        var (second, _) = NewPhone();
        (await Post(second, $"/host/login/{code}")).Headers.Location!.ToString().Should().Be("/host?login=failed");
        (await second.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_code_expires_after_ten_minutes_and_the_sign_in_after_thirty_days()
    {
        var code = _hosts.CreateLoginCode();
        _time.Advance(TimeSpan.FromMinutes(11));
        var (late, _) = NewPhone();
        (await Post(late, $"/host/login/{code}")).Headers.Location!.ToString().Should().Be("/host?login=failed");

        var host = await SignedInAsync();
        _time.Advance(TimeSpan.FromDays(29));
        (await host.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _time.Advance(TimeSpan.FromDays(2));
        (await host.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Api_needs_the_host_cookie_and_a_camera_cookie_is_not_one()
    {
        var (phone, _) = NewPhone();
        foreach (var path in new[] { "/host/api/session", "/host/api/events" })
            (await phone.GetAsync(path, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Post(phone, "/host/api/events", new { title = "Sneaky" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Post(phone, $"/host/api/events/{_event.Id}/camera")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var cameras = _app.Services.GetRequiredService<CameraAccessService>();
        (await Post(phone, $"/camera/pair/{cameras.CreatePairingCode(_event.Id)}")).Headers.Location!.ToString().Should().Be("/camera");
        (await phone.GetAsync("/host/api/events", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _events.ListAsync(ct: Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task Host_creates_an_event_and_gets_its_guest_link_and_pin()
    {
        var host = await SignedInAsync();
        var created = await Post(host, "/host/api/events", new { title = "Asha's birthday", type = "Birthday", startsAt = "2026-12-05T08:00:00Z", durationMin = 120, pin = "2468" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var e = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        e.GetProperty("title").GetString().Should().Be("Asha's birthday");
        e.GetProperty("guestUrl").GetString().Should().StartWith($"{Site}/e/asha");
        e.GetProperty("pin").GetString().Should().Be("2468");

        var stored = await _events.GetAsync(e.GetProperty("id").GetGuid(), Ct);
        stored!.Type.Should().Be(EventType.Birthday);
        stored.DurationMin.Should().Be(120);
        stored.StartsAtUtc.Should().Be(new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));

        var list = await host.GetFromJsonAsync<JsonElement>("/host/api/events", Ct);
        list.GetProperty("events").EnumerateArray().Select(x => x.GetProperty("title").GetString()).Should().Equal("Asha's birthday", "Wedding");
        list.GetProperty("events")[1].GetProperty("pin").GetString().Should().Be("4321");
    }

    [Fact]
    public async Task Bad_input_and_cross_site_posts_are_refused()
    {
        var host = await SignedInAsync();
        var noTitle = await Post(host, "/host/api/events", new { title = " " });
        noTitle.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noTitle.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString().Should().Contain("title");
        (await Post(host, "/host/api/events", new { title = "X", pin = "12" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Post(host, "/host/api/events", new { title = "X" }, origin: "https://evil.example")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _events.ListAsync(ct: Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task Use_this_phone_as_the_camera_pairs_the_same_browser()
    {
        var host = await SignedInAsync();
        var r = await Post(host, $"/host/api/events/{_event.Id}/camera");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString().Should().Be("/camera");

        var session = await host.GetFromJsonAsync<JsonElement>("/camera/api/session", Ct);
        session.GetProperty("paired").GetBoolean().Should().BeTrue();
        session.GetProperty("title").GetString().Should().Be("Wedding");
        session.GetProperty("host").GetBoolean().Should().BeTrue(); // the camera page links back to the host page

        (await Post(host, $"/host/api/events/{Guid.NewGuid()}/camera")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Post(host, $"/host/api/events/{_event.Id}/camera", origin: "https://evil.example")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Sign_out_all_devices_survives_a_restart_and_sign_out_ends_this_device()
    {
        var a = await SignedInAsync();
        var b = await SignedInAsync();
        var pending = _hosts.CreateLoginCode();
        _hosts.SignOutAll();
        (await a.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await b.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var (late, _) = NewPhone();
        (await Post(late, $"/host/login/{pending}")).Headers.Location!.ToString().Should().Be("/host?login=failed");

        var c = await SignedInAsync();
        await _app.DisposeAsync();
        await StartAsync(); // new web host, same data folder: the sign-out generation is kept
        var d = new HttpClient(new CookieHandler(GetJar(c)) { InnerHandler = _app.GetTestServer().CreateHandler() }) { BaseAddress = new Uri(Site) };
        (await d.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Post(d, "/host/api/signout")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await d.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Host_page_and_assets_are_served_without_inline_code()
    {
        var (phone, _) = NewPhone();
        var page = await phone.GetAsync("/host", Ct);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Headers.CacheControl!.NoStore.Should().BeTrue();
        var html = await page.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("<script src=\"/assets/host.js\"></script>").And.NotContain("style=").And.NotContain("onclick");
        (await phone.GetAsync("/assets/host.js", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await phone.GetAsync("/assets/host.css", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private readonly Dictionary<HttpClient, CookieContainer> _jars = [];
    private CookieContainer GetJar(HttpClient c) => _jars[c];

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

    // ---- D-090: control page routes and the new host page actions ----

    private async Task<HttpResponseMessage> Control(HttpMethod method, string path, string? key, string site = Site)
    {
        var (client, _) = NewPhone(site);
        var req = new HttpRequestMessage(method, path);
        if (key is not null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return await client.SendAsync(req, Ct);
    }

    [Fact]
    public async Task Control_routes_need_the_control_key_over_https_and_are_off_without_one()
    {
        (await Control(HttpMethod.Get, "/control/status", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Control(HttpMethod.Get, "/control/status", new string('x', 64))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Control(HttpMethod.Get, "/control/status", _controlKey, "http://localhost")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Control(HttpMethod.Post, "/control/host-link", "wrong")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var ok = await Control(HttpMethod.Get, "/control/status", _controlKey);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync(Ct)).RootElement;
        json.GetProperty("studio").GetString().Should().Be("ready");
        json.GetProperty("onAir").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("upcoming").GetInt32().Should().Be(1);

        _controlKey = null; // no control page address in Settings
        (await Control(HttpMethod.Get, "/control/status", new string('k', 64))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Control_host_link_signs_a_phone_in_once()
    {
        var r = await Control(HttpMethod.Post, "/control/host-link", _controlKey);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var url = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("url").GetString()!;
        url.Should().StartWith("https://localhost/host/login/");
        var path = new Uri(url).AbsolutePath;
        var (phone, _) = NewPhone();
        (await Post(phone, path)).Headers.Location!.ToString().Should().Be("/host");
        (await phone.GetAsync("/host/api/session", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var (second, _) = NewPhone();
        (await Post(second, path)).Headers.Location!.ToString().Should().Be("/host?login=failed");
    }

    [Fact]
    public async Task Host_makes_a_camera_link_for_another_device_that_pairs_once()
    {
        var host = await SignedInAsync();
        var r = await Post(host, $"/host/api/events/{_event.Id}/camera-link");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement;
        var url = json.GetProperty("url").GetString()!;
        url.Should().StartWith("https://localhost/camera/pair/");
        json.GetProperty("qr").GetString().Should().StartWith("data:image/png;base64,");

        var (tablet, _) = NewPhone();
        (await Post(tablet, new Uri(url).AbsolutePath)).Headers.Location!.ToString().Should().Be("/camera");
        var (other, _) = NewPhone();
        (await Post(other, new Uri(url).AbsolutePath)).Headers.Location!.ToString().Should().Be("/camera?pair=failed");

        var (stranger, _) = NewPhone();
        (await Post(stranger, $"/host/api/events/{_event.Id}/camera-link")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Host_changes_and_removes_the_guest_pin()
    {
        var host = await SignedInAsync();
        var r = await Post(host, $"/host/api/events/{_event.Id}/pin", new { pin = "98765" });
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("pin").GetString().Should().Be("98765");

        (await Post(host, $"/host/api/events/{_event.Id}/pin", new { pin = "12" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Post(host, $"/host/api/events/{_event.Id}/pin", new { pin = "98765" }, origin: "https://evil.example")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var removed = await Post(host, $"/host/api/events/{_event.Id}/pin", new { pin = (string?)null });
        JsonDocument.Parse(await removed.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("pin").ValueKind.Should().Be(JsonValueKind.Null);
        (await _events.GetActiveAccessAsync(_event.Id, AccessKind.View, Ct))!.PinHash.Should().BeNull();
    }
}
