using System.Collections.Concurrent;

namespace EventStudio.Core.Security;

/// <summary>
/// HTTP-01 challenge responses (FR-NET-09): the certificate service publishes token → key authorization,
/// the web server answers <c>GET /.well-known/acme-challenge/{token}</c> on port 80.
/// </summary>
public sealed class AcmeChallengeStore
{
    private readonly ConcurrentDictionary<string, string> _responses = new(StringComparer.Ordinal);

    public void Publish(string token, string keyAuthorization) => _responses[token] = keyAuthorization;
    public void Remove(string token) => _responses.TryRemove(token, out _);
    public string? Get(string token) => _responses.TryGetValue(token, out var v) ? v : null;
}
