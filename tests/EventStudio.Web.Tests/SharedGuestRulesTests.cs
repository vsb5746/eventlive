using System.Text.Json;
using EventStudio.Core.Security;
using EventStudio.Web.Engagement;
using EventStudio.Web.Guest;
using EventStudio.Web.GuestSite;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Web.Tests;

/// <summary>
/// D-128 (review 2026-12-16, D5): the guest rules are written twice, here and in the guest-site Worker. Both test suites
/// read the same cases (tests/shared/guest-rules.json; the Worker's side is tests/web/guest-rules.test.mjs), so the two
/// copies can't drift apart unnoticed.
/// </summary>
public class SharedGuestRulesTests
{
    private static readonly JsonElement C = Load();

    private static JsonElement Load()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "EventStudio.sln"))) root = root.Parent!;
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "shared", "guest-rules.json"))).RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Cases(string name) => C.GetProperty(name).EnumerateArray();

    [Fact]
    public void Names()
    {
        foreach (var c in Cases("names")) ChatService.CleanName(c[0].GetString()).Should().Be(c[1].GetString(), JsonSerializer.Serialize(c[0].GetString()));
    }

    [Fact]
    public void Chat_text()
    {
        foreach (var c in Cases("texts")) ChatService.CleanText(c[0].GetString()).Should().Be(c[1].GetString(), JsonSerializer.Serialize(c[0].GetString()));
    }

    [Fact]
    public void Word_filter()
    {
        foreach (var c in Cases("masks"))
            ChatService.Mask(c[0].GetString()!, [.. c[1].EnumerateArray().Select(w => w.GetString()!)]).Should().Be(c[2].GetString(), c[0].GetString());
    }

    [Fact]
    public void Private_links()
    {
        foreach (var c in Cases("links"))
        {
            var ok = Tokens.TrySplitLink(c[0].GetString()!, out var slug, out var token);
            (ok ? (slug, token) : default((string, string)?)).Should().Be(c[1].ValueKind == JsonValueKind.Null ? null : (c[1].GetString()!, c[2].GetString()!), c[0].GetString());
        }
    }

    [Fact]
    public void Pins()
    {
        foreach (var c in Cases("pins"))
        {
            bool verified;
            try { verified = PinHasher.Verify(c[0].GetString()!, c[1].GetString()!); }
            catch (FormatException) { verified = false; }
            verified.Should().Be(c[2].GetBoolean(), c[1].GetString());
        }
    }

    [Fact]
    public void The_access_cookie_and_the_PIN_stamp_are_the_same_bytes_as_on_the_guest_site()
    {
        var c = C.GetProperty("cookie");
        var key = Convert.FromHexString(c.GetProperty("keyHex").GetString()!);
        var eventId = Guid.ParseExact(c.GetProperty("eventId").GetString()!, "N");
        var accessId = Guid.ParseExact(c.GetProperty("accessId").GetString()!, "N");
        var expires = DateTimeOffset.Parse(c.GetProperty("expiresAtUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var time = new FakeTimeProvider(DateTimeOffset.Parse(c.GetProperty("nowUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        var cookie = new AccessCookie(key, time);
        string hashA = c.GetProperty("pinHashA").GetString()!, hashB = c.GetProperty("pinHashB").GetString()!;

        Convert.ToHexStringLower(cookie.PinStamp(hashA)).Should().Be(c.GetProperty("stampA").GetString());
        // The Worker writes the ids as hex; the PC as Guid bytes. Each reads the other's cookie: compare what they mean.
        var noPin = cookie.Unprotect(c.GetProperty("noPin").GetString(), WorkerGuid(eventId))!;
        noPin.Should().NotBeNull();
        noPin.AccessId.Should().Be(WorkerGuid(accessId));
        noPin.PinStamp.Should().BeNull();
        var withPin = cookie.Unprotect(c.GetProperty("withPinA").GetString(), WorkerGuid(eventId))!;
        withPin.PinMatches(hashA, cookie).Should().BeTrue();
        withPin.PinMatches(hashB, cookie).Should().BeFalse("another PIN");
        foreach (var legacy in new[] { "legacyPinOk", "legacyNoPin" })
        {
            var t = cookie.Unprotect(c.GetProperty(legacy).GetString(), WorkerGuid(eventId))!;
            t.Should().NotBeNull(legacy);
            t.PinMatches(hashA, cookie).Should().BeFalse("a cookie from before can't say which PIN");
        }
        // And the PC writes the very bytes the Worker writes.
        cookie.Protect(new AccessTicket(WorkerGuid(eventId), WorkerGuid(accessId), cookie.PinStamp(hashA), expires)).Should().Be(c.GetProperty("withPinA").GetString());
        cookie.Protect(new AccessTicket(WorkerGuid(eventId), WorkerGuid(accessId), null, expires)).Should().Be(c.GetProperty("noPin").GetString());
        time.Advance(expires - time.GetUtcNow() + TimeSpan.FromSeconds(1));
        cookie.Unprotect(c.GetProperty("withPinA").GetString(), WorkerGuid(eventId)).Should().BeNull("expired");
    }

    /// <summary>The Guid whose 16 bytes (Guid.TryWriteBytes) are this hex: the Worker writes the hex's bytes as they are.</summary>
    private static Guid WorkerGuid(Guid fromHex) => new(Convert.FromHexString(fromHex.ToString("N")));

    [Fact]
    public void Media_tickets_and_purpose_keys()
    {
        foreach (var t in Cases("tickets"))
        {
            GuestSiteKeys.Create(t.GetProperty("pcKey").GetString()!, Guid.ParseExact(t.GetProperty("eventId").GetString()!, "N"),
                DateTimeOffset.Parse(t.GetProperty("expiresAtUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
                .Should().Be(t.GetProperty("ticket").GetString());
        }
        foreach (var k in Cases("purposeKeys"))
            Convert.ToHexStringLower(GuestSiteKeys.Derive(k.GetProperty("pcKey").GetString()!, k.GetProperty("purpose").GetString()!)).Should().Be(k.GetProperty("keyHex").GetString());
    }

    [Fact]
    public void Players_reports()
    {
        var tracker = new GuestPlaybackTracker(new FakeTimeProvider());
        foreach (var c in Cases("beacons"))
        {
            var beacon = c.GetProperty("beacon").Deserialize<PlaybackBeacon>(GuestSnapshot.Json);
            tracker.Measure(Guid.NewGuid(), beacon).Should().Be(c.GetProperty("valid").GetBoolean(), c.GetProperty("beacon").GetRawText());
        }
    }
}
