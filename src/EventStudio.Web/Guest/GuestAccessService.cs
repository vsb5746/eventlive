using System.Collections.Concurrent;
using EventStudio.Core.Events;
using EventStudio.Data;

namespace EventStudio.Web.Guest;

public enum AccessDecision
{
    /// <summary>No valid cookie (or revoked link): behave as if the event doesn't exist (404).</summary>
    None,
    /// <summary>Valid link but the PIN has not been entered yet.</summary>
    NeedsPin,
    Granted,
}

public sealed record AccessResult(AccessDecision Decision, LiveEvent? Event, EventAccess? Access);

/// <summary>
/// Decides what a guest request may see. Access rows are cached for 30 s to keep segment requests cheap,
/// and evicted immediately when EventService revokes a link or changes a PIN.
/// </summary>
public sealed class GuestAccessService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
    private readonly EventService _events;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, (EventAccess? Access, DateTimeOffset Until)> _accessCache = new();
    private readonly ConcurrentDictionary<Guid, (LiveEvent? Event, DateTimeOffset Until)> _eventCache = new();

    public GuestAccessService(EventService events, TimeProvider time)
    {
        _events = events;
        _time = time;
        Cookie = new AccessCookie(events.CookieKey, time);
        events.AccessRevoked += id => _accessCache.TryRemove(id, out _);
        events.EventChanged += id => _eventCache.TryRemove(id, out _);
    }

    public AccessCookie Cookie { get; }

    public async Task<LiveEvent?> GetEventAsync(Guid eventId, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_eventCache.TryGetValue(eventId, out var c) && c.Until > now) return c.Event;
        var e = await _events.GetAsync(eventId, ct);
        _eventCache[eventId] = (e, now + TimeSpan.FromSeconds(5));
        return e;
    }

    public async Task<AccessResult> CheckAsync(HttpContext ctx, Guid eventId, CancellationToken ct)
    {
        var ticket = Cookie.Unprotect(ctx.Request.Cookies[AccessCookie.Name(eventId)], eventId);
        if (ticket is null) return new(AccessDecision.None, null, null);

        var access = await GetAccessAsync(ticket.AccessId, ct);
        if (access is null || access.EventId != eventId) return new(AccessDecision.None, null, null);

        var e = await GetEventAsync(eventId, ct);
        if (e is null || e.State == EventState.Deleted) return new(AccessDecision.None, null, null);

        // D-124: the PIN the guest entered must be the link's PIN now (a PIN added or changed later asks again).
        if (access.HasPin && !ticket.PinMatches(access.PinHash, Cookie)) return new(AccessDecision.NeedsPin, e, access);
        return new(AccessDecision.Granted, e, access);
    }

    /// <summary>Same check, by slug (guest page routes).</summary>
    public async Task<AccessResult> CheckBySlugAsync(HttpContext ctx, string slug, CancellationToken ct)
    {
        var e = await _events.GetBySlugAsync(slug, ct);
        return e is null ? new(AccessDecision.None, null, null) : await CheckAsync(ctx, e.Id, ct);
    }

    private async Task<EventAccess?> GetAccessAsync(Guid accessId, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_accessCache.TryGetValue(accessId, out var c) && c.Until > now) return c.Access;
        var a = await _events.GetValidAccessAsync(accessId, ct);
        _accessCache[accessId] = (a, now + CacheFor);
        return a;
    }

    /// <summary>What the guest page shows (FR-WEB-02).</summary>
    public static string GuestState(LiveEvent e, DateTime nowUtc) => e.State switch
    {
        EventState.Draft or EventState.Scheduled => "before",
        EventState.Live => "live",
        EventState.Paused => "paused",
        EventState.Ended or EventState.Archived => e.IsReplayAvailable(nowUtc) ? "replay" : "ended",
        _ => "gone",
    };

    /// <summary>Video files are served only while live/paused or while the replay is available.</summary>
    public static bool MediaAllowed(LiveEvent e, DateTime nowUtc) =>
        EventStateMachine.IsOnAir(e.State) || e.IsReplayAvailable(nowUtc);
}
