using System.Collections.Concurrent;

namespace EventStudio.Web.Guest;

/// <summary>SEC-05: at most 5 wrong PINs per 10 minutes per IP + event, then a 10-minute lockout.</summary>
public sealed class PinAttemptLimiter(TimeProvider time)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public readonly List<DateTimeOffset> Failures = [];
        public DateTimeOffset? LockedUntil;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    private static string Key(string ip, Guid eventId) => ip + "|" + eventId.ToString("N");

    /// <summary>Returns when the caller may try again, or null if allowed now.</summary>
    public DateTimeOffset? LockedUntil(string ip, Guid eventId)
    {
        if (!_entries.TryGetValue(Key(ip, eventId), out var e)) return null;
        lock (e)
        {
            return e.LockedUntil is { } until && until > time.GetUtcNow() ? until : null;
        }
    }

    public void RecordFailure(string ip, Guid eventId)
    {
        var e = _entries.GetOrAdd(Key(ip, eventId), _ => new Entry());
        var now = time.GetUtcNow();
        lock (e)
        {
            e.Failures.RemoveAll(t => now - t > Window);
            e.Failures.Add(now);
            if (e.Failures.Count >= MaxFailures)
            {
                e.LockedUntil = now + Lockout;
                e.Failures.Clear();
            }
        }
        if (_entries.Count > 10_000) Prune(now);
    }

    public void RecordSuccess(string ip, Guid eventId) => _entries.TryRemove(Key(ip, eventId), out _);

    private void Prune(DateTimeOffset now)
    {
        foreach (var (k, e) in _entries)
        {
            lock (e)
            {
                if ((e.LockedUntil is null || e.LockedUntil < now) && e.Failures.All(t => now - t > Window)) _entries.TryRemove(k, out _);
            }
        }
    }
}
