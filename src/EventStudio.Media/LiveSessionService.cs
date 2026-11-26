using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media;

/// <summary>
/// Orchestrates Go Live / End for one event at a time (§10.3 LiveSessionService, FR-LIVE-02, FR-EVT-10):
/// pipeline + event state + stream session + guest notifications + master finalisation (FR-REC-02).
/// </summary>
public sealed class LiveSessionService(
    ILiveEventStore store,
    LivePipelineRunner runner,
    FfmpegLocator locator,
    AppPaths paths,
    ILogger<LiveSessionService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StreamSession? _session;

    /// <summary>Set once the web server is up (it starts after the desktop host).</summary>
    public IGuestNotifier Notifier { get; set; } = NullGuestNotifier.Instance;

    public Guid? LiveEventId { get; private set; }
    public bool IsStreaming => runner.IsRunning;

    /// <summary>The pipeline stopped without the operator asking (crash, camera unplugged…).</summary>
    public event Action<Guid, string>? PipelineFailed;

    /// <summary>Finalising the master finished (true) or failed (false).</summary>
    public event Action<Guid, bool>? MasterFinalised;

    /// <summary>
    /// Goes live with <paramref name="eventId"/>. If the event is already Live (app restarted or FFmpeg died),
    /// the stream resumes into the same playlist with a discontinuity (FR-LIVE-07, FR-OPS-04).
    /// </summary>
    public async Task<FfmpegCommand> GoLiveAsync(Guid eventId, StreamProfile profile, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (runner.IsRunning) throw new InvalidOperationException("Already streaming. End the current stream first.");
            var e = await store.GetAsync(eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
            var resuming = EventStateMachine.IsOnAir(e.State);
            if (!resuming && !EventStateMachine.CanTransition(e.State, EventState.Live))
            {
                throw new InvalidOperationException(e.State is EventState.Ended or EventState.Archived
                    ? "This event has ended. Duplicate it to stream again."
                    : $"This event can't go live from state {e.State}.");
            }
            if (!resuming && await store.GetOnAirAsync(ct) is { } other && other.Id != eventId)
            {
                throw new InvalidOperationException($"\"{other.Title}\" is still live. End it before going live with another event.");
            }

            var folder = AppPaths.Folder(eventId);
            runner.Exited -= OnExited;
            runner.Exited += OnExited;
            var cmd = runner.Start(folder, profile, freshPlaylist: false, continuePlaylist: true);

            if (!resuming) await store.SetStateAsync(eventId, EventState.Live, "Operator", ct);
            _session = await store.StartSessionAsync(new StreamSession
            {
                EventId = eventId,
                Mode = "AllInOne",
                Preset = profile.Preset.ToString(),
                Encoder = profile.Encoder.ToString(),
                Device = profile.Source.Kind == SourceKind.DirectShow ? profile.Source.VideoDevice ?? "" : profile.Source.Kind.ToString(),
            }, ct);
            LiveEventId = eventId;
            logger.LogInformation("{Action} event {EventId}", resuming ? "Resumed" : "Went live with", eventId);

            // Tell open guest pages once there is something to play.
            _ = NotifyWhenPlayableAsync(eventId, cmd.HlsPlaylistPath!);
            return cmd;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// FR-LIVE-06 Be Right Back: guests see an overlay; the stream keeps running (a slate in the video itself is v2).
    /// </summary>
    public async Task SetPausedAsync(bool paused, CancellationToken ct = default)
    {
        var eventId = LiveEventId ?? throw new InvalidOperationException("Nothing is live.");
        var e = await store.GetAsync(eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
        var target = paused ? EventState.Paused : EventState.Live;
        if (e.State == target) return;
        await store.SetStateAsync(eventId, target, "Operator", ct);
        await SafeNotify(eventId, target);
    }

    private async Task NotifyWhenPlayableAsync(Guid eventId, string playlist)
    {
        for (var i = 0; i < 60 && runner.IsRunning; i++)
        {
            if (File.Exists(playlist) && (await ReadShared(playlist)).Contains(".ts", StringComparison.Ordinal)) break;
            await Task.Delay(500);
        }
        await SafeNotify(eventId, EventState.Live);
    }

    /// <summary>
    /// FR-LIVE-02 End: stop FFmpeg (playlist gets #EXT-X-ENDLIST → becomes the replay), mark Ended,
    /// tell guests, then finalise master recordings in the background (returned task).
    /// </summary>
    public async Task<Task> EndAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        Guid eventId;
        try
        {
            eventId = LiveEventId ?? (await store.GetOnAirAsync(ct))?.Id ?? throw new InvalidOperationException("Nothing is live.");
            runner.Exited -= OnExited;
            await runner.StopAsync();
            await HlsPlaylist.EnsureEndedAsync(Path.Combine(paths.EventLiveDir(eventId), PipelineBuilder.PlaylistName), ct);

            var e = await store.GetAsync(eventId, ct);
            if (e is not null && EventStateMachine.IsOnAir(e.State)) await store.SetStateAsync(eventId, EventState.Ended, "Operator", ct);
            if (_session is not null) await store.EndSessionAsync(_session.Id, ct);
            _session = null;
            LiveEventId = null;
        }
        finally
        {
            _gate.Release();
        }

        await SafeNotify(eventId, EventState.Ended);
        return Task.Run(() => FinaliseMastersAsync(eventId, CancellationToken.None), CancellationToken.None);
    }

    /// <summary>FR-REC-02: remux each fragmented master into a normal MP4 with <c>+faststart</c>.</summary>
    public async Task FinaliseMastersAsync(Guid eventId, CancellationToken ct)
    {
        var ok = true;
        var dir = paths.EventMasterDir(eventId);
        if (!Directory.Exists(dir)) return;
        var known = (await store.GetRecordingsAsync(eventId, ct)).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        var exe = locator.RequireFfmpeg();

        foreach (var file in Directory.EnumerateFiles(dir, "master_*.mp4").Order())
        {
            if (file.EndsWith(".finalising.mp4", StringComparison.Ordinal)) continue;
            if (known.TryGetValue(file, out var rec) && rec.Finalized) continue;

            var tmp = Path.ChangeExtension(file, ".finalising.mp4");
            var cmd = PipelineBuilder.BuildFinaliseMaster(file, tmp);
            var r = await FfmpegRunner.RunAsync(exe, cmd.Arguments, TimeSpan.FromHours(1), ct);
            if (r.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, file, overwrite: true);
                var duration = await ProbeDurationAsync(file, ct);
                await store.UpsertRecordingAsync(new Recording
                {
                    EventId = eventId, Path = file, SizeBytes = new FileInfo(file).Length, DurationSec = duration, Finalized = true,
                }, ct);
                logger.LogInformation("Finalised master {File} ({Duration:0.0}s)", file, duration);
            }
            else
            {
                ok = false;
                File.Delete(tmp);
                // The fragmented file is still playable; keep it and record it as not finalised.
                await store.UpsertRecordingAsync(new Recording { EventId = eventId, Path = file, SizeBytes = new FileInfo(file).Length }, ct);
                logger.LogError("Finalising {File} failed: {Err}", file, r.Stderr);
            }
        }
        MasterFinalised?.Invoke(eventId, ok);
    }

    private async Task<double?> ProbeDurationAsync(string file, CancellationToken ct)
    {
        var probe = locator.FindFfprobe();
        if (probe is null) return null;
        var r = await FfmpegRunner.RunAsync(probe, ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file], TimeSpan.FromSeconds(30), ct);
        return double.TryParse(r.Stdout.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private void OnExited(int code, bool unexpected)
    {
        if (!unexpected || LiveEventId is not { } eventId) return;
        var detail = runner.RecentLog.LastOrDefault() ?? $"exit code {code}";
        logger.LogWarning("Pipeline for {EventId} failed: {Detail}", eventId, detail);
        if (_session is { } s)
        {
            _ = store.AddIncidentAsync(new Incident { SessionId = s.Id, Type = IncidentType.FfmpegCrash, Detail = detail });
        }
        // The event stays Live: guests keep the page and their player retries; the operator can resume.
        PipelineFailed?.Invoke(eventId, detail);
    }

    private async Task SafeNotify(Guid eventId, EventState state)
    {
        try { await Notifier.EventStateChangedAsync(eventId, state); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not notify guests"); }
    }

    private static async Task<string> ReadShared(string path)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            return await sr.ReadToEndAsync();
        }
        catch (IOException) { return ""; }
    }
}
