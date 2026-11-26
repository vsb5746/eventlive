using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using EventStudio.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace EventStudio.Network.Tests;

/// <summary>
/// In-process ACME server (RFC 8555 subset) used instead of Let's Encrypt/Pebble. It checks what a real CA checks:
/// JWS signatures (jwk for newAccount, kid afterwards), single-use nonces, the "url" header, the HTTP-01 key
/// authorization, and a valid CSR for the ordered domain — then signs the CSR with a test CA.
/// </summary>
public sealed class FakeAcmeServer : IAsyncDisposable
{
    private const string Base = "http://acme.test";
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, byte> _nonces = new();
    private readonly ConcurrentDictionary<string, ECDsa> _accounts = new();
    private readonly ConcurrentDictionary<string, Order> _orders = new();
    private readonly X509Certificate2 _ca;
    private readonly ECDsa _caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private int _seq;

    /// <summary>Fetches http://{domain}/.well-known/acme-challenge/{token}; returns the body or null.</summary>
    public Func<string, string, Task<string?>> FetchChallenge { get; set; } = (_, _) => Task.FromResult<string?>(null);

    public TimeSpan CertificateLifetime { get; set; } = TimeSpan.FromDays(90);
    public List<string> Log { get; } = [];
    public int IssuedCount;
    public bool RejectNextNonce;

    private sealed class Order
    {
        public required string Id;
        public required string Domain;
        public required string Account;
        public string Status = "pending";
        public string AuthzStatus = "pending";
        public string Token = Tokens.Base64Url(RandomNumberGenerator.GetBytes(16));
        public string? CertPem;
        public string? Error;
    }

    public FakeAcmeServer()
    {
        var caReq = new CertificateRequest("CN=Fake ACME Test CA", _caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        _ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseTestServer();
        _app = b.Build();

        _app.MapGet("/directory", () => Results.Json(new
        {
            newNonce = Base + "/new-nonce", newAccount = Base + "/new-account", newOrder = Base + "/new-order",
        }));
        _app.MapMethods("/new-nonce", ["HEAD", "GET"], (HttpContext ctx) => { AddNonce(ctx); return Results.Ok(); });
        _app.MapPost("/new-account", (HttpContext ctx, CancellationToken _) => Handle(ctx, (jws, payload) =>
        {
            var kid = Base + "/acct/" + Interlocked.Increment(ref _seq);
            _accounts[kid] = jws.Key!;
            payload["termsOfServiceAgreed"]!.GetValue<bool>().Should().BeTrue();
            ctx.Response.Headers.Location = kid;
            return Results.Json(new { status = "valid" }, statusCode: 201);
        }, newAccount: true));
        _app.MapPost("/new-order", (HttpContext ctx, CancellationToken _) => Handle(ctx, (jws, payload) =>
        {
            var domain = payload["identifiers"]![0]!["value"]!.GetValue<string>();
            var id = Interlocked.Increment(ref _seq).ToString();
            var o = new Order { Id = id, Domain = domain, Account = jws.Kid! };
            _orders[id] = o;
            ctx.Response.Headers.Location = $"{Base}/order/{id}";
            return Results.Json(OrderJson(o), statusCode: 201);
        }));
        _app.MapPost("/order/{id}", (HttpContext ctx, string id) => Handle(ctx, (_, _) => Results.Json(OrderJson(_orders[id]))));
        _app.MapPost("/authz/{id}", (HttpContext ctx, string id) => Handle(ctx, (_, _) =>
        {
            var o = _orders[id];
            return Results.Json(new
            {
                status = o.AuthzStatus,
                identifier = new { type = "dns", value = o.Domain },
                challenges = new object[]
                {
                    new { type = "dns-01", url = $"{Base}/chall-dns/{id}", token = "unused", status = "pending" },
                    new { type = "http-01", url = $"{Base}/chall/{id}", token = o.Token, status = o.AuthzStatus,
                          error = o.Error is null ? null : new { detail = o.Error } },
                },
            });
        }));
        _app.MapPost("/chall/{id}", (HttpContext ctx, string id) => Handle(ctx, async (jws, _) =>
        {
            var o = _orders[id];
            var expected = o.Token + "." + Thumbprint(_accounts[o.Account]);
            var got = await FetchChallenge(o.Domain, o.Token);
            Log.Add($"challenge {o.Domain}: got '{got}'");
            if (got?.Trim() == expected) { o.AuthzStatus = "valid"; o.Status = "ready"; }
            else { o.AuthzStatus = "invalid"; o.Status = "invalid"; o.Error = "Invalid response from http://" + o.Domain; }
            return Results.Json(new { type = "http-01", status = "processing", token = o.Token });
        }));
        _app.MapPost("/finalize/{id}", (HttpContext ctx, string id) => Handle(ctx, (_, payload) =>
        {
            var o = _orders[id];
            if (o.Status != "ready") return Problem("orderNotReady", "order not ready", 403);
            var csr = CertificateRequest.LoadSigningRequest(Tokens.FromBase64Url(payload["csr"]!.GetValue<string>()),
                HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            csr.SubjectName.Name.Should().Be("CN=" + o.Domain);
            using var leaf = csr.Create(_ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow + CertificateLifetime,
                RandomNumberGenerator.GetBytes(12));
            o.CertPem = leaf.ExportCertificatePem() + "\n" + _ca.ExportCertificatePem() + "\n";
            o.Status = "valid";
            Interlocked.Increment(ref IssuedCount);
            return Results.Json(OrderJson(o));
        }));
        _app.MapPost("/cert/{id}", (HttpContext ctx, string id) => Handle(ctx, (_, _) =>
            Results.Text(_orders[id].CertPem!, "application/pem-certificate-chain")));

        _app.StartAsync().GetAwaiter().GetResult();
        Client = _app.GetTestClient();
    }

    public HttpClient Client { get; }
    public Uri Directory => new(Base + "/directory");
    public X509Certificate2 CaCertificate => _ca;

    private object OrderJson(Order o) => new
    {
        status = o.Status,
        identifiers = new[] { new { type = "dns", value = o.Domain } },
        authorizations = new[] { $"{Base}/authz/{o.Id}" },
        finalize = $"{Base}/finalize/{o.Id}",
        certificate = o.CertPem is null ? null : $"{Base}/cert/{o.Id}",
        error = o.Error is null ? null : new { detail = o.Error },
    };

    private sealed record VerifiedJws(ECDsa? Key, string? Kid);

    private Task<IResult> Handle(HttpContext ctx, Func<VerifiedJws, JsonObject, IResult> handler, bool newAccount = false) =>
        Handle(ctx, (j, p) => Task.FromResult(handler(j, p)), newAccount);

    private async Task<IResult> Handle(HttpContext ctx, Func<VerifiedJws, JsonObject, Task<IResult>> handler, bool newAccount = false)
    {
        ctx.Request.ContentType.Should().Be("application/jose+json");
        var body = JsonNode.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync())!.AsObject();
        var protectedB64 = body["protected"]!.GetValue<string>();
        var payloadB64 = body["payload"]!.GetValue<string>();
        var header = JsonNode.Parse(Encoding.UTF8.GetString(Tokens.FromBase64Url(protectedB64)))!.AsObject();

        header["alg"]!.GetValue<string>().Should().Be("ES256");
        header["url"]!.GetValue<string>().Should().Be(Base + ctx.Request.Path, "RFC 8555 §6.4 url header");
        var nonce = header["nonce"]!.GetValue<string>();
        if (RejectNextNonce || !_nonces.TryRemove(nonce, out _))
        {
            RejectNextNonce = false;
            Log.Add("badNonce");
            return Problem("badNonce", "bad nonce", 400, ctx);
        }

        ECDsa key;
        string? kid = null;
        if (newAccount)
        {
            header.ContainsKey("kid").Should().BeFalse();
            var jwk = header["jwk"]!;
            key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = Tokens.FromBase64Url(jwk["x"]!.GetValue<string>()), Y = Tokens.FromBase64Url(jwk["y"]!.GetValue<string>()) },
            });
        }
        else
        {
            header.ContainsKey("jwk").Should().BeFalse("after account creation requests use kid");
            kid = header["kid"]!.GetValue<string>();
            key = _accounts[kid];
        }
        var sig = Tokens.FromBase64Url(body["signature"]!.GetValue<string>());
        key.VerifyData(Encoding.ASCII.GetBytes(protectedB64 + "." + payloadB64), sig, HashAlgorithmName.SHA256)
            .Should().BeTrue("JWS signature must verify");

        AddNonce(ctx);
        var payload = payloadB64.Length == 0 ? new JsonObject() : JsonNode.Parse(Tokens.FromBase64Url(payloadB64))!.AsObject();
        return await handler(new VerifiedJws(key, kid), payload);
    }

    private void AddNonce(HttpContext ctx)
    {
        var n = Tokens.Base64Url(RandomNumberGenerator.GetBytes(16));
        _nonces[n] = 0;
        ctx.Response.Headers["Replay-Nonce"] = n;
    }

    private IResult Problem(string type, string detail, int status, HttpContext? ctx = null)
    {
        if (ctx is not null) AddNonce(ctx);
        return Results.Json(new { type = "urn:ietf:params:acme:error:" + type, detail }, statusCode: status, contentType: "application/problem+json");
    }

    private static string Thumbprint(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var json = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Tokens.Base64Url(p.Q.X)}\",\"y\":\"{Tokens.Base64Url(p.Q.Y)}\"}}";
        return Tokens.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
