namespace EventStudio.Core.Events;

/// <summary>FR-EVT-02.</summary>
public enum EventState
{
    Draft,
    Scheduled,
    Live,
    Paused,
    Ended,
    Archived,
    Deleted,
}

/// <summary>Allowed transitions for FR-EVT-02. Pure logic; persistence/logging is done by EventService.</summary>
public static class EventStateMachine
{
    private static readonly Dictionary<EventState, EventState[]> Allowed = new()
    {
        [EventState.Draft] = [EventState.Scheduled, EventState.Live, EventState.Deleted],
        [EventState.Scheduled] = [EventState.Draft, EventState.Live, EventState.Deleted],
        [EventState.Live] = [EventState.Paused, EventState.Ended],
        [EventState.Paused] = [EventState.Live, EventState.Ended],
        [EventState.Ended] = [EventState.Archived, EventState.Deleted],
        [EventState.Archived] = [EventState.Ended, EventState.Deleted],
        [EventState.Deleted] = [],
    };

    public static bool CanTransition(EventState from, EventState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static EventState Transition(EventState from, EventState to) =>
        CanTransition(from, to)
            ? to
            : throw new InvalidOperationException($"Event cannot move from {from} to {to}.");

    /// <summary>Live or paused events count as "on air" for the one-live-event rule (FR-EVT-10).</summary>
    public static bool IsOnAir(EventState state) => state is EventState.Live or EventState.Paused;
}
