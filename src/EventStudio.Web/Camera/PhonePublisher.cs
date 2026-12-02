namespace EventStudio.Web.Camera;

/// <summary>
/// Which paired event's phone is sending video (one phone at a time: a new one replaces the old, FR-EVT-10), so
/// "Disconnect phone" drops that phone's video and a phone can only end its own session (FR-PHONE-06).
/// </summary>
public sealed class PhonePublisher
{
    private readonly Lock _lock = new();
    private (Guid EventId, string Session)? _current;

    public void Publishing(Guid eventId, string session) { lock (_lock) _current = (eventId, session); }

    public bool Owns(Guid eventId, string session) { lock (_lock) return _current is { } c && c.EventId == eventId && c.Session == session; }

    public bool IsFor(Guid eventId) { lock (_lock) return _current?.EventId == eventId; }

    public void Ended(string session) { lock (_lock) if (_current?.Session == session) _current = null; }
}
