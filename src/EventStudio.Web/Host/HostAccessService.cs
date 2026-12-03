using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EventStudio.Core;
using Microsoft.AspNetCore.Http;
using EventStudio.Core.Security;
using EventStudio.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Web.Host;

/// <summary>
/// Sign-in for the host page (D-062, owner decision: event setup from a phone without the PC). The PC creates a
/// single-use login code (128-bit, 10 minutes, shown as a link/QR); confirming it on a phone sets the <c>es_host</c>
/// cookie for 30 days — HTTPS only, HttpOnly, SameSite=Strict, signed with its own key. "Sign out all host devices"
/// on the PC moves to a new key generation, which invalidates every host cookie at once.
/// </summary>
public sealed class HostAccessService
{
    public const string CookieName = "es_host";
    public static readonly TimeSpan LoginLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);
    private const int PayloadLength = 8 + 4; // expiry (unix seconds) + generation

    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly byte[] _baseKey;
    private readonly string _generationFile;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _codes = new(StringComparer.Ordinal);
    private int _generation;

    public HostAccessService(EventService events, AppPaths paths, TimeProvider time, ILogger<HostAccessService>? log = null)
    {
        _time = time;
        _log = (ILogger?)log ?? NullLogger.Instance;
        // Own key, derived from the cookie key: no guest or camera cookie can pass as a host cookie.
        _baseKey = HMACSHA256.HashData(events.CookieKey, Encoding.UTF8.GetBytes("host-page-cookie"));
        _generationFile = Path.Combine(paths.DataRoot, "host-generation");
        _generation = File.Exists(_generationFile) && int.TryParse(File.ReadAllText(_generationFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? g : 1;
    }

    /// <summary>Single-use login code for the PC's "Host page" link (<c>/host/login/{code}</c>).</summary>
    public string CreateLoginCode()
    {
        var now = _time.GetUtcNow();
        foreach (var (k, v) in _codes) if (v < now) _codes.TryRemove(k, out _);
        var code = Tokens.Base64Url(RandomNumberGenerator.GetBytes(16));
        _codes[code] = now + LoginLifetime;
        return code;
    }

    /// <summary>Uses a login code and signs this browser in. False if the code is unknown, used or expired.</summary>
    public bool Redeem(string code, HttpContext ctx)
    {
        var who = ctx.Request.Headers.UserAgent.ToString();
        if (!Tokens.LooksLikeToken(code) || !_codes.TryRemove(code, out var expires) || expires < _time.GetUtcNow())
        {
            _log.LogWarning("Host page sign-in refused: unknown, used or expired code ({Agent})", who);
            return false;
        }
        var until = _time.GetUtcNow() + CookieLifetime;
        ctx.Response.Cookies.Append(CookieName, Sign(until.ToUnixTimeSeconds(), _generation), new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", Expires = until, IsEssential = true,
        });
        _log.LogInformation("Host page signed in on a device ({Agent})", who);
        return true;
    }

    /// <summary>True if the request carries a valid host cookie (HTTPS only).</summary>
    public bool IsHost(HttpContext ctx)
    {
        if (!ctx.Request.IsHttps) return false;
        var value = ctx.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(value)) return false;
        byte[] buf;
        try { buf = Tokens.FromBase64Url(value); } catch (FormatException) { return false; }
        if (buf.Length != PayloadLength + 32) return false;
        var expiry = BinaryPrimitives.ReadInt64BigEndian(buf);
        var generation = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(8));
        var mac = HMACSHA256.HashData(_baseKey, buf.AsSpan(0, PayloadLength));
        return CryptographicOperations.FixedTimeEquals(mac, buf.AsSpan(PayloadLength))
               && generation == _generation && expiry > _time.GetUtcNow().ToUnixTimeSeconds();
    }

    /// <summary>"Sign out all host devices": every host cookie stops working; unused login codes too.</summary>
    public void SignOutAll()
    {
        _codes.Clear();
        _generation++;
        File.WriteAllText(_generationFile, _generation.ToString(CultureInfo.InvariantCulture));
        _log.LogInformation("Host page: all devices signed out");
    }

    private string Sign(long expiry, int generation)
    {
        var buf = new byte[PayloadLength + 32];
        BinaryPrimitives.WriteInt64BigEndian(buf, expiry);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(8), generation);
        HMACSHA256.HashData(_baseKey, buf.AsSpan(0, PayloadLength), buf.AsSpan(PayloadLength));
        return Tokens.Base64Url(buf);
    }
}
