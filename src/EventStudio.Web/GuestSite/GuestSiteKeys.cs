using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EventStudio.Web.GuestSite;

/// <summary>The guest site (D-117): its address and the key the PC and its Worker share (the cloud upload key).</summary>
public sealed record GuestSiteTarget(Uri SiteUrl, string Key)
{
    /// <summary>e.g. https://watch.example.com — for CORS on the PC's video fallback.</summary>
    public string Origin => SiteUrl.GetLeftPart(UriPartial.Authority);

    /// <summary>From Settings: an https:// address and the upload key, else null (off).</summary>
    public static GuestSiteTarget? From(string? url, string? key) =>
        !string.IsNullOrWhiteSpace(key) && Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            ? new GuestSiteTarget(new Uri(u.GetLeftPart(UriPartial.Authority) + "/"), key)
            : null;
}

/// <summary>
/// D-117: keys shared with the guest site's Worker (tools/cloudflare/guest-worker.js), each made from the upload key for
/// one purpose so a leak of one says nothing about another: HMAC-SHA256(UTF-8 key, UTF-8 purpose).
/// </summary>
public static class GuestSiteKeys
{
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromHours(12);
    private const int TicketLength = 16 + 8 + 16;

    public static byte[] Derive(string key, string purpose) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(purpose));

    /// <summary>
    /// The guest site's ticket for this PC's video (guests there have no cookie for this PC): base64url of event id
    /// (16 bytes, as its hex) | expiry (Unix seconds, 8 bytes big-endian) | HMAC-SHA256 with the "media-ticket" key, first
    /// 16 bytes. Made by the Worker; <see cref="Create"/> is for tests.
    /// </summary>
    public static string Create(string key, Guid eventId, DateTimeOffset expires)
    {
        var buf = new byte[TicketLength];
        Convert.FromHexString(eventId.ToString("N")).CopyTo(buf, 0);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(16), expires.ToUnixTimeSeconds());
        HMACSHA256.HashData(Derive(key, "media-ticket"), buf.AsSpan(0, 24)).AsSpan(0, 16).CopyTo(buf.AsSpan(24));
        return Convert.ToBase64String(buf).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>True for an unexpired ticket for this event made with this key (SEC-04 for the guest site, D-117).</summary>
    public static bool Verify(string key, string? ticket, Guid eventId, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key) || ticket is null || ticket.Length is < 50 or > 60) return false;
        byte[] buf;
        try
        {
            var b = ticket.Replace('-', '+').Replace('_', '/');
            buf = Convert.FromBase64String(b + new string('=', (4 - b.Length % 4) % 4));
        }
        catch (FormatException) { return false; }
        if (buf.Length != TicketLength) return false;
        var mac = HMACSHA256.HashData(Derive(key, "media-ticket"), buf.AsSpan(0, 24)).AsSpan(0, 16);
        if (!CryptographicOperations.FixedTimeEquals(mac, buf.AsSpan(24))) return false;
        if (!buf.AsSpan(0, 16).SequenceEqual(Convert.FromHexString(eventId.ToString("N")))) return false;
        var expires = BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(16));
        return expires >= now.ToUnixTimeSeconds() && expires <= now.Add(TicketLifetime).ToUnixTimeSeconds() + 60;
    }
}
