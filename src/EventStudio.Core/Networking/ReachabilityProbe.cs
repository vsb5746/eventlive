using System.Collections.Concurrent;
using System.Security.Cryptography;
using EventStudio.Core.Security;

namespace EventStudio.Core.Networking;

/// <summary>A request that reached the reachability endpoint.</summary>
public sealed record ReachabilityHit(string Code, string RemoteIp, bool IsHttps, bool FromLocalNetwork, DateTimeOffset At);

/// <summary>
/// FR-NET-05: the wizard shows a one-time URL; the operator opens it on a phone with Wi-Fi off; the app shows ✅ when the
/// request arrives. No third-party checker is involved.
/// </summary>
public sealed class ReachabilityProbe(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _codes = new(StringComparer.Ordinal);

    public event Action<ReachabilityHit>? Hit;

    /// <summary>A fresh code valid for 30 minutes.</summary>
    public string NewCode()
    {
        var code = Tokens.Base64Url(RandomNumberGenerator.GetBytes(6));
        _codes[code] = time.GetUtcNow().AddMinutes(30);
        return code;
    }

    /// <summary>Called by the web endpoint. Returns false for unknown/expired codes.</summary>
    public bool Report(string code, string remoteIp, bool isHttps, bool fromLocalNetwork)
    {
        if (!_codes.TryGetValue(code, out var until) || until < time.GetUtcNow()) return false;
        Hit?.Invoke(new ReachabilityHit(code, remoteIp, isHttps, fromLocalNetwork, time.GetUtcNow()));
        return true;
    }
}
