namespace EventStudio.Core.Events;

public enum EventType { Birthday, Wedding, Anniversary, Corporate, Other }

/// <summary>View = guest link; Download = replay download; Camera = paired phone camera (FR-PHONE-01, stored as text).</summary>
public enum AccessKind { View, Download, Camera }

public enum ReplayExpiry { Never = 0, Days7 = 7, Days30 = 30, Days90 = 90 }

/// <summary>An event (§11 <c>Events</c> table, FR-EVT-01). Times are UTC (NFR-11).</summary>
public sealed class LiveEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public EventType Type { get; set; } = EventType.Other;
    public DateTime StartsAtUtc { get; set; }
    /// <summary>IANA time zone id, e.g. <c>Australia/Sydney</c>.</summary>
    public string TimeZoneId { get; set; } = "Australia/Sydney";
    public int DurationMin { get; set; } = 180;
    public EventState State { get; set; } = EventState.Draft;
    public string? ClientName { get; set; }
    public string? ClientPhone { get; set; }
    public string? ClientEmail { get; set; }
    public string? VenueName { get; set; }
    public string? VenueAddress { get; set; }
    public string? HostMessage { get; set; }
    /// <summary>CSS hex colour, e.g. <c>#E0457B</c>.</summary>
    public string AccentColor { get; set; } = "#E0457B";
    /// <summary>File name inside the event's assets folder, or null.</summary>
    public string? CoverPath { get; set; }
    public int ExpectedViewers { get; set; } = 20;
    /// <summary>FR-NET-06 cap; null = no cap (M2 enforces it).</summary>
    public int? ViewerCap { get; set; }
    public bool ShowViewerCount { get; set; } = true;
    public bool ChatEnabled { get; set; } = true;
    public int SlowModeSec { get; set; }
    public bool ReplayEnabled { get; set; } = true;
    public ReplayExpiry ReplayExpiry { get; set; } = ReplayExpiry.Days30;
    /// <summary>Set when the event ends: end time + <see cref="ReplayExpiry"/>.</summary>
    public DateTime? ReplayExpiresAtUtc { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsReplayAvailable(DateTime nowUtc) =>
        State is EventState.Ended or EventState.Archived && ReplayEnabled &&
        (ReplayExpiresAtUtc is null || ReplayExpiresAtUtc > nowUtc);
}

/// <summary>A private link (+ optional PIN) for an event (§11 <c>EventAccess</c>, FR-EVT-03/04, SEC-03).</summary>
public sealed class EventAccess
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public AccessKind Kind { get; set; } = AccessKind.View;
    /// <summary>SHA-256 of the URL token (hex). The token itself is never stored.</summary>
    public string TokenHash { get; set; } = "";
    public string? PinHash { get; set; }
    /// <summary>The PIN encrypted with the app key, so "Copy invite" can include it (D-017).</summary>
    public string? PinProtected { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }

    public bool HasPin => PinHash is not null;
}

public sealed class StreamSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public string Mode { get; set; } = "AllInOne";
    public string Preset { get; set; } = "";
    public string Encoder { get; set; } = "";
    public string Device { get; set; } = "";
    public int Incidents { get; set; }
    /// <summary>Highest number of guests watching at once during this session (FR-EVT-09).</summary>
    public int PeakViewers { get; set; }
}

public enum IncidentType { FfmpegCrash, DeviceLost, SrtDrop, DiskLow, Other }

public sealed class Incident
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public IncidentType Type { get; set; }
    public string? Detail { get; set; }
}

public enum RecordingLocation { Local, Venue, Uploaded }

public sealed class Recording
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public double? DurationSec { get; set; }
    public bool Finalized { get; set; }
    public RecordingLocation Location { get; set; } = RecordingLocation.Local;
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string Actor { get; set; } = "Operator";
    public string Action { get; set; } = "";
    public Guid? EntityId { get; set; }
    public string? Detail { get; set; }
}
