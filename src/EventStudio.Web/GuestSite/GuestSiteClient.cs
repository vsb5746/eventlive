using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EventStudio.Web.Engagement;

namespace EventStudio.Web.GuestSite;

/// <summary>D-117: what the PC reads from an event's room on the guest site (GET /pc/events/{id}/room).</summary>
public sealed record RoomState(long Now, int ViewerCount, int Peak, RoomState.PlaybackInfo Playback,
    IReadOnlyList<RoomState.Message> Messages, IReadOnlyList<RoomState.ViewerInfo> Viewers, IReadOnlyList<PlaybackBeacon> Beacons)
{
    public sealed record PlaybackInfo(int Watching, int Buffering);
    public sealed record Message(long Id, string Author, string Text, DateTime SentAtUtc, bool IsHost, string? Viewer, bool Deleted);
    public sealed record ViewerInfo(string Id, string? Name, bool Muted, DateTime FirstSeenUtc, DateTime LastSeenUtc, long WatchS,
        string? IpHash, string? Ua);
}

/// <summary>D-117: the guest site Worker's PC API (tools/cloudflare/guest-worker.js), with the shared key.</summary>
public sealed class GuestSiteClient(HttpClient http)
{
    public async Task PutEventAsync(GuestSiteTarget t, GuestSnapshot snapshot, CancellationToken ct) =>
        await SendAsync(t, HttpMethod.Put, $"/pc/events/{snapshot.Id}", Json(snapshot.ToJson()), ct);

    public async Task DeleteEventAsync(GuestSiteTarget t, Guid eventId, CancellationToken ct) =>
        await SendAsync(t, HttpMethod.Delete, $"/pc/events/{eventId:N}", null, ct);

    /// <summary>
    /// D-127: the events the guest site holds; null when it can't say (a guest Worker from before 0.21.0 answers 404).
    /// </summary>
    public async Task<IReadOnlyList<Guid>?> ListEventsAsync(GuestSiteTarget t, CancellationToken ct)
    {
        using var r = await SendAsync(t, HttpMethod.Get, "/pc/events", null, ct, allowNotFound: true);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        return [.. doc.RootElement.GetProperty("ids").EnumerateArray()
            .Select(x => Guid.TryParseExact(x.GetString(), "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];
    }

    /// <summary>A cover or the logo; null removes it.</summary>
    public async Task PutImageAsync(GuestSiteTarget t, string path, string? file, CancellationToken ct)
    {
        if (file is null) { await SendAsync(t, HttpMethod.Delete, path, null, ct); return; }
        var content = new ByteArrayContent(await File.ReadAllBytesAsync(file, ct));
        content.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg",
        });
        await SendAsync(t, HttpMethod.Put, path, content, ct);
    }

    public async Task PutBrandAsync(GuestSiteTarget t, string? businessName, CancellationToken ct) =>
        await SendAsync(t, HttpMethod.Put, "/pc/brand", Json(JsonSerializer.Serialize(new { businessName }, GuestSnapshot.Json)), ct);

    public async Task<RoomState> GetRoomAsync(GuestSiteTarget t, Guid eventId, long after, long since, CancellationToken ct)
    {
        using var r = await SendAsync(t, HttpMethod.Get, $"/pc/events/{eventId:N}/room?after={after}&since={since}", null, ct);
        return await r.Content.ReadFromJsonAsync<RoomState>(GuestSnapshot.Json, ct) ?? throw new InvalidDataException("Empty room state.");
    }

    /// <summary>FR-MOD-04: a host message; returns its number in the room.</summary>
    public async Task<long> PostHostAsync(GuestSiteTarget t, Guid eventId, string author, string text, CancellationToken ct)
    {
        using var r = await SendAsync(t, HttpMethod.Post, $"/pc/events/{eventId:N}/chat",
            Json(JsonSerializer.Serialize(new { author, text }, GuestSnapshot.Json)), ct);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("message").GetProperty("id").GetInt64();
    }

    /// <summary>FR-MOD-02/04: delete, pin (null unpins) or mute in the room.</summary>
    public async Task ModerateAsync(GuestSiteTarget t, Guid eventId, string action, object body, CancellationToken ct)
    {
        using var _ = await SendAsync(t, HttpMethod.Post, $"/pc/events/{eventId:N}/{action}", Json(JsonSerializer.Serialize(body, GuestSnapshot.Json)), ct,
            allowNotFound: true);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> SendAsync(GuestSiteTarget t, HttpMethod method, string path, HttpContent? content,
        CancellationToken ct, bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(t.SiteUrl, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t.Key);
        var r = await http.SendAsync(request, ct);
        if (r.IsSuccessStatusCode || allowNotFound && r.StatusCode == HttpStatusCode.NotFound) return r;
        r.Dispose();
        throw new HttpRequestException(r.StatusCode == HttpStatusCode.Unauthorized
            ? "the guest site refused the key (is PC_KEY the same as the cloud upload key?)"
            : $"the guest site answered {(int)r.StatusCode} to {method} {path.Split('?')[0]}", null, r.StatusCode);
    }
}
