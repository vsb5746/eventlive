using System.Security.Cryptography.X509Certificates;
using EventStudio.Core;
using EventStudio.Core.Security;
using EventStudio.Data;
using EventStudio.Network.Acme;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Network.Tests;

public sealed class CertificateServiceTests
{
    private const string Domain = "events.pureheart.test";

    private static (CertificateService Svc, AcmeChallengeStore Store, AppPaths Paths, FakeTimeProvider Time) Create(FakeAcmeServer acme, AppPaths? paths = null)
    {
        paths ??= new AppPaths(Directory.CreateTempSubdirectory("es-cert").FullName);
        var store = new AcmeChallengeStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var svc = new CertificateService(paths, new SecretStore(paths.SecretsFile), store, acme.Client, time, NullLogger<CertificateService>.Instance)
        {
            Settings = new CertificateSettings(Domain, "owner@pureheart.test", UseStaging: false, acme.Directory),
            AcmePollInterval = TimeSpan.FromMilliseconds(20),
        };
        // The fake CA "fetches" the challenge from our store, like Let's Encrypt fetching http://domain/.well-known/...
        acme.FetchChallenge = (_, token) => Task.FromResult(store.Get(token));
        return (svc, store, paths, time);
    }

    [Fact]
    public async Task Issues_a_certificate_with_http01_and_persists_it()
    {
        await using var acme = new FakeAcmeServer();
        var (svc, store, paths, _) = Create(acme);
        var statuses = new List<CertificateStatus>();
        svc.StatusChanged += statuses.Add;

        var issued = await svc.EnsureAsync(force: false, CancellationToken.None);
        issued.Should().BeTrue(svc.Status.LastError + "\n" + string.Join("\n", acme.Log));

        var cert = svc.Current!;
        cert.HasPrivateKey.Should().BeTrue("Kestrel needs the key");
        cert.MatchesHostname(Domain).Should().BeTrue();
        cert.Issuer.Should().Be(acme.CaCertificate.Subject);
        statuses.Last().Should().Match<CertificateStatus>(s => s.HasCertificate && s.LastError == null);
        store.Get("anything").Should().BeNull();

        var pfx = Directory.GetFiles(paths.CertsDir, "*.pfx").Should().ContainSingle().Subject;
        FluentActions.Invoking(() => X509CertificateLoader.LoadPkcs12FromFile(pfx, null)).Should().Throw<Exception>("SEC-09: PFX is password-protected");

        // Restart: the stored certificate is reused, no new request.
        var (again, _, _, _) = Create(acme, paths);
        again.LoadExisting();
        again.Current!.Thumbprint.Should().Be(cert.Thumbprint);
        again.NeedsRenewal().Should().BeFalse();
        (await again.EnsureAsync(false, CancellationToken.None)).Should().BeTrue();
        acme.IssuedCount.Should().Be(1);
    }

    [Fact]
    public async Task Renews_within_30_days_of_expiry()
    {
        await using var acme = new FakeAcmeServer();
        var (svc, _, _, time) = Create(acme);
        await svc.EnsureAsync(false, CancellationToken.None);
        var first = svc.Current!.Thumbprint;

        time.Advance(TimeSpan.FromDays(59));
        svc.NeedsRenewal().Should().BeFalse("90-day cert has 31 days left");
        time.Advance(TimeSpan.FromDays(2));
        svc.NeedsRenewal().Should().BeTrue("FR-NET-09: renew 30 days before expiry");

        (await svc.EnsureAsync(false, CancellationToken.None)).Should().BeTrue();
        svc.Current!.Thumbprint.Should().NotBe(first, "hot-swapped for Kestrel's selector");
        acme.IssuedCount.Should().Be(2);
    }

    [Fact]
    public async Task Forced_renewal_and_bad_nonce_retry()
    {
        await using var acme = new FakeAcmeServer();
        var (svc, _, _, _) = Create(acme);
        await svc.EnsureAsync(false, CancellationToken.None);
        acme.RejectNextNonce = true;
        (await svc.EnsureAsync(force: true, CancellationToken.None)).Should().BeTrue("AT-M1 #6: forced renewal; badNonce is retried");
        acme.Log.Should().Contain("badNonce");
        acme.IssuedCount.Should().Be(2);
    }

    [Fact]
    public async Task Failed_validation_reports_a_plain_error_and_keeps_old_certificate()
    {
        await using var acme = new FakeAcmeServer();
        var (svc, _, _, _) = Create(acme);
        await svc.EnsureAsync(false, CancellationToken.None);
        var old = svc.Current!.Thumbprint;

        acme.FetchChallenge = (_, _) => Task.FromResult<string?>("wrong"); // e.g. port 80 not forwarded
        var statuses = new List<CertificateStatus>();
        svc.StatusChanged += statuses.Add;
        (await svc.EnsureAsync(force: true, CancellationToken.None)).Should().BeFalse();

        statuses.Last().LastError.Should().Contain("domain validation failed");
        svc.Current!.Thumbprint.Should().Be(old);
    }

    [Fact]
    public async Task No_domain_means_nothing_to_do()
    {
        await using var acme = new FakeAcmeServer();
        var (svc, _, _, _) = Create(acme);
        svc.Settings = new CertificateSettings(null, null, false, acme.Directory);
        (await svc.EnsureAsync(false, CancellationToken.None)).Should().BeFalse();
        svc.NeedsRenewal().Should().BeFalse();
        acme.IssuedCount.Should().Be(0);
    }
}
