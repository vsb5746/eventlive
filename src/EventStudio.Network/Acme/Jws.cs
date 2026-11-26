using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EventStudio.Core.Security;

namespace EventStudio.Network.Acme;

/// <summary>
/// JSON Web Signature for ACME (RFC 8555 §6.2, RFC 7515) with an ECDSA P-256 account key (ES256).
/// .NET's ECDsa.SignData produces the IEEE P1363 (r‖s) format JWS requires.
/// </summary>
public sealed class Jws(ECDsa accountKey)
{
    public ECDsa Key { get; } = accountKey;

    /// <summary>The public key as a JWK with members in the order RFC 7638 needs for thumbprints.</summary>
    public JsonObject Jwk()
    {
        var p = Key.ExportParameters(includePrivateParameters: false);
        return new JsonObject
        {
            ["crv"] = "P-256",
            ["kty"] = "EC",
            ["x"] = Tokens.Base64Url(p.Q.X),
            ["y"] = Tokens.Base64Url(p.Q.Y),
        };
    }

    /// <summary>RFC 7638 JWK thumbprint (SHA-256), base64url.</summary>
    public string Thumbprint()
    {
        var p = Key.ExportParameters(false);
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Tokens.Base64Url(p.Q.X)}\",\"y\":\"{Tokens.Base64Url(p.Q.Y)}\"}}";
        return Tokens.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>HTTP-01 key authorization: <c>token.thumbprint</c> (RFC 8555 §8.1).</summary>
    public string KeyAuthorization(string token) => token + "." + Thumbprint();

    /// <summary>
    /// Signs a request body. Uses <c>jwk</c> until the account exists, then <c>kid</c> (account URL).
    /// <paramref name="payload"/> null = POST-as-GET (empty payload).
    /// </summary>
    public string Sign(string url, string nonce, object? payload, string? kid)
    {
        var header = new JsonObject { ["alg"] = "ES256", ["nonce"] = nonce, ["url"] = url };
        if (kid is null) header["jwk"] = Jwk();
        else header["kid"] = kid;

        var protectedB64 = Tokens.Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var payloadB64 = payload is null ? "" : Tokens.Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType()));
        var sig = Key.SignData(Encoding.ASCII.GetBytes(protectedB64 + "." + payloadB64), HashAlgorithmName.SHA256);
        return new JsonObject
        {
            ["protected"] = protectedB64,
            ["payload"] = payloadB64,
            ["signature"] = Tokens.Base64Url(sig),
        }.ToJsonString();
    }
}
