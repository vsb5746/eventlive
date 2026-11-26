using System.Security.Cryptography;
using System.Text;

namespace EventStudio.Core.Security;

/// <summary>
/// Private-link tokens (FR-EVT-03, SEC-03). A token is derived from a secret key and the access-row id:
/// <c>base64url(HMAC-SHA256(key, "view:" + accessId)[0..16])</c> = 128 bits, 22 characters.
/// The database stores only SHA-256(token), so a stolen database alone reveals no links, while the
/// operator can still re-display a link (re-derive it with the key). See DECISIONS D-016.
/// </summary>
public static class Tokens
{
    public const int TokenLength = 22;

    public static string Derive(ReadOnlySpan<byte> key, string purpose, Guid id)
    {
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}:{id:N}"), mac);
        return Base64Url(mac[..16]);
    }

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool HashEquals(string token, string expectedHashHex)
    {
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        byte[] expected;
        try { expected = Convert.FromHexString(expectedHashHex); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool LooksLikeToken(ReadOnlySpan<char> s)
    {
        if (s.Length != TokenLength) return false;
        foreach (var c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        }
        return true;
    }

    /// <summary>Splits <c>{slug}-{token}</c> from the private link path segment.</summary>
    public static bool TrySplitLink(string slugAndToken, out string slug, out string token)
    {
        slug = token = "";
        var n = slugAndToken.Length;
        if (n < TokenLength + 2 || slugAndToken[n - TokenLength - 1] != '-') return false;
        var t = slugAndToken.AsSpan(n - TokenLength);
        if (!LooksLikeToken(t)) return false;
        slug = slugAndToken[..(n - TokenLength - 1)];
        token = t.ToString();
        return slug.Length > 0;
    }

    public static string Base64Url(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
        return Convert.FromBase64String(b);
    }
}

/// <summary>FR-EVT-03 optional 4–8 digit PIN, stored as PBKDF2-SHA256 (brute force is limited by SEC-05).</summary>
public static class PinHasher
{
    private const int Iterations = 100_000;

    public static bool IsValidPin(string? pin) =>
        pin is { Length: >= 4 and <= 8 } && pin.All(char.IsAsciiDigit);

    public static string Hash(string pin)
    {
        if (!IsValidPin(pin)) throw new ArgumentException("PIN must be 4–8 digits.", nameof(pin));
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string pin, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iter)) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(pin, salt, iter, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>AES-GCM for small secrets that must be readable again (e.g. the PIN shown in "Copy invite").</summary>
public static class SecretBox
{
    public static string Encrypt(ReadOnlySpan<byte> key, string plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes(plaintext);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, pt, ct, tag);
        return Tokens.Base64Url([.. nonce, .. tag, .. ct]);
    }

    public static string? Decrypt(ReadOnlySpan<byte> key, string? box)
    {
        if (string.IsNullOrEmpty(box)) return null;
        try
        {
            var all = Tokens.FromBase64Url(box);
            var pt = new byte[all.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), pt);
            return Encoding.UTF8.GetString(pt);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}
