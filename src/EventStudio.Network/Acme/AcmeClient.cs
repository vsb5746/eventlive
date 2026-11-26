using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EventStudio.Core.Security;
using Microsoft.Extensions.Logging;

namespace EventStudio.Network.Acme;

public sealed class AcmeException(string message) : Exception(message);

/// <summary>
/// Minimal ACME v2 client (RFC 8555) for Let's Encrypt HTTP-01 (FR-NET-09). Written in-house instead of a library
/// because the candidate .NET libraries were unmaintained or pre-release at build time (§10.1, R10, D-024).
/// Flow: directory → account → order → http-01 challenge → finalize with CSR → download chain.
/// </summary>
public sealed class AcmeClient(HttpClient http, Uri directoryUrl, ECDsa accountKey, ILogger logger)
{
    public static readonly Uri LetsEncryptProduction = new("https://acme-v02.api.letsencrypt.org/directory");
    public static readonly Uri LetsEncryptStaging = new("https://acme-staging-v02.api.letsencrypt.org/directory");

    private readonly Jws _jws = new(accountKey);
    private JsonObject? _directory;
    private string? _nonce;
    private string? _accountUrl;

    /// <summary>How long to wait between polls; tests shorten it.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan PollTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public string KeyAuthorization(string token) => _jws.KeyAuthorization(token);

    /// <summary>
    /// Obtains a certificate for <paramref name="domain"/>. <paramref name="publish"/> must make
    /// <c>http://{domain}/.well-known/acme-challenge/{token}</c> return the key authorization.
    /// </summary>
    public async Task<X509Certificate2> IssueAsync(string domain, string? contactEmail,
        Action<string, string> publish, Action<string> unpublish, CancellationToken ct)
    {
        await LoadDirectoryAsync(ct);
        await EnsureAccountAsync(contactEmail, ct);

        var order = await PostAsync(Dir("newOrder"), new { identifiers = new[] { new { type = "dns", value = domain } } }, ct);
        var orderUrl = order.Location ?? throw new AcmeException("The certificate authority did not return an order URL.");
        logger.LogInformation("ACME order created for {Domain}", domain);

        foreach (var authzUrl in order.Body["authorizations"]!.AsArray().Select(a => a!.GetValue<string>()))
        {
            var authz = await PostAsync(authzUrl, null, ct);
            if (authz.Body["status"]?.GetValue<string>() == "valid") continue;

            var challenge = authz.Body["challenges"]!.AsArray().FirstOrDefault(c => c!["type"]!.GetValue<string>() == "http-01")
                            ?? throw new AcmeException("The certificate authority offered no HTTP-01 challenge.");
            var token = challenge["token"]!.GetValue<string>();
            publish(token, _jws.KeyAuthorization(token));
            try
            {
                await PostAsync(challenge["url"]!.GetValue<string>(), new { }, ct); // "ready to validate"
                await PollAsync(authzUrl, "valid", ["invalid", "deactivated", "expired", "revoked"], "domain validation", ct);
            }
            finally
            {
                unpublish(token);
            }
        }

        // Finalize with a fresh certificate key (never reuse the account key).
        using var certKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest($"CN={domain}", certKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(domain);
        csr.CertificateExtensions.Add(san.Build());
        var csrDer = csr.CreateSigningRequest();

        var ready = await PollAsync(orderUrl, "ready", ["invalid"], "order", ct, acceptAlso: "valid");
        if (ready["status"]!.GetValue<string>() == "ready")
        {
            await PostAsync(ready["finalize"]!.GetValue<string>(), new { csr = Tokens.Base64Url(csrDer) }, ct);
        }
        var done = await PollAsync(orderUrl, "valid", ["invalid"], "certificate issuance", ct);
        var certUrl = done["certificate"]!.GetValue<string>();

        var pem = await PostRawAsync(certUrl, ct);
        var chain = new X509Certificate2Collection();
        chain.ImportFromPem(pem);
        if (chain.Count == 0) throw new AcmeException("The certificate authority returned no certificate.");
        var leaf = chain[0];
        using var withKey = leaf.CopyWithPrivateKey(certKey);
        // Re-import as PKCS#12 so the private key is persisted with the cert (needed by SslStream on Windows).
        var pfx = withKey.Export(X509ContentType.Pkcs12);
        logger.LogInformation("Certificate issued for {Domain}, valid until {NotAfter:u}", domain, leaf.NotAfter);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    private async Task EnsureAccountAsync(string? email, CancellationToken ct)
    {
        if (_accountUrl is not null) return;
        object payload = string.IsNullOrWhiteSpace(email)
            ? new { termsOfServiceAgreed = true }
            : new { termsOfServiceAgreed = true, contact = new[] { "mailto:" + email } };
        var r = await PostAsync(Dir("newAccount"), payload, ct, useJwk: true);
        _accountUrl = r.Location ?? throw new AcmeException("The certificate authority did not return an account URL.");
    }

    private string Dir(string name)
    {
        return _directory?[name]?.GetValue<string>() ?? throw new AcmeException($"Directory has no '{name}' URL.");
    }

    private async Task LoadDirectoryAsync(CancellationToken ct)
    {
        if (_directory is not null) return;
        var json = await http.GetStringAsync(directoryUrl, ct);
        _directory = JsonNode.Parse(json)!.AsObject();
    }

    private async Task<string> GetNonceAsync(CancellationToken ct)
    {
        if (_nonce is { } n)
        {
            _nonce = null;
            return n;
        }
        await LoadDirectoryAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Head, Dir("newNonce"));
        using var resp = await http.SendAsync(req, ct);
        return resp.Headers.TryGetValues("Replay-Nonce", out var v) ? v.First() : throw new AcmeException("No nonce from the certificate authority.");
    }

    private sealed record AcmeResponse(JsonObject Body, string? Location);

    private async Task<AcmeResponse> PostAsync(string url, object? payload, CancellationToken ct, bool useJwk = false)
    {
        using var resp = await SendSignedAsync(url, payload, useJwk, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        var body = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
        return new AcmeResponse(body, resp.Headers.Location?.ToString());
    }

    private async Task<string> PostRawAsync(string url, CancellationToken ct)
    {
        using var resp = await SendSignedAsync(url, null, false, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<HttpResponseMessage> SendSignedAsync(string url, object? payload, bool useJwk, CancellationToken ct)
    {
        await LoadDirectoryAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            var body = _jws.Sign(url, await GetNonceAsync(ct), payload, useJwk ? null : _accountUrl);
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/jose+json");
            var resp = await http.PostAsync(url, content, ct);
            if (resp.Headers.TryGetValues("Replay-Nonce", out var n)) _nonce = n.First();
            if (resp.IsSuccessStatusCode) return resp;

            var problem = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();
            var type = TryProblemField(problem, "type");
            if (type == "urn:ietf:params:acme:error:badNonce" && attempt < 2) continue; // RFC 8555 §6.5: retry
            throw new AcmeException(Describe(resp.StatusCode, type, TryProblemField(problem, "detail")));
        }
    }

    private async Task<JsonObject> PollAsync(string url, string wanted, string[] failed, string what, CancellationToken ct, string? acceptAlso = null)
    {
        var deadline = DateTime.UtcNow + PollTimeout;
        while (true)
        {
            var r = await PostAsync(url, null, ct);
            var status = r.Body["status"]?.GetValue<string>();
            if (status == wanted || (acceptAlso is not null && status == acceptAlso)) return r.Body;
            if (status is not null && failed.Contains(status))
            {
                var detail = r.Body["error"]?["detail"]?.GetValue<string>()
                             ?? r.Body["challenges"]?.AsArray().Select(c => c?["error"]?["detail"]?.GetValue<string>()).FirstOrDefault(d => d is not null);
                throw new AcmeException($"The {what} failed: {detail ?? status}");
            }
            if (DateTime.UtcNow > deadline) throw new AcmeException($"Timed out waiting for the {what} (status '{status}').");
            await Task.Delay(PollInterval, ct);
        }
    }

    private static string? TryProblemField(string json, string field)
    {
        try { return JsonNode.Parse(json)?[field]?.GetValue<string>(); }
        catch (JsonException) { return null; }
    }

    private static string Describe(HttpStatusCode status, string? type, string? detail) =>
        type switch
        {
            "urn:ietf:params:acme:error:rateLimited" => "Let's Encrypt rate limit reached — wait an hour and try again. " + detail,
            "urn:ietf:params:acme:error:connection" or "urn:ietf:params:acme:error:unauthorized" =>
                "Let's Encrypt could not reach this PC on port 80. Check port forwarding and that the domain points to your internet address. " + detail,
            "urn:ietf:params:acme:error:dns" => "The domain name could not be looked up. Check the DNS record. " + detail,
            _ => $"Certificate request failed ({(int)status}): {detail ?? type ?? "unknown error"}",
        };
}
