namespace EventStudio.Core.Events;

/// <summary>
/// What the live session needs from persistence. Implemented by EventService (Data); kept here so the
/// media layer does not depend on EF Core and can be tested with a fake.
/// </summary>
public interface ILiveEventStore
{
    Task<LiveEvent?> GetAsync(Guid eventId, CancellationToken ct = default);
    Task<LiveEvent?> GetOnAirAsync(CancellationToken ct = default);
    Task<LiveEvent> SetStateAsync(Guid eventId, EventState state, string actor, CancellationToken ct = default);
    Task<StreamSession> StartSessionAsync(StreamSession session, CancellationToken ct = default);
    Task EndSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task AddIncidentAsync(Incident incident, CancellationToken ct = default);
    Task UpsertRecordingAsync(Recording recording, CancellationToken ct = default);
    Task<IReadOnlyList<Recording>> GetRecordingsAsync(Guid eventId, CancellationToken ct = default);
}

/// <summary>Pushes event changes to open guest pages (SignalR in the web layer, FR-WEB-02).</summary>
public interface IGuestNotifier
{
    Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default);
}

public sealed class NullGuestNotifier : IGuestNotifier
{
    public static readonly NullGuestNotifier Instance = new();
    public Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default) => Task.CompletedTask;
}
