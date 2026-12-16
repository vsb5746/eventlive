using System.Buffers.Binary;
using System.Security.Cryptography;
using EventStudio.Core.Security;

namespace EventStudio.Web.Guest;

/// <summary>
/// Contents of a guest's per-event access cookie. <paramref name="PinStamp"/> says which PIN the guest entered (D-124):
/// null when none was entered; otherwise <see cref="AccessCookie.PinStamp"/> of the PIN hash at the time.
/// </summary>
public sealed record AccessTicket(Guid EventId, Guid AccessId, byte[]? PinStamp, DateTimeOffset ExpiresAt)
{
    /// <summary>The guest entered the PIN this link has now (FR-EVT-04, SEC-05). False after any PIN change.</summary>
    public bool PinMatches(string? pinHash, AccessCookie cookie) =>
        PinStamp is not null && pinHash is not null && CryptographicOperations.FixedTimeEquals(PinStamp, cookie.PinStamp(pinHash));
}

/// <summary>
/// SEC-04 access cookie: one per event, named <c>es_{eventId}</c>, HttpOnly, SameSite=Lax, Secure on HTTPS.
/// Value = base64url(eventId | accessId | version 2 | expiry | PIN stamp (8) | HMAC-SHA256 truncated to 16 bytes).
/// The access row is re-checked against the database (with a short cache) on every use, so revoking a
/// link locks out existing cookies (FR-EVT-04). See DECISIONS D-018.
/// D-124: the PIN stamp is compared with the link's current PIN on every use, so adding or changing a PIN asks guests
/// already in for it. Cookies from before (flag byte 0/1, no stamp) are still read; their "PIN ok" is not trusted.
/// The same format is made by the guest site's Worker (protectCookie in guest-worker.js; shared cases, D-128).
/// </summary>
public sealed class AccessCookie(byte[] key, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private const int LegacyPayloadLength = 16 + 16 + 1 + 8;
    private const int PayloadLength = LegacyPayloadLength + StampLength;
    private const int StampLength = 8;
    private const byte Version2 = 2;

    public static string Name(Guid eventId) => "es_" + eventId.ToString("N");

    public string Protect(AccessTicket t)
    {
        Span<byte> buf = stackalloc byte[PayloadLength + 16];
        t.EventId.TryWriteBytes(buf[..16]);
        t.AccessId.TryWriteBytes(buf.Slice(16, 16));
        buf[32] = Version2;
        BinaryPrimitives.WriteInt64BigEndian(buf.Slice(33, 8), t.ExpiresAt.ToUnixTimeSeconds());
        if (t.PinStamp is { Length: StampLength } stamp) stamp.CopyTo(buf.Slice(LegacyPayloadLength, StampLength));
        else buf.Slice(LegacyPayloadLength, StampLength).Clear(); // all zero: no PIN entered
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
        var length = buf.Length - 16;
        if (length != PayloadLength && length != LegacyPayloadLength) return null;

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, buf.AsSpan(0, length), mac);
        if (!CryptographicOperations.FixedTimeEquals(mac[..16], buf.AsSpan(length, 16))) return null;
        if (length == PayloadLength && buf[32] != Version2) return null;

        // A legacy cookie's "PIN ok" (D-124) can't say which PIN: the guest is asked again if the link has one.
        byte[]? stamp = null;
        if (length == PayloadLength)
        {
            var s = buf.AsSpan(LegacyPayloadLength, StampLength);
            if (s.ContainsAnyExcept((byte)0)) stamp = s.ToArray();
        }
        var ticket = new AccessTicket(
            new Guid(buf.AsSpan(0, 16)),
            new Guid(buf.AsSpan(16, 16)),
            stamp,
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(33, 8))));
        if (ticket.EventId != expectedEventId || ticket.ExpiresAt < time.GetUtcNow()) return null;
        return ticket;
    }

    /// <summary>
    /// D-124: which PIN a guest entered, as 8 bytes of HMAC-SHA256(cookie key, "pin|" + the PIN's stored hash). A new PIN
    /// (even the same digits) has a new salt, so a new hash and a new stamp. Never all zero (that means "no PIN").
    /// </summary>
    public byte[] PinStamp(string pinHash)
    {
        var mac = HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes("pin|" + pinHash));
        var stamp = mac[..StampLength];
        if (!stamp.AsSpan().ContainsAnyExcept((byte)0)) stamp[0] = 1;
        return stamp;
    }

    /// <summary>Writes the cookie; <paramref name="pinHash"/> is the PIN the guest entered (null: none).</summary>
    public void Write(HttpContext ctx, Guid eventId, Guid accessId, string? pinHash)
    {
        var expires = time.GetUtcNow().Add(Lifetime);
        var stamp = pinHash is null ? null : PinStamp(pinHash);
        ctx.Response.Cookies.Append(Name(eventId), Protect(new AccessTicket(eventId, accessId, stamp, expires)), new CookieOptions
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
