using System.Collections.Concurrent;
using EventStudio.Data;

namespace EventStudio.Web.Engagement;

public enum JoinOutcome { Admitted, Full }

/// <summary>
/// Who is watching right now (FR-WEB-06), the viewer cap and "event full" (FR-NET-06, FR-WEB-08), watch time and
/// peak viewers for the report (FR-EVT-09). A viewer = one browser (esv cookie); several tabs count once.
/// </summary>
public sealed class ViewerTracker(EngagementStore store, EventService events, TimeProvider time)
{
    private sealed record Conn(Guid EventId, string ViewerId, DateTimeOffset Since);

    private readonly ConcurrentDictionary<string, Conn> _connections = new();
    private readonly ConcurrentDictionary<Guid, int> _room = new(); // D-117: guests in the event's room on the guest site
    private readonly object _gate = new();

    public IGuestBroadcaster Broadcaster { get; set; } = NullBroadcaster.Instance;

    /// <summary>Desktop status panel: (eventId, current viewers).</summary>
    public event Action<Guid, int>? CountChanged;

    public int Count(Guid eventId) =>
        _connections.Values.Where(c => c.EventId == eventId).Select(c => c.ViewerId).Distinct().Count() + _room.GetValueOrDefault(eventId);

    /// <summary>
    /// D-117: how many watch in the event's room on the guest site, and the most at once there (the room applies the
    /// viewer cap and keeps watch time itself).
    /// </summary>
    public async Task SetRoomCountAsync(Guid eventId, int count, int peak)
    {
        var old = _room.GetValueOrDefault(eventId);
        if (count == 0) _room.TryRemove(eventId, out _); else _room[eventId] = count;
        if (old != count) CountChanged?.Invoke(eventId, Count(eventId));
        try { await store.RecordPeakAsync(eventId, Math.Max(peak, Count(eventId))); }
        catch (Exception) { /* best effort */ }
    }

    /// <summary>Admits the connection unless the cap is reached (a viewer already watching in another tab is always admitted).</summary>
    public async Task<JoinOutcome> JoinAsync(string connectionId, Guid eventId, string viewerId, CancellationToken ct = default)
    {
        var e = await events.GetAsync(eventId, ct);
        int count;
        lock (_gate)
        {
            var current = _connections.Values.Where(c => c.EventId == eventId).Select(c => c.ViewerId).ToHashSet();
            if (e?.ViewerCap is { } cap && cap > 0 && !current.Contains(viewerId) && current.Count >= cap) return JoinOutcome.Full;
            _connections[connectionId] = new Conn(eventId, viewerId, time.GetUtcNow());
            current.Add(viewerId);
            count = current.Count;
        }
        await PublishCountAsync(eventId, count);
        return JoinOutcome.Admitted;
    }

    public async Task LeaveAsync(string connectionId)
    {
        if (!_connections.TryRemove(connectionId, out var c)) return;
        var seconds = (long)(time.GetUtcNow() - c.Since).TotalSeconds;
        try { await store.AddWatchTimeAsync(c.EventId, c.ViewerId, seconds); }
        catch (Exception) { /* report data is best effort */ }
        await PublishCountAsync(c.EventId, Count(c.EventId));
    }

    /// <summary>
    /// Saves watch time so far for everyone still connected (watch time is otherwise saved when a guest leaves),
    /// so a report built while guests are on the page is complete (FR-EVT-09).
    /// </summary>
    public async Task FlushWatchTimeAsync(Guid eventId)
    {
        var now = time.GetUtcNow();
        foreach (var (id, c) in _connections.Where(kv => kv.Value.EventId == eventId).ToList())
        {
            if (!_connections.TryUpdate(id, c with { Since = now }, c)) continue;
            try { await store.AddWatchTimeAsync(c.EventId, c.ViewerId, (long)(now - c.Since).TotalSeconds); }
            catch (Exception) { /* best effort */ }
        }
    }

    private async Task PublishCountAsync(Guid eventId, int count)
    {
        CountChanged?.Invoke(eventId, count);
        try
        {
            await store.RecordPeakAsync(eventId, count);
            await Broadcaster.ViewerCountAsync(eventId, count);
        }
        catch (Exception) { /* best effort */ }
    }
}
