using System.Buffers.Binary;
using System.Security.Cryptography;
using EventStudio.Core.Security;

namespace EventStudio.Web.Guest;

/// <summary>Contents of a guest's per-event access cookie.</summary>
public sealed record AccessTicket(Guid EventId, Guid AccessId, bool PinOk, DateTimeOffset ExpiresAt);

/// <summary>
/// SEC-04 access cookie: one per event, named <c>es_{eventId}</c>, HttpOnly, SameSite=Lax, Secure on HTTPS.
/// Value = base64url(eventId | accessId | flags | expiry | HMAC-SHA256 truncated to 16 bytes).
/// The access row is re-checked against the database (with a short cache) on every use, so revoking a
/// link locks out existing cookies (FR-EVT-04). See DECISIONS D-018.
/// </summary>
public sealed class AccessCookie(byte[] key, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private const int PayloadLength = 16 + 16 + 1 + 8;

    public static string Name(Guid eventId) => "es_" + eventId.ToString("N");

    public string Protect(AccessTicket t)
    {
        Span<byte> buf = stackalloc byte[PayloadLength + 16];
        t.EventId.TryWriteBytes(buf[..16]);
        t.AccessId.TryWriteBytes(buf.Slice(16, 16));
        buf[32] = (byte)(t.PinOk ? 1 : 0);
        BinaryPrimitives.WriteInt64BigEndian(buf.Slice(33, 8), t.ExpiresAt.ToUnixTimeSeconds());
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, buf[..PayloadLength], mac);
        mac[..16].CopyTo(buf[PayloadLength..]);
        return Tokens.Base64Url(buf);
    }

    public AccessTicket? Unprotect(string? value, Guid expectedEventId)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 100) return null;
        byte[] buf;
        try { buf = Tokens.FromBase64Url(value); }
        catch (FormatException) { return null; }
        if (buf.Length != PayloadLength + 16) return null;

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, buf.AsSpan(0, PayloadLength), mac);
        if (!CryptographicOperations.FixedTimeEquals(mac[..16], buf.AsSpan(PayloadLength, 16))) return null;

        var ticket = new AccessTicket(
            new Guid(buf.AsSpan(0, 16)),
            new Guid(buf.AsSpan(16, 16)),
            buf[32] == 1,
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(33, 8))));
        if (ticket.EventId != expectedEventId || ticket.ExpiresAt < time.GetUtcNow()) return null;
        return ticket;
    }

    public void Write(HttpContext ctx, Guid eventId, Guid accessId, bool pinOk)
    {
        var expires = time.GetUtcNow().Add(Lifetime);
        ctx.Response.Cookies.Append(Name(eventId), Protect(new AccessTicket(eventId, accessId, pinOk, expires)), new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = expires,
            IsEssential = true,
        });
    }
}
