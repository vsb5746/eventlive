namespace EventStudio.Core.Events;

/// <summary>A guest's browser session for one event (§11 <c>Viewers</c>, PRIV-01: minimum data).</summary>
public sealed class Viewer
{
    public Guid EventId { get; set; }
    /// <summary>Random id from the guest's <c>esv_</c> cookie (not linked to any identity).</summary>
    public string Id { get; set; } = "";
    public string? DisplayName { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public long WatchSeconds { get; set; }
    /// <summary>Keyed hash of the IP address (the IP itself is only in logs, ≤30 days — PRIV-01).</summary>
    public string? IpHash { get; set; }
    public string? UserAgentFamily { get; set; }
    /// <summary>FR-MOD-02: muted guests can watch but not post.</summary>
    public bool Muted { get; set; }
}

/// <summary>§11 <c>ChatMessages</c>. Text is stored already filtered (FR-MOD-03) and is plain text (SEC-07).</summary>
public sealed class ChatMessage
{
    public long Id { get; set; }
    public Guid EventId { get; set; }
    /// <summary>Null for messages posted as Host from the desktop app (FR-MOD-04).</summary>
    public string? ViewerId { get; set; }
    /// <summary>Name shown at the time of posting (guests can rename later).</summary>
    public string AuthorName { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime SentAtUtc { get; set; }
    public DateTime? DeletedAtUtc { get; set; }
    public bool IsHost { get; set; }
    public bool IsPinned { get; set; }
    /// <summary>D-117: the message's number in the event's room on the guest site; null for messages only on this PC.</summary>
    public long? CloudId { get; set; }
}

/// <summary>FR-EVT-09 post-event report.</summary>
public sealed record EventReport(
    Guid EventId,
    string Title,
    DateTime? FirstLiveUtc,
    DateTime? LastEndUtc,
    TimeSpan LiveDuration,
    int Sessions,
    int PeakViewers,
    int TotalViewers,
    TimeSpan TotalWatchTime,
    int ChatMessages,
    int Incidents,
    IReadOnlyList<Incident> IncidentList);
