using System.Net;
using System.Net.Http.Json;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Data;
using EventStudio.Web.Guest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>End-to-end guest flow against a real SQLite DB and the real web host (AT-M1 #1–#3).</summary>
public sealed class GuestFlowTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    private AppPaths _paths = null!;
    private EventService _events = null!;
    private WebApplication _app = null!;
    private LiveEvent _event = null!;
    private string _link = null!;
    private readonly FakeCloud _cloud = new();

    public async ValueTask InitializeAsync()
    {
        _paths = new AppPaths(Directory.CreateTempSubdirectory("es-web").FullName);
        Directory.CreateDirectory(_paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(_paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, _paths.DatabaseFile, NullLogger.Instance);
        _events = new EventService(factory, new SecretStore(_paths.SecretsFile), _paths, _time, NullLogger<EventService>.Instance);

        _event = await _events.CreateAsync(new LiveEvent
        {
            Title = "Nana's 90th",
            StartsAtUtc = new DateTime(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc),
            HostMessage = "<b>Welcome</b> family!",
        });
        var access = (await _events.GetActiveAccessAsync(_event.Id))!;
        _link = new Uri(_events.LinkUrl("http://localhost", _event, access)).AbsolutePath;

        var live = Directory.CreateDirectory(_paths.EventLiveDir(_event.Id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(live, "index.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(live, "seg_00000.ts"), new byte[1000]);

        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _app = GuestWebHost.Build(new WebServerOptions { HttpPort = 0, WebRoot = webRoot, BusinessName = "Sparkle Events" }, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(_events);
            b.Services.AddSingleton(_paths);
            b.Services.AddSingleton<TimeProvider>(_time);
            b.Services.AddSingleton<EventStudio.Core.Media.ICloudMedia>(_cloud);
        });
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A browser-like client: keeps cookies, does not follow redirects.</summary>
    private HttpClient NewGuest() =>
        new(new CookieHandler { InnerHandler = _app.GetTestServer().CreateHandler() }) { BaseAddress = new Uri("http://localhost") };

    private async Task<HttpClient> SignedInGuestAsync()
    {
        var c = NewGuest();
        var r = await c.GetAsync(_link);
        r.StatusCode.Should().Be(HttpStatusCode.Redirect);
        return c;
    }

    private string Media(string file) => $"/media/{_event.Id:N}/live/{file}";

    [Fact]
    public async Task Link_sets_cookie_and_redirects_to_clean_url()
    {
        var c = NewGuest();
        var r = await c.GetAsync(_link);
        r.StatusCode.Should().Be(HttpStatusCode.Redirect);
        r.Headers.Location!.ToString().Should().Be("/e/nana-s-90th");
        var cookie = r.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("es_", StringComparison.Ordinal));
        r.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith($"esv_{_event.Id:N}=", StringComparison.Ordinal), "viewer id for chat (FR-WEB-05)");
        cookie.Should().StartWith($"es_{_event.Id:N}=").And.Contain("httponly").And.Contain("samesite=lax");

        var page = await c.GetAsync("/e/nana-s-90th");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain("guest.js");
    }

    [Theory]
    [InlineData("/e/nana-s-90th")]                               // slug without token (AT-M1 #1)
    [InlineData("/e/nana-s-90th-AAAAAAAAAAAAAAAAAAAAAA")]        // wrong token (AT-M1 #2)
    [InlineData("/e/nana-s-90th/info")]
    [InlineData("/")]
    public async Task Without_valid_link_everything_is_404(string url)
    {
        var r = await NewGuest().GetAsync(url);
        r.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Media_requires_the_cookie()
    {
        // AT-M1 #2: test media URLs directly.
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        (await NewGuest().GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await NewGuest().GetAsync(Media("seg_00000.ts"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var c = await SignedInGuestAsync();
        var pl = await c.GetAsync(Media("index.m3u8"));
        pl.StatusCode.Should().Be(HttpStatusCode.OK);
        pl.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.apple.mpegurl");
        pl.Headers.CacheControl!.NoStore.Should().BeTrue();
        var seg = await c.GetAsync(Media("seg_00000.ts"));
        seg.Content.Headers.ContentType!.MediaType.Should().Be("video/mp2t");
        seg.Headers.CacheControl!.ToString().Should().Contain("immutable");
    }

    [Fact]
    public async Task The_playlist_is_closed_as_soon_as_it_is_read()
    {
        // D-069: Windows refuses FFmpeg's rename over the playlist while it is open; serving it must not keep it open.
        var dir = Directory.CreateTempSubdirectory().FullName;
        var playlist = Path.Combine(dir, "index.m3u8");
        File.WriteAllText(playlist, "#EXTM3U\nold\n");
        File.WriteAllText(playlist + ".tmp", "#EXTM3U\nnew\n");
        var read = await EventStudio.Core.SharedFile.ReadAllBytesAsync(playlist, TestContext.Current.CancellationToken);
        System.Text.Encoding.UTF8.GetString(read!).Should().Contain("old");
        File.Move(playlist + ".tmp", playlist, overwrite: true);
        File.ReadAllText(playlist).Should().Contain("new");
        (await EventStudio.Core.SharedFile.ReadAllBytesAsync(Path.Combine(dir, "gone.m3u8"), TestContext.Current.CancellationToken)).Should().BeNull();
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task Guests_watching_from_this_PC_get_the_newest_five_minutes_while_live_and_everything_for_the_replay()
    {
        // D-072: the PC's own playlist lists the whole event; while live guests get the same window as from the cloud.
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        var path = Path.Combine(_paths.EventLiveDir(_event.Id), "index.m3u8");
        var full = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n" +
            string.Concat(Enumerable.Range(0, 400).Select(n => $"#EXTINF:2.000000,\nseg_{n:00000}.ts\n"));
        await File.WriteAllTextAsync(path, full, TestContext.Current.CancellationToken);

        var live = await c.GetStringAsync(Media("index.m3u8"), TestContext.Current.CancellationToken);
        live.Split('\n').Count(l => l.StartsWith("seg_", StringComparison.Ordinal)).Should().Be(EventStudio.Core.Media.LivePlaylist.LiveWindowSegments);
        live.Should().Contain("#EXT-X-MEDIA-SEQUENCE:250").And.Contain("seg_00399.ts").And.NotContain("seg_00249.ts");

        await File.AppendAllTextAsync(path, "#EXT-X-ENDLIST\n", TestContext.Current.CancellationToken); // End → replay
        var replay = await c.GetStringAsync(Media("index.m3u8"), TestContext.Current.CancellationToken);
        replay.Should().Contain("seg_00000.ts").And.Contain("#EXT-X-ENDLIST");
    }

    [Fact]
    public async Task Scripts_are_compressed_but_json_is_not()
    {
        // D-072: compression on (also over HTTPS), but never for JSON, which can hold links and PINs (BREACH).
        var c = await SignedInGuestAsync();
        using var js = new HttpRequestMessage(HttpMethod.Get, "/vendor/hls.js/hls.light.min.js");
        js.Headers.AcceptEncoding.ParseAdd("br, gzip");
        (await c.SendAsync(js, TestContext.Current.CancellationToken)).Content.Headers.ContentEncoding.Should().NotBeEmpty();
        using var json = new HttpRequestMessage(HttpMethod.Get, "/e/nana-s-90th/info");
        json.Headers.AcceptEncoding.ParseAdd("br, gzip");
        (await c.SendAsync(json, TestContext.Current.CancellationToken)).Content.Headers.ContentEncoding.Should().BeEmpty();
    }

    [Theory]
    [InlineData("secret.txt")]
    [InlineData("..%2F..%2Fsettings.json")]
    [InlineData("seg_1.ts")]
    public async Task Only_whitelisted_media_names_are_served(string file)
    {
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        (await c.GetAsync(Media(file))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Media_is_hidden_before_the_event_and_after_replay_expiry()
    {
        var c = await SignedInGuestAsync();
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "not live yet");

        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        await _events.SetStateAsync(_event.Id, EventState.Ended, "test");
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.OK, "replay");

        _time.Advance(TimeSpan.FromDays(31));
        await c.GetAsync(_link); // the 30-day cookie has expired too; the guest re-opens their invitation link
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "FR-REC-04 expired");
        (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info"))!.State.Should().Be("ended");
    }

    [Fact]
    public async Task Revoked_link_locks_out_existing_cookies_immediately()
    {
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.OK);

        await _events.RegenerateLinkAsync(_event.Id);
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.GetAsync("/e/nana-s-90th")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await NewGuest().GetAsync(_link)).StatusCode.Should().Be(HttpStatusCode.NotFound, "old link no longer works");
    }

    [Fact]
    public async Task Info_describes_the_event_for_the_page()
    {
        var c = await SignedInGuestAsync();
        var info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info"))!;
        info.State.Should().Be("before");
        info.Title.Should().Be("Nana's 90th");
        info.HostMessage.Should().Be("<b>Welcome</b> family!", "the page renders it with textContent (SEC-07)");
        info.MediaUrl.Should().BeNull();
        info.BusinessName.Should().Be("Sparkle Events");

        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info"))!;
        info.State.Should().Be("live");
        info.MediaUrl.Should().Be(Media("index.m3u8"));
    }

    [Fact]
    public async Task With_lower_copies_guests_get_the_master_playlist_and_each_copy_from_this_PC()
    {
        // D-097: the master lists every quality; each copy is served from its folder with the same access check.
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var ct = TestContext.Current.CancellationToken;
        var live = _paths.EventLiveDir(_event.Id);
        var master = EventStudio.Core.Media.GuestRenditions.Master(EventStudio.Core.Media.QualityPresets.Strong,
            EventStudio.Core.Media.GuestRenditions.Below(EventStudio.Core.Media.QualityPreset.Strong), "index.m3u8", r => r.PlaylistPath);
        await File.WriteAllTextAsync(Path.Combine(live, "master.m3u8"), master, ct);
        Directory.CreateDirectory(Path.Combine(live, "480p"));
        await File.WriteAllTextAsync(Path.Combine(live, "480p", "index.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2.000000,\nseg_00000.ts\n", ct);
        await File.WriteAllBytesAsync(Path.Combine(live, "480p", "seg_00000.ts"), new byte[500], ct);

        var c = await SignedInGuestAsync();
        var info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info", ct))!;
        info.MediaUrl.Should().Be(Media("master.m3u8"));
        (await c.GetStringAsync(Media("master.m3u8"), ct)).Should().Be(master, "served as written, not cut to a live window");
        (await c.GetStringAsync(Media("480p/index.m3u8"), ct)).Should().Contain("seg_00000.ts");
        (await c.GetByteArrayAsync(Media("480p/seg_00000.ts"), ct)).Should().HaveCount(500);

        (await c.GetAsync(Media("480p/master.m3u8"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.GetAsync(Media("360p/index.m3u8"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "only the known copies");
        (await c.GetAsync(Media("..%2F480p/index.m3u8"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await NewGuest().GetAsync(Media("480p/seg_00000.ts"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "no access without the link (SEC-04)");

        File.Delete(Path.Combine(live, "master.m3u8")); // copies turned off: the phone's own playlist again
        info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info", ct))!;
        info.MediaUrl.Should().Be(Media("index.m3u8"));
    }

    [Fact]
    public async Task Cloud_delivery_sends_guests_to_the_cloud_with_this_PC_as_fallback()
    {
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        _cloud.Url = "https://media.example.test/0123456789abcdef0123456789abcdef/index.m3u8";

        var info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info", TestContext.Current.CancellationToken))!;
        info.MediaUrl.Should().Be(_cloud.Url);
        info.FallbackMediaUrl.Should().Be(Media("index.m3u8"));
        (await c.GetAsync(Media("index.m3u8"), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK, "the fallback still works");

        _cloud.Url = null; // uploads failing: new guests watch from the PC
        info = (await c.GetFromJsonAsync<GuestEventInfo>("/e/nana-s-90th/info", TestContext.Current.CancellationToken))!;
        info.MediaUrl.Should().Be(Media("index.m3u8"));
        info.FallbackMediaUrl.Should().BeNull();
    }

    [Fact]
    public async Task Cloud_address_is_never_given_out_before_the_PIN()
    {
        await _events.SetPinAsync(_event.Id, "2468");
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        _cloud.Url = "https://media.example.test/0123456789abcdef0123456789abcdef/index.m3u8";
        var c = await SignedInGuestAsync();
        var r = await c.GetAsync("/e/nana-s-90th/info", TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().NotContain("media.example.test");
    }

    [Fact]
    public async Task Only_the_event_page_may_load_media_from_the_cloud_address()
    {
        var c = await SignedInGuestAsync();
        Csp(await c.GetAsync("/e/nana-s-90th", TestContext.Current.CancellationToken)).Should().NotContain("media.example.test", "cloud delivery is off");

        _cloud.OriginValue = "https://media.example.test";
        var csp = Csp(await c.GetAsync("/e/nana-s-90th", TestContext.Current.CancellationToken));
        csp.Should().Contain("media-src 'self' blob: https://media.example.test;").And.Contain("connect-src 'self' https://media.example.test;");
        csp.Should().Contain("script-src 'self';").And.Contain("style-src 'self';");
        Csp(await NewGuest().GetAsync("/healthz", TestContext.Current.CancellationToken)).Should().NotContain("media.example.test");
        Csp(await NewGuest().GetAsync("/camera", TestContext.Current.CancellationToken)).Should().NotContain("media.example.test");

        static string Csp(HttpResponseMessage r) => r.Headers.GetValues("Content-Security-Policy").Single();
    }

    private sealed class FakeCloud : EventStudio.Core.Media.ICloudMedia
    {
        public string? Url { get; set; }
        public string? OriginValue { get; set; }
        public string? Origin => OriginValue;
        public string? PlaylistUrl(Guid eventId) => Url;
    }

    [Fact]
    public async Task Pin_gate_with_lockout()
    {
        await _events.SetPinAsync(_event.Id, "2468");
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();

        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "no media before the PIN");

        for (var i = 0; i < PinAttemptLimiter.MaxFailures; i++)
        {
            (await c.PostAsJsonAsync("/e/nana-s-90th/pin", new PinRequest("0000"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        var locked = await c.PostAsJsonAsync("/e/nana-s-90th/pin", new PinRequest("2468"));
        locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "SEC-05 lockout applies even to the right PIN");

        _time.Advance(PinAttemptLimiter.Lockout + TimeSpan.FromSeconds(1));
        (await c.PostAsJsonAsync("/e/nana-s-90th/pin", new PinRequest("2468"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task D124_a_PIN_added_later_asks_guests_already_in_for_it()
    {
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.OK);

        await _events.SetPinAsync(_event.Id, "2468");
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "FR-EVT-04: the new PIN applies to guests already in");
        (await c.GetAsync(Media("index.m3u8"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.PostAsJsonAsync("/e/nana-s-90th/pin", new PinRequest("2468"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task D124_a_changed_PIN_asks_again_and_opening_the_link_keeps_a_PIN_still_valid()
    {
        await _events.SetPinAsync(_event.Id, "2468");
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        (await c.PostAsJsonAsync("/e/nana-s-90th/pin", new PinRequest("2468"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await c.GetAsync(_link)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.OK, "opening the link again keeps the PIN entered");

        await _events.SetPinAsync(_event.Id, "2468"); // same digits, new PIN
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await c.GetAsync(_link)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the link doesn't bring back an old PIN");

        await _events.SetPinAsync(_event.Id, null);
        (await c.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.OK, "PIN removed");
    }

    [Fact]
    public async Task D124_a_cookie_from_before_still_opens_an_event_without_a_PIN_but_its_PIN_ok_is_not_trusted()
    {
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        var c = await SignedInGuestAsync();
        var accessId = (await _events.ListActiveAccessAsync(_event.Id)).Single(a => a.Kind == AccessKind.View).Id;
        var legacy = LegacyCookie(_events.CookieKey, _event.Id, accessId, pinOk: true, _time.GetUtcNow().AddDays(1));
        var g = new HttpClient(_app.GetTestServer().CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        g.DefaultRequestHeaders.Add("Cookie", $"{AccessCookie.Name(_event.Id)}={legacy}");
        (await g.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.OK);
        await _events.SetPinAsync(_event.Id, "2468");
        (await g.GetAsync("/e/nana-s-90th/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static string LegacyCookie(byte[] key, Guid eventId, Guid accessId, bool pinOk, DateTimeOffset expires)
    {
        var buf = new byte[57];
        eventId.TryWriteBytes(buf.AsSpan(0, 16));
        accessId.TryWriteBytes(buf.AsSpan(16, 16));
        buf[32] = (byte)(pinOk ? 1 : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(33, 8), expires.ToUnixTimeSeconds());
        System.Security.Cryptography.HMACSHA256.HashData(key, buf.AsSpan(0, 41)).AsSpan(0, 16).CopyTo(buf.AsSpan(41));
        return EventStudio.Core.Security.Tokens.Base64Url(buf);
    }

    [Fact]
    public async Task Cover_and_static_assets()
    {
        var img = Path.Combine(Directory.CreateTempSubdirectory().FullName, "c.jpg");
        await File.WriteAllBytesAsync(img, [0xFF, 0xD8, 0xFF, 0xD9]);
        await _events.SetCoverAsync(_event.Id, img);

        (await NewGuest().GetAsync("/e/nana-s-90th/cover")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var c = await SignedInGuestAsync();
        var cover = await c.GetAsync("/e/nana-s-90th/cover");
        cover.StatusCode.Should().Be(HttpStatusCode.OK);
        cover.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");

        (await NewGuest().GetAsync("/assets/guest.js")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await NewGuest().GetAsync("/vendor/hls.js/hls.light.min.js")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await NewGuest().GetAsync("/guest/event.html")).StatusCode.Should().Be(HttpStatusCode.NotFound, "pages only via access checks");
    }

    [Fact]
    public async Task Security_headers_are_set()
    {
        var r = await NewGuest().GetAsync("/healthz");
        r.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("default-src 'self'").And.Contain("script-src 'self'");
        r.Headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
        r.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        r.Headers.Contains("Server").Should().BeFalse();
    }

    [Fact]
    public async Task Hub_pushes_state_changes_to_joined_guests()
    {
        var c = await SignedInGuestAsync();
        var server = _app.GetTestServer();
        var cookieHeader = string.Join("; ", (await c.GetAsync(_link)).Headers.GetValues("Set-Cookie").Select(h => h.Split(';')[0]));

        await using var hub = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/guest", o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.Headers["Cookie"] = cookieHeader;
            })
            .Build();
        var states = new List<string>();
        var got = new TaskCompletionSource();
        hub.On<GuestStateMessage>("State", m => { states.Add(m.State); got.TrySetResult(); });
        await hub.StartAsync();

        var joined = await hub.InvokeAsync<JoinResult>("Join", "nana-s-90th", "Ana");
        joined.State.Should().Be("before");

        var notifier = _app.Services.GetRequiredService<IGuestNotifier>();
        await _events.SetStateAsync(_event.Id, EventState.Live, "test");
        await notifier.EventStateChangedAsync(_event.Id, EventState.Live);
        await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        states.Should().Equal("live");
    }

    [Fact]
    public async Task Hub_rejects_guests_without_access()
    {
        var server = _app.GetTestServer();
        await using var hub = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/guest", o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();
        await hub.StartAsync();
        await FluentActions.Invoking(() => hub.InvokeAsync<JoinResult>("Join", "nana-s-90th", null))
            .Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly CookieContainer _jar = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = _jar.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var v in values) _jar.SetCookies(request.RequestUri!, v);
            }
            return response;
        }
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
