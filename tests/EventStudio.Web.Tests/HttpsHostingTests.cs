using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EventStudio.Core;
using EventStudio.Core.Networking;
using EventStudio.Core.Security;
using EventStudio.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Web.Tests;

/// <summary>Real Kestrel + TLS on free ports (FR-NET-01, SEC-02, FR-NET-09 hot swap, FR-NET-05).</summary>
public sealed class HttpsHostingTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private X509Certificate2? _cert;
    private int _lan, _http, _https;

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static X509Certificate2 SelfSigned(string cn)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=" + cn, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
    }

    public async ValueTask InitializeAsync()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-https").FullName);
        Directory.CreateDirectory(paths.DataRoot);
        var opts = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(paths.DatabaseFile)).Options;
        var factory = new Factory(opts);
        await DatabaseSetup.InitializeAsync(factory, paths.DatabaseFile, NullLogger.Instance);
        var events = new EventService(factory, new SecretStore(paths.SecretsFile), paths, TimeProvider.System, NullLogger<EventService>.Instance);

        (_lan, _http, _https) = (FreePort(), FreePort(), FreePort());
        _app = GuestWebHost.Build(new WebServerOptions
        {
            HttpPort = _lan,
            InternetMode = true,
            PublicHttpPort = _http,
            PublicHttpsPort = _https,
            Certificate = () => _cert,
            WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        }, b =>
        {
            b.Services.AddSingleton(events);
            b.Services.AddSingleton(paths);
        });
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private static HttpClient Client(Action<X509Certificate2?>? seen = null) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => { seen?.Invoke(cert is null ? null : new X509Certificate2(cert)); return true; },
    });

    [Fact]
    public async Task Port_80_serves_acme_challenges_and_redirects_everything_else()
    {
        _app.Services.GetRequiredService<AcmeChallengeStore>().Publish("tok123", "tok123.thumb");
        using var c = Client();

        var challenge = await c.GetAsync($"http://localhost:{_http}/.well-known/acme-challenge/tok123");
        challenge.StatusCode.Should().Be(HttpStatusCode.OK);
        (await challenge.Content.ReadAsStringAsync()).Should().Be("tok123.thumb");
        (await c.GetAsync($"http://localhost:{_http}/.well-known/acme-challenge/nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Before the first certificate exists: a plain "being set up" message, not a broken redirect.
        (await c.GetAsync($"http://localhost:{_http}/e/x")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        _cert = SelfSigned("first");
        var r = await c.GetAsync($"http://localhost:{_http}/e/party?x=1");
        r.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
        r.Headers.Location!.ToString().Should().Be($"https://localhost:{_https}/e/party?x=1");
    }

    [Fact]
    public async Task Https_uses_the_current_certificate_and_sends_hsts()
    {
        _cert = SelfSigned("first");
        X509Certificate2? seen = null;
        using (var c = Client(x => seen = x))
        {
            var r = await c.GetAsync($"https://localhost:{_https}/healthz");
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            r.Headers.GetValues("Strict-Transport-Security").Single().Should().StartWith("max-age=");
        }
        seen!.Subject.Should().Be("CN=first");

        _cert = SelfSigned("renewed"); // FR-NET-09: renewal applies without restarting
        using (var c = Client(x => seen = x))
        {
            (await c.GetAsync($"https://localhost:{_https}/healthz")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        seen!.Subject.Should().Be("CN=renewed");
    }

    [Fact]
    public async Task Lan_port_stays_plain_http_without_redirect()
    {
        _cert = SelfSigned("first");
        using var c = Client();
        var r = await c.GetAsync($"http://localhost:{_lan}/healthz");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Headers.Contains("Strict-Transport-Security").Should().BeFalse();
    }

    [Fact]
    public async Task Reachability_probe_reports_hits_and_flags_local_requests()
    {
        var probe = _app.Services.GetRequiredService<ReachabilityProbe>();
        var hits = new List<ReachabilityHit>();
        probe.Hit += hits.Add;
        var code = probe.NewCode();
        using var c = Client();

        var r = await c.GetAsync($"http://localhost:{_lan}/reach/{code}");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        (await r.Content.ReadAsStringAsync()).Should().Contain("Turn Wi-Fi OFF");
        hits.Should().ContainSingle().Which.FromLocalNetwork.Should().BeTrue();

        (await c.GetAsync($"http://localhost:{_lan}/reach/unknown")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
