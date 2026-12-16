using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Web.Camera;

/// <summary>An authenticated phone camera: which event it may stream to and control.</summary>
public sealed record CameraTicket(Guid EventId, Guid AccessId, LiveEvent Event);

/// <summary>
/// Phone camera pairing and authentication (FR-PHONE-01/06, docs/proposals/phone-camera.md §4.1, §5).
/// <list type="bullet">
/// <item>The desktop app creates a single-use pairing code (128-bit, 10 minutes) shown as a QR code.</item>
/// <item>Redeeming it creates a <see cref="AccessKind.Camera"/> access row and sets the <c>es_cam</c> cookie. D-121: two phones
/// stay paired (a main and a backup camera); a third replaces the one paired longest ago, and a phone pairing again
/// replaces only itself. The cookie is HttpOnly, SameSite=Strict, signed with a key separate from guest cookies.</item>
/// <item>Every connection re-checks the row (revocable) and the event state (nothing after End).</item>
/// </list>
/// </summary>
public sealed class CameraAccessService
{
    public const string CookieName = "es_cam";
    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(2);
    /// <summary>D-121: phones paired with one event at a time (the main camera and a backup).</summary>
    public const int MaxPhones = 2;
    private const int PayloadLength = 16 + 16 + 8;

    private readonly EventService _events;
    private readonly TimeProvider _time;
    private readonly byte[] _key;
    private readonly ConcurrentDictionary<string, (Guid EventId, DateTimeOffset Expires)> _codes = new(StringComparer.Ordinal);

    private readonly ILogger _log;

    public CameraAccessService(EventService events, TimeProvider time, ILogger<CameraAccessService>? log = null)
    {
        _events = events;
        _time = time;
        _log = (ILogger?)log ?? NullLogger.Instance;
        // Own key, derived from the cookie key: a guest cookie can never pass as a camera cookie or vice versa.
        _key = HMACSHA256.HashData(events.CookieKey, Encoding.UTF8.GetBytes("phone-camera-cookie"));
    }

    /// <summary>Raised after "Disconnect phone": open camera connections for the event must close.</summary>
    public event Action<Guid>? Disconnected;

    /// <summary>Raised when a phone pairs with an event.</summary>
    public event Action<Guid>? Paired;

    /// <summary>Single-use pairing code for the QR (<c>/camera/pair/{code}</c>).</summary>
    public string CreatePairingCode(Guid eventId)
    {
        var now = _time.GetUtcNow();
        foreach (var (k, v) in _codes) if (v.Expires < now) _codes.TryRemove(k, out _);
        var code = Tokens.Base64Url(RandomNumberGenerator.GetBytes(16));
        _codes[code] = (eventId, now + PairingLifetime);
        return code;
    }

    /// <summary>Consumes a pairing code and signs the phone in. Returns the event id, or null if invalid/expired/used.</summary>
    public async Task<Guid?> RedeemAsync(string code, HttpContext ctx, CancellationToken ct)
    {
        // Every outcome is logged (support: "the phone page doesn't load"). Codes themselves are never logged.
        var who = ctx.Request.Headers.UserAgent.ToString();
        if (!Tokens.LooksLikeToken(code) || !_codes.TryRemove(code, out var entry))
        {
            _log.LogWarning("Phone pairing refused: unknown or already used code (scheme {Scheme}, {Agent})", ctx.Request.Scheme, who);
            return null;
        }
        if (entry.Expires < _time.GetUtcNow())
        {
            _log.LogWarning("Phone pairing refused: code expired (older than {Minutes} min)", PairingLifetime.TotalMinutes);
            return null;
        }
        var e = await _events.GetAsync(entry.EventId, ct);
        if (e is null || !CanStream(e.State))
        {
            _log.LogWarning("Phone pairing refused: event {EventId} is {State}", entry.EventId, e?.State.ToString() ?? "deleted");
            return null;
        }
        // D-121: a phone pairing again (its cookie is still for this event) replaces only itself.
        Guid? itself = TryReadCookie(ctx.Request.Cookies[CookieName], out var cookieEvent, out var oldAccess) && cookieEvent == e.Id ? oldAccess : null;
        var access = await _events.AddAccessAsync(e.Id, AccessKind.Camera, itself, MaxPhones, ct);
        WriteCookie(ctx, e.Id, access.Id);
        _log.LogInformation("Phone paired with event {EventId} over {Scheme} ({Agent})", e.Id, ctx.Request.Scheme, who);
        Paired?.Invoke(e.Id);
        return e.Id;
    }

    public async Task<CameraTicket?> AuthenticateAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!TryReadCookie(ctx.Request.Cookies[CookieName], out var eventId, out var accessId)) return null;
        var access = await _events.GetValidAccessAsync(accessId, ct);
        if (access is null || access.Kind != AccessKind.Camera || access.EventId != eventId) return null;
        var e = await _events.GetAsync(eventId, ct);
        if (e is null || !CanStream(e.State)) return null;
        return new CameraTicket(eventId, accessId, e);
    }

    /// <summary>FR-PHONE-06 "Disconnect phone": revokes the phone's access at once.</summary>
    public async Task DisconnectAsync(Guid eventId, CancellationToken ct = default)
    {
        await _events.RevokeAccessAsync(eventId, AccessKind.Camera, ct);
        Disconnected?.Invoke(eventId);
    }

    /// <summary>Phones may connect before and during an event, never after it has ended.</summary>
    public static bool CanStream(EventState s) => s is EventState.Draft or EventState.Scheduled or EventState.Live or EventState.Paused;

    private void WriteCookie(HttpContext ctx, Guid eventId, Guid accessId)
    {
        var expires = _time.GetUtcNow().Add(CookieLifetime);
        ctx.Response.Cookies.Append(CookieName, Protect(eventId, accessId, expires), new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Expires = expires,
            IsEssential = true,
        });
    }

    internal string Protect(Guid eventId, Guid accessId, DateTimeOffset expires)
    {
        Span<byte> buf = stackalloc byte[PayloadLength + 16];
        eventId.TryWriteBytes(buf[..16]);
        accessId.TryWriteBytes(buf.Slice(16, 16));
        BinaryPrimitives.WriteInt64BigEndian(buf.Slice(32, 8), expires.ToUnixTimeSeconds());
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_key, buf[..PayloadLength], mac);
        mac[..16].CopyTo(buf[PayloadLength..]);
        return Tokens.Base64Url(buf);
    }

    internal bool TryReadCookie(string? value, out Guid eventId, out Guid accessId)
    {
        eventId = accessId = Guid.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 100) return false;
        byte[] buf;
        try { buf = Tokens.FromBase64Url(value); }
        catch (FormatException) { return false; }
        if (buf.Length != PayloadLength + 16) return false;
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_key, buf.AsSpan(0, PayloadLength), mac);
        if (!CryptographicOperations.FixedTimeEquals(mac[..16], buf.AsSpan(PayloadLength, 16))) return false;
        if (DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(32, 8))) < _time.GetUtcNow()) return false;
        eventId = new Guid(buf.AsSpan(0, 16));
        accessId = new Guid(buf.AsSpan(16, 16));
        return true;
    }
}
