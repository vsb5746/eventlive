using System.Text.Json;
using EventStudio.Core.Events;

namespace EventStudio.Web.GuestSite;

/// <summary>
/// D-117: an event as the guest site needs it, published by the PC (PUT /pc/events/{id}). Only what guests see, plus
/// the link and PIN hashes (never the links or PINs themselves, SEC-03/D-016). Client name, phone, email, venue and notes
/// stay on the PC.
/// </summary>
public sealed record GuestSnapshot(
    string Id, string Slug, string Title, string Type, DateTime StartsAtUtc, string TimeZoneId, int DurationMin,
    string? HostMessage, string Accent, bool HasCover, string State, DateTime? ReplayUntil, DateTime? CloudUntil,
    string? CloudMediaUrl, string? PcMediaUrl, GuestSnapshot.ChatInfo Chat, bool ShowViewerCount, int ViewerCap,
    IReadOnlyList<string> Words, IReadOnlyList<GuestSnapshot.AccessInfo> Access, DateTime? DataUntil = null)
{
    // DataUntil (D-129): after this the guest site removes the event's chat, viewers and players' reports, as the PC's
    // RetentionService does here (PRIV-03): when the replay expires, whether or not a replay is offered. Null: kept.

    public sealed record ChatInfo(bool Enabled, int SlowModeSec);
    public sealed record AccessInfo(string Id, string TokenHash, string? PinHash, bool Revoked, string Kind);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>"No end" for a replay kept until deleted.</summary>
    private static readonly DateTime Forever = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <param name="links">The event's links that work now (view links only; revoked ones are left out).</param>
    /// <param name="pcOrigin">This PC's public address (https://live.example.com), for the video fallback; null: none.</param>
    /// <param name="cloudMediaUrl">The cloud playlist while guests should use it (D-065), else null.</param>
    /// <param name="cloudUntil">When the cloud copy of a finished event goes (bucket lifecycle); null while on air.</param>
    public static GuestSnapshot Build(LiveEvent e, IEnumerable<EventAccess> links, string? pcOrigin, string localMediaPath,
        string? cloudMediaUrl, DateTime? cloudUntil, IReadOnlyList<string> words)
    {
        var replayUntil = e.State is EventState.Ended or EventState.Archived && e.ReplayEnabled ? e.ReplayExpiresAtUtc ?? Forever : (DateTime?)null;
        return new GuestSnapshot(
            e.Id.ToString("N"), e.Slug, e.Title, e.Type.ToString(), e.StartsAtUtc, e.TimeZoneId, e.DurationMin, e.HostMessage,
            e.AccentColor, e.CoverPath is not null, e.State.ToString(), replayUntil, cloudUntil, cloudMediaUrl,
            pcOrigin is null ? null : pcOrigin.TrimEnd('/') + localMediaPath,
            new ChatInfo(e.ChatEnabled, e.SlowModeSec), e.ShowViewerCount, e.ViewerCap ?? 0,
            [.. words.Select(w => w.Trim()).Where(w => w.Length > 0)],
            [.. links.Where(a => a.Kind == AccessKind.View && a.RevokedAtUtc is null)
                .Select(a => new AccessInfo(a.Id.ToString("N"), a.TokenHash, a.PinHash, false, "View"))],
            e.State is EventState.Ended or EventState.Archived ? e.ReplayExpiresAtUtc : null);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
