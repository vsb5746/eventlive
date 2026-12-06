using EventStudio.Core.Events;
using EventStudio.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Engagement;

/// <summary>
/// D-088: writes what guests actually see to the log — once a minute while an event is on air, and a final summary
/// after it ends — so the cloud log copies (D-079) show real playback numbers. One line, never one per guest.
/// </summary>
public sealed class GuestQualityLog(GuestPlaybackTracker playback, EventService events, TimeProvider time, ILogger<GuestQualityLog> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<Guid, PlaybackQuality> _last = [];
    private readonly HashSet<Guid> _ended = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await TickAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Guest playback summary skipped"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One pass: a line per on-air event; a final line (then forgotten) one pass after an event went off air,
    /// so the guests' last reports are in.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        foreach (var id in playback.MeasuredEvents())
        {
            var e = await events.GetAsync(id, ct).ConfigureAwait(false);
            var q = playback.Quality(id);
            if (e is not null && EventStateMachine.IsOnAir(e.State))
            {
                _ended.Remove(id);
                logger.LogInformation("Guest playback: {Summary}",
                    GuestPlaybackTracker.Describe(playback.Summary(id), q, _last.GetValueOrDefault(id)));
                _last[id] = q;
                continue;
            }
            if (_ended.Add(id) && e is not null) continue; // wait one pass for the last reports
            logger.LogInformation("Guest playback for \"{Title}\", whole event: {Summary}", e?.Title ?? id.ToString(),
                GuestPlaybackTracker.Describe(null, q));
            playback.Forget(id);
            _last.Remove(id);
            _ended.Remove(id);
        }
    }
}
