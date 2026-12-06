using System.Collections.Concurrent;
using EventStudio.Core.Media;

namespace EventStudio.Web.Engagement;

/// <summary>
/// D-086: each guest page reports its player's state (D-085) so the phone's health light can say whether guests are
/// watching smoothly. Kept in memory per connection only; nothing is stored.
/// </summary>
public sealed class GuestPlaybackTracker(TimeProvider time)
{
    /// <summary>States a guest page reports; anything else is ignored.</summary>
    public static readonly string[] States = ["loading", "playing", "holding", "recovering", "fallback", "away"];

    /// <summary>A first load taking longer than this counts as buffering.</summary>
    public static readonly TimeSpan SlowLoading = TimeSpan.FromSeconds(8);

    private sealed record Report(Guid EventId, string State, DateTimeOffset At);
    private readonly ConcurrentDictionary<string, Report> _reports = new();

    public bool Set(string connectionId, Guid eventId, string? state)
    {
        if (state is null || !States.Contains(state)) return false;
        _reports.AddOrUpdate(connectionId, _ => new Report(eventId, state, time.GetUtcNow()),
            (_, old) => old.State == state && old.EventId == eventId ? old : new Report(eventId, state, time.GetUtcNow()));
        return true;
    }

    public void Remove(string connectionId) => _reports.TryRemove(connectionId, out _);

    public GuestPlayback Summary(Guid eventId)
    {
        var now = time.GetUtcNow();
        int watching = 0, buffering = 0;
        foreach (var r in _reports.Values)
        {
            if (r.EventId != eventId || r.State == "away") continue;
            watching++;
            if (r.State is "holding" or "recovering" or "fallback" || r.State == "loading" && now - r.At > SlowLoading) buffering++;
        }
        return new GuestPlayback(watching, buffering);
    }
}
