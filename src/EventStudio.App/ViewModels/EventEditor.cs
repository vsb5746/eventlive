using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using EventStudio.Core.Events;

namespace EventStudio.App.ViewModels;

/// <summary>Editable copy of an event's fields (FR-EVT-01). Date/time are edited in the event's time zone (NFR-11).</summary>
public sealed partial class EventEditor : ObservableObject
{
    public static readonly IReadOnlyList<string> CommonTimeZones =
    [
        "Australia/Sydney", "Australia/Melbourne", "Australia/Brisbane", "Australia/Adelaide", "Australia/Darwin",
        "Australia/Perth", "Australia/Hobart", "Pacific/Auckland", "Asia/Singapore", "Asia/Kolkata", "Europe/London", "America/New_York",
    ];

    public Guid? Id { get; private set; }
    public bool IsNew => Id is null;

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial EventType Type { get; set; } = EventType.Birthday;
    [ObservableProperty] public partial DateTime? Date { get; set; } = DateTime.Today.AddDays(7);
    [ObservableProperty] public partial string Time { get; set; } = "18:00";
    [ObservableProperty] public partial string TimeZoneId { get; set; } = EventText.SystemIanaZoneId();
    [ObservableProperty] public partial int DurationMin { get; set; } = 180;
    [ObservableProperty] public partial string? ClientName { get; set; }
    [ObservableProperty] public partial string? ClientPhone { get; set; }
    [ObservableProperty] public partial string? ClientEmail { get; set; }
    [ObservableProperty] public partial string? VenueName { get; set; }
    [ObservableProperty] public partial string? VenueAddress { get; set; }
    [ObservableProperty] public partial string? HostMessage { get; set; }
    [ObservableProperty] public partial string AccentColor { get; set; } = "#E0457B";
    [ObservableProperty] public partial int ExpectedViewers { get; set; } = 20;
    [ObservableProperty] public partial bool ShowViewerCount { get; set; } = true;
    [ObservableProperty] public partial bool ReplayEnabled { get; set; } = true;
    [ObservableProperty] public partial ReplayExpiry ReplayExpiry { get; set; } = ReplayExpiry.Days30;
    [ObservableProperty] public partial string? Notes { get; set; }
    /// <summary>FR-NET-06 viewer cap; empty = no limit.</summary>
    [ObservableProperty] public partial string ViewerCap { get; set; } = "";
    [ObservableProperty] public partial bool ChatEnabled { get; set; } = true;
    [ObservableProperty] public partial int SlowModeSec { get; set; }

    public static EventEditor ForNew() => new();

    public static EventEditor From(LiveEvent e)
    {
        var local = EventText.ToLocal(e.StartsAtUtc, e.TimeZoneId);
        return new EventEditor
        {
            Id = e.Id,
            Title = e.Title,
            Type = e.Type,
            Date = local.Date,
            Time = local.ToString("HH:mm", CultureInfo.InvariantCulture),
            TimeZoneId = e.TimeZoneId,
            DurationMin = e.DurationMin,
            ClientName = e.ClientName,
            ClientPhone = e.ClientPhone,
            ClientEmail = e.ClientEmail,
            VenueName = e.VenueName,
            VenueAddress = e.VenueAddress,
            HostMessage = e.HostMessage,
            AccentColor = e.AccentColor,
            ExpectedViewers = e.ExpectedViewers,
            ShowViewerCount = e.ShowViewerCount,
            ReplayEnabled = e.ReplayEnabled,
            ReplayExpiry = e.ReplayExpiry,
            Notes = e.Notes,
            ViewerCap = e.ViewerCap?.ToString(CultureInfo.InvariantCulture) ?? "",
            ChatEnabled = e.ChatEnabled,
            SlowModeSec = e.SlowModeSec,
        };
    }

    /// <summary>Builds the entity; throws ArgumentException with a plain-language message on bad input.</summary>
    public LiveEvent ToEvent()
    {
        if (Date is null) throw new ArgumentException("Please choose the event date.");
        if (!TimeSpan.TryParseExact(Time.Trim(), ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out var t) || t.TotalHours >= 24)
            throw new ArgumentException("Please enter the start time like 18:30 (24-hour clock).");
        var local = Date.Value.Date + t;
        int? cap = null;
        if (!string.IsNullOrWhiteSpace(ViewerCap))
        {
            if (!int.TryParse(ViewerCap.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) || c < 1)
                throw new ArgumentException("Viewer limit must be a whole number (or empty for no limit).");
            cap = c;
        }
        return new LiveEvent
        {
            Id = Id ?? Guid.Empty,
            Title = Title,
            Type = Type,
            StartsAtUtc = EventText.ToUtc(local, TimeZoneId),
            TimeZoneId = TimeZoneId,
            DurationMin = DurationMin,
            ClientName = Blank(ClientName),
            ClientPhone = Blank(ClientPhone),
            ClientEmail = Blank(ClientEmail),
            VenueName = Blank(VenueName),
            VenueAddress = Blank(VenueAddress),
            HostMessage = Blank(HostMessage),
            AccentColor = AccentColor.Trim(),
            ExpectedViewers = ExpectedViewers,
            ShowViewerCount = ShowViewerCount,
            ReplayEnabled = ReplayEnabled,
            ReplayExpiry = ReplayExpiry,
            Notes = Blank(Notes),
            ViewerCap = cap,
            ChatEnabled = ChatEnabled,
            SlowModeSec = SlowModeSec,
        };
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>A row in the events list.</summary>
public sealed record EventRow(LiveEvent Event)
{
    public string Title => Event.Title;
    public string When => EventText.FormatWhen(Event);
    public string StateLabel => Event.State switch
    {
        EventState.Draft => "Draft",
        EventState.Scheduled => "Upcoming",
        EventState.Live => "● LIVE",
        EventState.Paused => "Paused",
        EventState.Ended => Event.IsReplayAvailable(DateTime.UtcNow) ? "Ended · replay on" : "Ended",
        EventState.Archived => "Archived",
        _ => Event.State.ToString(),
    };
    public bool IsLive => EventStateMachine.IsOnAir(Event.State);

    /// <summary>For the card colour strip: live / upcoming / past.</summary>
    public string Kind => Event.State switch
    {
        EventState.Live or EventState.Paused => "live",
        EventState.Draft or EventState.Scheduled => "upcoming",
        _ => "past",
    };

    public string Day => EventText.ToLocal(Event.StartsAtUtc, Event.TimeZoneId).ToString("dd", System.Globalization.CultureInfo.CurrentCulture);
    public string Month => EventText.ToLocal(Event.StartsAtUtc, Event.TimeZoneId).ToString("MMM", System.Globalization.CultureInfo.CurrentCulture).ToUpperInvariant();
}
