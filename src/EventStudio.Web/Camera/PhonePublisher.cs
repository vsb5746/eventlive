using EventStudio.Core.Phone;

namespace EventStudio.Web.Camera;

/// <summary>
/// Which paired event's phones are sending video: one main and one backup phone (D-121); a new phone in a role replaces
/// the old one in it (FR-EVT-10). "Disconnect phone" drops them, and a phone can only end its own session (FR-PHONE-06).
/// D-133: another paired phone can't take a role while the phone in it is still sending video (two phones left on
/// "Main camera" would otherwise knock each other off every few seconds, as each reconnects).
/// </summary>
public sealed class PhonePublisher
{
    private readonly Lock _lock = new();
    private readonly Dictionary<CameraRole, (Guid EventId, string Session, Guid AccessId)> _current = [];

    public void Publishing(Guid eventId, string session, CameraRole role = CameraRole.Main, Guid accessId = default)
    {
        lock (_lock) _current[role] = (eventId, session, accessId);
    }

    /// <summary>
    /// D-133: may the phone paired as <paramref name="accessId"/> send as <paramref name="role"/>? Yes when the role is
    /// free, is this phone's own (a reconnect replaces its old session), belongs to another event, or its phone sends
    /// no video any more (gone, out of battery: a new phone replaces it, FR-EVT-10).
    /// </summary>
    public bool MayPublish(Guid eventId, Guid accessId, CameraRole role, bool roleSendingVideo)
    {
        lock (_lock)
            return !_current.TryGetValue(role, out var c) || c.EventId != eventId || c.AccessId == accessId || !roleSendingVideo;
    }

    /// <summary>The role of <paramref name="session"/> when it is this event's; null otherwise.</summary>
    public CameraRole? Owns(Guid eventId, string session)
    {
        lock (_lock)
            foreach (var (role, c) in _current)
                if (c.EventId == eventId && c.Session == session) return role;
        return null;
    }

    public bool IsFor(Guid eventId) { lock (_lock) return _current.Values.Any(c => c.EventId == eventId); }

    public void Ended(string session)
    {
        lock (_lock)
            foreach (var (role, c) in _current.ToList())
                if (c.Session == session) _current.Remove(role);
    }
}
