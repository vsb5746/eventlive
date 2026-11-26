using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EventStudio.Core;
using EventStudio.Core.Security;
using Microsoft.Extensions.Logging;

namespace EventStudio.Network.Acme;

public sealed record CertificateStatus(string? Domain, DateTimeOffset? NotAfter, bool IsStaging, string? LastError, DateTimeOffset? LastAttempt)
{
    public bool HasCertificate => NotAfter is not null;
}

/// <summary>Where and how to get certificates. Directory override is for tests.</summary>
public sealed record CertificateSettings(string? Domain, string? ContactEmail, bool UseStaging, Uri? DirectoryOverride = null)
{
    public Uri Directory => DirectoryOverride ?? (UseStaging ? AcmeClient.LetsEncryptStaging : AcmeClient.LetsEncryptProduction);
}

/// <summary>
/// FR-NET-09: issues and renews the HTTPS certificate via ACME HTTP-01, stores it in <c>certs\</c> as a PFX whose
/// password lives in the DPAPI-protected secret store (SEC-09), and exposes the current certificate for Kestrel's
/// SNI selector so renewals take effect without a restart.
/// </summary>
public sealed class CertificateService(
    AppPaths paths,
    ISecretStore secrets,
    AcmeChallengeStore challenges,
    HttpClient http,
    TimeProvider time,
    ILogger<CertificateService> logger)
{
    /// <summary>Renew when fewer than this many days remain (FR-NET-09).</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile X509Certificate2? _current;

    public CertificateSettings Settings { get; set; } = new(null, null, false);
    public X509Certificate2? Current => _current;
    public CertificateStatus Status { get; private set; } = new(null, null, false, null, null);

    /// <summary>Fires after every load/issue/failure so the UI can show status or an alert.</summary>
    public event Action<CertificateStatus>? StatusChanged;

    /// <summary>Test hook: shorter ACME polling.</summary>
    public TimeSpan AcmePollInterval { get; init; } = TimeSpan.FromSeconds(2);

    private string CertFile(string domain) => Path.Combine(paths.CertsDir, domain.ToLowerInvariant() + (Settings.UseStaging ? ".staging" : "") + ".pfx");

    private string PfxPassword => Convert.ToBase64String(secrets.GetOrCreate("cert-pfx-password", () => RandomNumberGenerator.GetBytes(32)));

    /// <summary>Loads a previously issued certificate for the configured domain, if any.</summary>
    public void LoadExisting()
    {
        if (Settings.Domain is not { Length: > 0 } domain) return;
        var file = CertFile(domain);
        if (!File.Exists(file)) return;
        try
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(file, PfxPassword, X509KeyStorageFlags.Exportable);
            _current = cert;
            SetStatus(null);
            logger.LogInformation("Loaded certificate for {Domain}, valid until {NotAfter:u}", domain, cert.NotAfter);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "Stored certificate could not be loaded; a new one will be requested");
        }
    }

    public bool NeedsRenewal()
    {
        if (Settings.Domain is not { Length: > 0 } domain) return false;
        var c = _current;
        if (c is null || !c.MatchesHostname(domain)) return true;
        return c.NotAfter.ToUniversalTime() - time.GetUtcNow().UtcDateTime < RenewBefore;
    }

    /// <summary>Requests a certificate if there is none, it is for another domain, or it expires within 30 days.</summary>
    public async Task<bool> EnsureAsync(bool force, CancellationToken ct)
    {
        if (Settings.Domain is not { Length: > 0 } domain) return false;
        if (!force && !NeedsRenewal()) return true;

        await _gate.WaitAsync(ct);
        try
        {
            if (!force && !NeedsRenewal()) return true;
            using var accountKey = LoadAccountKey();
            var client = new AcmeClient(http, Settings.Directory, accountKey, logger) { PollInterval = AcmePollInterval };
            var cert = await client.IssueAsync(domain, Settings.ContactEmail, challenges.Publish, challenges.Remove, ct);

            Directory.CreateDirectory(paths.CertsDir);
            var file = CertFile(domain);
            var tmp = file + ".tmp";
            await File.WriteAllBytesAsync(tmp, cert.Export(X509ContentType.Pkcs12, PfxPassword), ct);
            File.Move(tmp, file, overwrite: true);
            _current = cert;
            SetStatus(null);
            return true;
        }
        catch (Exception ex) when (ex is AcmeException or HttpRequestException or TaskCanceledException or CryptographicException)
        {
            logger.LogError(ex, "Certificate request for {Domain} failed", domain);
            SetStatus(ex.Message);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Background loop: check twice a day; after a failure retry in 6 hours (and alert via StatusChanged).</summary>
    public async Task RunRenewalLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var ok = await EnsureAsync(force: false, ct);
            try
            {
                await Task.Delay(ok ? TimeSpan.FromHours(12) : RetryAfterFailure, time, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The ACME account key (ECDSA P-256), kept in the secret store.</summary>
    private ECDsa LoadAccountKey()
    {
        var name = "acme-account-key" + (Settings.UseStaging ? "-staging" : "") + "-" + Settings.Directory.Host;
        var pkcs8 = secrets.GetOrCreate(name, () =>
        {
            using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return k.ExportPkcs8PrivateKey();
        });
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        return key;
    }

    private void SetStatus(string? error)
    {
        var c = _current;
        Status = new CertificateStatus(Settings.Domain, c is null ? null : new DateTimeOffset(c.NotAfter.ToUniversalTime()),
            Settings.UseStaging, error, time.GetUtcNow());
        StatusChanged?.Invoke(Status);
    }
}
