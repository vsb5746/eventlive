using System.Text.Json;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media;

/// <summary>Written while live so a crash or power cut can be resumed on the next start (FR-OPS-04).</summary>
public sealed record LiveMarker(Guid EventId, StreamProfile Profile, bool ClosedByOperator)
{
    /// <summary>D-126: who had paused the event when the marker was last written (None in markers from before).</summary>
    public PauseReason Pause { get; init; }
}

/// <summary>D-126: who put the event on "We'll be right back" (FR-LIVE-06).</summary>
public enum PauseReason
{
    /// <summary>Not paused.</summary>
    None,
    /// <summary>The operator (Studio or phone): only the operator takes it off.</summary>
    Operator,
    /// <summary>Self-healing (the camera seems gone): taken off by itself once new video comes (D-035, D-073).</summary>
    SelfHealing,
}

/// <summary>D-126: what the live pipeline is doing.</summary>
public enum PipelinePhase
{
    /// <summary>Running normally (or not live at all).</summary>
    Running,
    /// <summary>It stopped without the operator asking; restarting with back-off until it runs steadily again.</summary>
    Restarting,
    /// <summary>Restarting, but the source can't send video yet (phone not connected): waiting for it (D-056).</summary>
    WaitingForSource,
}

/// <summary>
/// Orchestrates Go Live / Pause / End for one event at a time (§10.3, FR-LIVE-02, FR-EVT-10) and keeps the stream
/// alive without the operator (G6, NFR-02):
/// <list type="bullet">
/// <item>FFmpeg exits unexpectedly → restart with back-off 1, 2, 5, 10, 10… s into the same playlist (FR-LIVE-07).</item>
/// <item>No new frames for <see cref="StallTimeout"/> (camera unplugged / frozen; <see cref="StartupTimeout"/> before the
/// first frame) → kill and restart (FR-SRC-09).</item>
/// <item>Repeated quick failures (device gone) → guests see "We'll be right back"; when the stream has run steadily
///   for <see cref="StableAfter"/> it switches back to Live by itself.</item>
/// <item>Low disk → master recording can be stopped while the live stream continues (NFR-05).</item>
/// </list>
/// </summary>
public sealed class LiveSessionService
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly ILiveEventStore _store;
    private readonly LivePipelineRunner _runner;
    private readonly FfmpegLocator _locator;
    private readonly AppPaths _paths;
    private readonly ILogger<LiveSessionService> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _watchdog;
    private StreamSession? _session;
    private StreamProfile? _profile;
    private CancellationTokenSource _healCts = new();
    private int _attempt;
    private CancellationTokenSource? _backoffSkip; // D-082: cancelled to end a back-off wait early
    private DateTimeOffset _startedAt;
    private long _lastFrame;
    private DateTimeOffset _lastFrameAt;
    // D-126 (review 2026-12-16, D3): the session's state is these two values, not separate flags; they change only under
    // _gate (D-111), through SetPauseAsync and MoveTo; some reads are without it. LiveControl reads Pause instead of
    // keeping its own copy (review item 4: the two copies disagreed after a resume).
    private volatile PauseReason _pause;
    private volatile PipelinePhase _phase;
    private bool _masterStopped;
    private bool _killedByWatchdog;
    private string? _stallReason; // D-110: why the watchdog stopped FFmpeg (its own last line is often unrelated)
    private bool _warmStart;

    /// <summary>D-126: the moves the pipeline phase may make; anything else is logged (and still made, so live never stops).</summary>
    private static readonly HashSet<(PipelinePhase From, PipelinePhase To)> AllowedMoves =
    [
        (PipelinePhase.Running, PipelinePhase.Restarting),            // stopped unexpectedly
        (PipelinePhase.Restarting, PipelinePhase.Restarting),         // failed again
        (PipelinePhase.Restarting, PipelinePhase.WaitingForSource),   // no source to restart with
        (PipelinePhase.WaitingForSource, PipelinePhase.Restarting),   // the source is back
        (PipelinePhase.Restarting, PipelinePhase.Running),            // ran steadily: healed
    ];

    /// <summary>D-126: true when the pipeline phase may move from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanMove(PipelinePhase from, PipelinePhase to) => (from == to && from == PipelinePhase.Running) || AllowedMoves.Contains((from, to));

    private void MoveTo(PipelinePhase to)
    {
        if (!CanMove(_phase, to)) _logger.LogWarning("Unexpected live pipeline move {From} -> {To}", _phase, to);
        _phase = to;
    }

    /// <summary>A new live session or the end: the phase starts over.</summary>
    private void ResetPhase() => _phase = PipelinePhase.Running;

    /// <summary>D-126: who paused, kept in the resume marker too so a resumed event comes back the same way.</summary>
    private void SetPause(PauseReason pause)
    {
        if (_pause == pause) return;
        _pause = pause;
        if (LiveEventId is { } id && ReadMarker(_paths) is { } m && m.EventId == id) WriteMarker(m with { Pause = pause });
    }

    /// <summary>
    /// Whether the source can deliver video now (the phone camera: a phone is connected). While it can't, self-healing
    /// waits instead of starting FFmpeg every few seconds, and guests see "We'll be right back" (D-056).
    /// </summary>
    public Func<SourceKind, bool>? SourceReady { get; set; }

    /// <summary>
    /// The stall watchdog fired (no new video frames); the pipeline restarts anyway. For the phone camera the app also
    /// asks the phone to restart its camera when only sound is arriving — an iPhone can stop its camera while the
    /// connection and the sound carry on, which no FFmpeg restart fixes (D-056, D-067).
    /// D-096: the last argument is true when a start with the source already sending (<see cref="SourceWarm"/>) never got
    /// a first frame.
    /// </summary>
    public event Action<Guid, SourceKind, bool>? SourceStalled;

    /// <summary>
    /// D-096: whether the source is already sending video when a pipeline starts (the phone camera running before Go
    /// live or a restart). Then the first frames come within seconds, so a start without any gets only
    /// <see cref="WarmStartupTimeout"/> instead of <see cref="StartupTimeout"/>.
    /// </summary>
    public Func<SourceKind, bool>? SourceWarm { get; set; }

    /// <summary>
    /// D-121: the source as it is at each (re)start — for the phone camera, the phone on air (main or backup). Null: the
    /// profile's own source.
    /// </summary>
    public Func<SourceSpec, SourceSpec>? ResolveSource { get; set; }
    private string? _runningUrl; // the source address the running pipeline reads (D-121)

    /// <summary>How often a waiting session checks whether the source is back.</summary>
    public TimeSpan SourceWaitInterval { get; set; } = TimeSpan.FromSeconds(2);

    public LiveSessionService(ILiveEventStore store, LivePipelineRunner runner, FfmpegLocator locator, AppPaths paths, ILogger<LiveSessionService> logger,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System; // review of 0.18.4: one clock, as CloudMirror, so tests can move it
        _store = store;
        _runner = runner;
        _locator = locator;
        _paths = paths;
        _logger = logger;
        _runner.Exited += OnExited;
        _runner.Progress += OnProgress;
        _watchdog = new Timer(_ => InBackground(WatchdogTickAsync, "Stall check"), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Set once the web server is up (it starts after the desktop host).</summary>
    public IGuestNotifier Notifier { get; set; } = NullGuestNotifier.Instance;

    /// <summary>D-065: copies the live output to the cloud while live (null = off).</summary>
    public ILiveMirror? Mirror { get; set; }

    public Guid? LiveEventId { get; private set; }
    public bool IsStreaming => _runner.IsRunning;
    public bool IsHealing => _phase != PipelinePhase.Running;

    /// <summary>D-126: who has the live event on "We'll be right back" (None when it isn't, or nothing is live).</summary>
    public PauseReason Pause => LiveEventId is null ? PauseReason.None : _pause;

    /// <summary>D-126: what the live pipeline is doing.</summary>
    public PipelinePhase Phase => _phase;

    /// <summary>D-086: FFmpeg is running and got new video frames in the last <see cref="FlowingWithin"/>.</summary>
    public bool VideoFlowing => _runner.IsRunning && _lastFrame > 0 && _time.GetUtcNow() - _lastFrameAt <= FlowingWithin;
    private static readonly TimeSpan FlowingWithin = TimeSpan.FromSeconds(5);

    /// <summary>D-086: FFmpeg is running but hasn't produced its first frame yet (within the startup time).</summary>
    public bool VideoStarting => _runner.IsRunning && _lastFrame == 0 && _time.GetUtcNow() - _startedAt < StartupTimeout;
    public bool MasterRecordingStopped => _masterStopped;

    /// <summary>No new frames for this long while running → treat as stalled (FR-SRC-09).</summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// D-067: how long a (re)started pipeline may take to its FIRST frame. Reading the phone relay right after the phone
    /// starts sending, FFmpeg's first frames came about 10 s after the phone started (measured) — exactly the stall
    /// limit, so a start could be killed just as it began (a real 33-second outage). Stalls after video has started
    /// are still caught after <see cref="StallTimeout"/>.
    /// </summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// D-096: the first-frame allowance when the source was already sending (<see cref="SourceWarm"/>). In the logs such
    /// starts wrote their first video within about 3 s; the stuck ones never did, and guests waited 40–50 s.
    /// </summary>
    public TimeSpan WarmStartupTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Running this long after a restart = healed (back to Live if auto-paused).</summary>
    public TimeSpan StableAfter { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A run shorter than this counts as a failed start.</summary>
    public TimeSpan QuickFailure { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Test hook: change the source used for restarts (simulate the device coming back).</summary>
    internal Func<StreamProfile, StreamProfile>? RestartProfileOverride { get; set; }

    /// <summary>The pipeline stopped without the operator asking (each occurrence; healing follows).</summary>
    public event Action<Guid, string>? PipelineFailed;

    /// <summary>A restart is scheduled: (event, attempt, delay, reason).</summary>
    public event Action<Guid, int, TimeSpan, string>? Healing;

    /// <summary>The stream has been running steadily again after problems.</summary>
    public event Action<Guid>? Healed;

    /// <summary>Finalising the master finished (true) or failed (false).</summary>
    public event Action<Guid, bool>? MasterFinalised;

    private string MarkerFile => Path.Combine(_paths.DataRoot, "live-session.json");

    /// <summary>
    /// Goes live with <paramref name="eventId"/>. If the event is already Live (app restarted or FFmpeg died),
    /// the stream resumes into the same playlist with a discontinuity (FR-LIVE-07, FR-OPS-04).
    /// </summary>
    public async Task<FfmpegCommand> GoLiveAsync(Guid eventId, StreamProfile profile, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_runner.IsRunning) throw new InvalidOperationException("Already streaming. End the current stream first.");
            var e = await _store.GetAsync(eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
            var resuming = EventStateMachine.IsOnAir(e.State);
            if (!resuming && !EventStateMachine.CanTransition(e.State, EventState.Live))
            {
                throw new InvalidOperationException(e.State is EventState.Ended or EventState.Archived
                    ? "This event has ended. Duplicate it to stream again."
                    : $"This event can't go live from state {e.State}.");
            }
            if (!resuming && await _store.GetOnAirAsync(ct) is { } other && other.Id != eventId)
            {
                throw new InvalidOperationException($"\"{other.Title}\" is still live. End it before going live with another event.");
            }

            _healCts.Cancel();
            _healCts = new CancellationTokenSource();
            _profile = profile;
            _attempt = 0;
            ResetPhase();
            _masterStopped = false;
            // D-126 (review item 4): resuming a paused event keeps it paused, by whoever paused it. Self-healing's pause
            // ends by itself once new video comes; the operator's (or an older marker that didn't say) stays until the
            // operator takes it off, and the Studio shows it as paused.
            _pause = resuming && e.State == EventState.Paused
                ? ReadMarker(_paths) is { EventId: var markerId, Pause: PauseReason.SelfHealing } && markerId == eventId ? PauseReason.SelfHealing : PauseReason.Operator
                : PauseReason.None;
            var before = _pause == PauseReason.SelfHealing
                ? LivePlaylist.NewestSegment(await PlaylistFile.ReadAsync(Path.Combine(_paths.EventLiveDir(eventId), PipelineBuilder.PlaylistName)))
                : -1;
            LiveEventId = eventId;
            var cmd = StartPipeline(eventId);
            Mirror?.Start(eventId);

            if (!resuming) await _store.SetStateAsync(eventId, EventState.Live, "Operator", ct);
            _session = await _store.StartSessionAsync(new StreamSession
            {
                EventId = eventId,
                Mode = "AllInOne",
                Preset = profile.Preset.ToString(),
                Encoder = profile.Encoder.ToString(),
                Device = profile.Source.Kind == SourceKind.DirectShow ? profile.Source.VideoDevice ?? "" : profile.Source.Kind.ToString(),
            }, ct);
            WriteMarker(new LiveMarker(eventId, profile, ClosedByOperator: false) { Pause = _pause });
            _watchdog.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            if (_pause == PauseReason.SelfHealing)
            {
                var token = _healCts.Token;
                InBackground(() => BackToLiveOnFirstChunkAsync(eventId, before, token), "Back to Live after the resume");
            }
            _logger.LogInformation("{Action} event {EventId}", resuming ? "Resumed" : "Went live with", eventId);

            InBackground(() => NotifyWhenPlayableAsync(eventId, cmd.HlsPlaylistPath!), "Telling guests the stream is up");
            return cmd;
        }
        catch
        {
            if (!_runner.IsRunning) LiveEventId = null;
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private FfmpegCommand StartPipeline(Guid eventId)
    {
        var profile = _profile!;
        if (RestartProfileOverride is { } o && _attempt > 0) profile = o(profile);
        if (_masterStopped) profile = profile with { RecordMaster = false };
        if (ResolveSource is { } resolve) profile = profile with { Source = resolve(profile.Source) };
        _runningUrl = profile.Source.Url;
        var cmd = _runner.Start(AppPaths.Folder(eventId), profile, freshPlaylist: false, continuePlaylist: true);
        _startedAt = _time.GetUtcNow();
        _lastFrame = 0;
        _lastFrameAt = _startedAt;
        _killedByWatchdog = false;
        _warmStart = SourceWarm?.Invoke(profile.Source.Kind) == true;
        return cmd;
    }

    private void OnProgress(FfmpegProgress p)
    {
        if (p.Frame > _lastFrame)
        {
            _lastFrame = p.Frame;
            _lastFrameAt = _time.GetUtcNow();
        }
    }

    private async Task WatchdogTickAsync()
    {
        // D-111 (review item 5): the session's state changes only under the gate. A tick while Go live, End or a restart
        // holds it is skipped; the next comes 2 s later.
        if (!await _gate.WaitAsync(0)) return;
        try { await WatchdogCheckAsync(); }
        finally { _gate.Release(); }
    }

    private async Task WatchdogCheckAsync()
    {
        if (LiveEventId is not { } eventId || !_runner.IsRunning) return;
        var now = _time.GetUtcNow();

        var neverStarted = _lastFrame == 0;
        if (now - _lastFrameAt > (neverStarted ? (_warmStart ? WarmStartupTimeout : StartupTimeout) : StallTimeout))
        {
            _logger.LogWarning("No new video frames for {Seconds:0}s — restarting the pipeline", (now - _lastFrameAt).TotalSeconds);
            _stallReason = $"no new video for {(now - _lastFrameAt).TotalSeconds:0} s";
            _lastFrameAt = now; // don't kill twice
            _killedByWatchdog = true;
            await AddIncidentAsync(IncidentType.DeviceLost, "No video frames (camera disconnected or frozen)");
            if (_profile is { } stalled) SourceStalled?.Invoke(eventId, stalled.Source.Kind, neverStarted && _warmStart);
            _runner.Kill(); // → OnExited(unexpected) → back-off restart
            return;
        }

        if (_phase == PipelinePhase.Restarting && now - _startedAt > StableAfter && _lastFrameAt > _startedAt)
        {
            MoveTo(PipelinePhase.Running);
            Interlocked.Exchange(ref _attempt, 0);
            _logger.LogInformation("Stream healed for {EventId}", eventId);
            if (_pause == PauseReason.SelfHealing)
            {
                SetPause(PauseReason.None);
                await SetStateIfAsync(eventId, EventState.Paused, EventState.Live);
            }
            Healed?.Invoke(eventId);
        }
    }

    private void OnExited(int code, bool unexpected)
    {
        if (!unexpected || LiveEventId is not { } eventId) return;
        // D-110: when the watchdog stopped it, say so; FFmpeg's last line then is often a harmless warning (the 9-10 Dec
        // logs blamed "codec frame size is not set" and "corrupt decoded frame" for 20 s without video).
        var last = _runner.RecentLog.LastOrDefault() ?? $"exit code {code}";
        var detail = _killedByWatchdog && _stallReason is { } stall ? $"{stall} (FFmpeg's last message: {last})" : last;
        var ranFor = _time.GetUtcNow() - _startedAt;
        _logger.LogWarning("Pipeline for {EventId} stopped after {Seconds:0}s: {Detail}", eventId, ranFor.TotalSeconds, detail);
        _ = AddIncidentAsync(IncidentType.FfmpegCrash, detail);
        PipelineFailed?.Invoke(eventId, detail);

        var failedRun = ranFor < QuickFailure || _lastFrame == 0 || _killedByWatchdog;
        InBackground(async () =>
        {
            TimeSpan delay;
            CancellationToken token;
            CancellationTokenSource skip;
            // D-111 (review item 5): the healing state changes under the gate, as everywhere else.
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                if (LiveEventId != eventId) return; // ended meanwhile
                MoveTo(PipelinePhase.Restarting);
                var attempt = Interlocked.Increment(ref _attempt);
                delay = Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];
                token = _healCts.Token;
                skip = CancellationTokenSource.CreateLinkedTokenSource(token);
                Interlocked.Exchange(ref _backoffSkip, skip)?.Dispose();
                Healing?.Invoke(eventId, attempt, delay, detail);
                // Repeated failed runs (no video at all, stalled, or died at once): the camera is probably gone —
                // show guests "We'll be right back" (D-035).
                if (failedRun && attempt >= 2 && _pause == PauseReason.None && await SetStateIfAsync(eventId, EventState.Live, EventState.Paused))
                    SetPause(PauseReason.SelfHealing);
            }
            finally
            {
                _gate.Release();
            }
            try { await Task.Delay(delay, skip.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { } // D-082: skipped, restart now
            catch (OperationCanceledException) { return; }
            await RestartAsync(eventId, token);
        }, "Self-healing restart");
    }

    private async Task RestartAsync(Guid eventId, CancellationToken token)
    {
        var failed = false;
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (token.IsCancellationRequested || LiveEventId != eventId || _runner.IsRunning) return;
            if (_profile is { } profile && SourceReady is { } ready && !ready(profile.Source.Kind))
            {
                // No source yet (phone not connected): wait quietly, guests see "We'll be right back" (D-056).
                if (_phase != PipelinePhase.WaitingForSource)
                {
                    MoveTo(PipelinePhase.WaitingForSource);
                    _logger.LogInformation("Waiting for the {Source} to send video before restarting {EventId}", Describe(profile.Source.Kind), eventId);
                    if (_pause == PauseReason.None && await SetStateIfAsync(eventId, EventState.Live, EventState.Paused)) SetPause(PauseReason.SelfHealing);
                }
                InBackground(async () =>
                {
                    await Task.Delay(SourceWaitInterval, token);
                    await RestartAsync(eventId, token);
                }, "Waiting for the source");
                return;
            }
            if (_phase == PipelinePhase.WaitingForSource)
            {
                MoveTo(PipelinePhase.Restarting);
                _logger.LogInformation("The source is back: restarting {EventId}", eventId);
            }
            _logger.LogInformation("Restarting pipeline for {EventId} (attempt {Attempt})", eventId, _attempt);
            var before = LivePlaylist.NewestSegment(await PlaylistFile.ReadAsync(Path.Combine(_paths.EventLiveDir(eventId), PipelineBuilder.PlaylistName)));
            StartPipeline(eventId);
            if (_pause == PauseReason.SelfHealing) InBackground(() => BackToLiveOnFirstChunkAsync(eventId, before, token), "Back to Live after the restart");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // D-110: any failure goes back to the back-off (it was only some kinds, and others ended self-healing).
            _logger.LogError(ex, "Restart failed");
            failed = true;
        }
        finally
        {
            _gate.Release(); // every path, including the early returns above
        }
        if (failed) OnExited(-1, unexpected: true);
    }

    /// <summary>
    /// FR-LIVE-06 Be Right Back: guests see an overlay; the stream keeps running (a slate in the video itself is v2).
    /// </summary>
    public async Task SetPausedAsync(bool paused, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var eventId = LiveEventId ?? throw new InvalidOperationException("Nothing is live.");
            // The operator now owns the pause state (D-126: also when self-healing had paused, or a resume kept a pause).
            await SetStateIfAsync(eventId, paused ? EventState.Live : EventState.Paused, paused ? EventState.Paused : EventState.Live, ct);
            SetPause(paused ? PauseReason.Operator : PauseReason.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>NFR-05: below 2 GB free, stop the master recording but keep the live stream (short restart).</summary>
    public async Task StopMasterRecordingAsync()
    {
        if (_masterStopped || LiveEventId is not { } eventId) return;
        await _gate.WaitAsync();
        try
        {
            _masterStopped = true;
            if (!_runner.IsRunning) return;
            _logger.LogWarning("Low disk space: stopping the master recording for {EventId}; live stream continues", eventId);
            await AddIncidentAsync(IncidentType.DiskLow, "Master recording stopped: less than 2 GB free");
            // The playlist stays open and the new FFmpeg continues it, so the cloud upload (D-065) keeps running.
            await _runner.StopAsync(endPlaylist: false);
            StartPipeline(eventId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// D-121: the source to read changed (the backup phone went on air, or the main phone came back). A running pipeline
    /// restarts on the new one at once, continuing the same playlist (as for low disk); guests' players carry on after a
    /// short gap. A pipeline that already stopped needs nothing: its restart reads the new source.
    /// </summary>
    public void SourceSwitched() => InBackground(SwitchSourceAsync, "Switching camera");

    private async Task SwitchSourceAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (LiveEventId is not { } eventId || !_runner.IsRunning || _profile is not { } profile || ResolveSource is not { } resolve) return;
            if (resolve(profile.Source).Url == _runningUrl) return;
            _logger.LogInformation("Switching {EventId} to the other phone camera", eventId);
            await _runner.StopAsync(endPlaylist: false);
            StartPipeline(eventId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// D-082 (review 0.13.0 item 3): a new phone session started. Healing starts afresh — the back-off goes back to its
    /// first step and a back-off wait in progress ends now — so a phone that reconnects isn't kept waiting up to 10 s
    /// because of earlier failures.
    /// </summary>
    public void SourceReconnected()
    {
        if (LiveEventId is null) return;
        Interlocked.Exchange(ref _attempt, 0);
        try { Volatile.Read(ref _backoffSkip)?.Cancel(); }
        catch (ObjectDisposedException) { }
        SourceMayBeReady();
    }

    /// <summary>
    /// D-073 (review F-3): the phone is back — restart now instead of at the next 2-s check. Called on every change of
    /// the source's status; does nothing unless a restart is waiting for the source and the source is ready.
    /// </summary>
    public void SourceMayBeReady()
    {
        if (_phase != PipelinePhase.WaitingForSource || LiveEventId is not { } eventId || _runner.IsRunning) return;
        if (_profile is not { } profile || SourceReady is not { } ready || !ready(profile.Source.Kind)) return;
        InBackground(() => RestartAsync(eventId, _healCts.Token), "Restart when the source came back");
    }

    /// <summary>
    /// D-073 (review F-2): guests go back from "We'll be right back" to Live as soon as the restarted stream has a new
    /// chunk (and, with cloud delivery, that chunk is in the cloud), ~3–5 s after FFmpeg starts instead of 10–12 s.
    /// The steady-run check (<see cref="StableAfter"/>) still decides when the stream counts as healed.
    /// </summary>
    private async Task BackToLiveOnFirstChunkAsync(Guid eventId, int before, CancellationToken token)
    {
        var playlist = Path.Combine(_paths.EventLiveDir(eventId), PipelineBuilder.PlaylistName);
        try
        {
            for (var i = 0; i < 80 && !token.IsCancellationRequested && _pause == PauseReason.SelfHealing; i++)
            {
                await Task.Delay(FirstChunkPoll, token);
                if (!_runner.IsRunning) return; // failed again: the back-off path takes over
                var newest = LivePlaylist.NewestSegment(await PlaylistFile.ReadAsync(playlist));
                if (newest <= before) continue;
                for (var j = 0; j < 20 && Mirror is { } m && m.IsActive(eventId) && m.LastUploadedSegment(eventId) < newest && !token.IsCancellationRequested; j++)
                    await Task.Delay(FirstChunkPoll, token);
                await _gate.WaitAsync(token);
                try
                {
                    if (_pause != PauseReason.SelfHealing || LiveEventId != eventId || !_runner.IsRunning) return;
                    SetPause(PauseReason.None);
                    _logger.LogInformation("New video after the restart: back to Live for {EventId}", eventId);
                    await SetStateIfAsync(eventId, EventState.Paused, EventState.Live);
                }
                finally
                {
                    _gate.Release();
                }
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // ended or restarted meanwhile
        }
    }

    /// <summary>How often the first new chunk after a restart is looked for.</summary>
    public TimeSpan FirstChunkPoll { get; set; } = TimeSpan.FromMilliseconds(250);

    private async Task NotifyWhenPlayableAsync(Guid eventId, string playlist)
    {
        for (var i = 0; i < 60 && _runner.IsRunning; i++)
        {
            if (LivePlaylist.NewestSegment(await PlaylistFile.ReadAsync(playlist)) >= 0) break;
            await Task.Delay(500);
        }
        // D-065: give the first upload a moment so guests start on the cloud copy instead of all starting on the PC.
        for (var i = 0; i < 20 && Mirror is { } m && m.IsActive(eventId) && !m.IsReady(eventId) && _runner.IsRunning; i++)
            await Task.Delay(500);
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
            eventId = LiveEventId ?? (await _store.GetOnAirAsync(ct))?.Id ?? throw new InvalidOperationException("Nothing is live.");
            _healCts.Cancel();
            _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            LiveEventId = null; // from here on, exits are not healed
            ResetPhase();
            _pause = PauseReason.None;
            await _runner.StopAsync();
            await HlsPlaylist.EnsureEndedAsync(Path.Combine(_paths.EventLiveDir(eventId), PipelineBuilder.PlaylistName), ct);
            await HlsPlaylist.EnsureCopiesEndedAsync(_paths.EventLiveDir(eventId), ct);
            if (Mirror is { } mirror) InBackground(() => mirror.FinishAsync(eventId), "Uploading the end of the event to the cloud"); // D-065

            var e = await _store.GetAsync(eventId, ct);
            if (e is not null && EventStateMachine.IsOnAir(e.State)) await _store.SetStateAsync(eventId, EventState.Ended, "Operator", ct);
            if (_session is not null) await _store.EndSessionAsync(_session.Id, ct);
            _session = null;
            DeleteMarker();
        }
        finally
        {
            _gate.Release();
        }

        await SafeNotify(eventId, EventState.Ended);
        return Task.Run(() => FinaliseSafelyAsync(eventId), CancellationToken.None);
    }

    /// <summary>D-110: a failure while finishing the recording is logged and reported (the Studio says so).</summary>
    private async Task FinaliseSafelyAsync(Guid eventId)
    {
        try
        {
            await FinaliseMastersAsync(eventId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Finishing the recording of {EventId} failed", eventId);
            MasterFinalised?.Invoke(eventId, false);
        }
    }

    /// <summary>App closing while live: stop FFmpeg, keep the playlist open and the event Live (manual resume).</summary>
    public async Task SuspendForShutdownAsync()
    {
        _healCts.Cancel();
        _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
        var id = LiveEventId;
        LiveEventId = null;
        await _runner.StopAsync(endPlaylist: false);
        if (id is not null && ReadMarker(_paths) is { } m) WriteMarker(m with { ClosedByOperator = true });
    }

    /// <summary>
    /// A phone recording saved by 0.7.x (WebM): lossless repackaging to MP4 when the codecs allow it (H.264 phones), otherwise
    /// kept as WebM with a seekable index (VP8 phones). Never re-encoded (D-047).
    /// </summary>
    private async Task<bool> FinalisePhoneWebmAsync(Guid eventId, string file, string exe, CancellationToken ct)
    {
        var mp4 = Path.ChangeExtension(file, ".mp4");
        for (var n = 2; File.Exists(mp4); n++) mp4 = Path.ChangeExtension(file, $".{n}.mp4"); // never overwrite a recording
        foreach (var target in new[] { mp4, Path.ChangeExtension(file, ".finalising.webm") })
        {
            var r = await FfmpegRunner.RunAsync(exe, PipelineBuilder.BuildRemuxPhoneMaster(file, target).Arguments, TimeSpan.FromHours(1), ct);
            if (r.ExitCode == 0 && File.Exists(target) && new FileInfo(target).Length > 0)
            {
                string final;
                if (target.EndsWith(".mp4", StringComparison.Ordinal)) { File.Delete(file); final = target; }
                else { File.Move(target, file, overwrite: true); final = file; }
                var duration = await ProbeDurationAsync(final, ct);
                await _store.UpsertRecordingAsync(new Recording
                {
                    EventId = eventId, Path = final, SizeBytes = new FileInfo(final).Length, DurationSec = duration, Finalized = true,
                }, ct);
                _logger.LogInformation("Finalised phone recording {File} ({Duration:0.0}s)", final, duration);
                return true;
            }
            if (File.Exists(target)) File.Delete(target);
            _logger.LogInformation("Repackaging {File} as {Target} not possible: {Err}", file, Path.GetExtension(target), r.Stderr);
        }
        // Still playable as recorded; keep it.
        await _store.UpsertRecordingAsync(new Recording { EventId = eventId, Path = file, SizeBytes = new FileInfo(file).Length }, ct);
        _logger.LogError("Finalising phone recording {File} failed", file);
        return false;
    }

    /// <summary>Smaller than this, a fragmented master holds at most its header (no video).</summary>
    public const long EmptyMasterBytes = 4096;

    /// <summary>FR-REC-02: remux each fragmented master into a normal MP4 with <c>+faststart</c>.</summary>
    public async Task FinaliseMastersAsync(Guid eventId, CancellationToken ct)
    {
        var ok = true;
        var dir = _paths.EventMasterDir(eventId);
        if (!Directory.Exists(dir)) return;
        var known = (await _store.GetRecordingsAsync(eventId, ct)).ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        var exe = _locator.RequireFfmpeg();

        var files = Directory.EnumerateFiles(dir, "master_*.mp4").Concat(Directory.EnumerateFiles(dir, "master_*.phone.webm"));
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            if (file.Contains(".finalising.", StringComparison.Ordinal)) continue;
            if (known.TryGetValue(file, out var rec) && rec.Finalized) continue;
            if (!known.ContainsKey(file) && new FileInfo(file).Length < EmptyMasterBytes)
            {
                // A run that never received video (camera/phone away while self-healing retried): nothing to keep,
                // and not a failed recording.
                File.Delete(file);
                _logger.LogInformation("Removed empty master {File}", file);
                continue;
            }

            if (file.EndsWith(".webm", StringComparison.Ordinal))
            {
                ok &= await FinalisePhoneWebmAsync(eventId, file, exe, ct);
                continue;
            }
            var tmp = Path.ChangeExtension(file, ".finalising.mp4");
            var cmd = PipelineBuilder.BuildFinaliseMaster(file, tmp);
            var r = await FfmpegRunner.RunAsync(exe, cmd.Arguments, TimeSpan.FromHours(1), ct);
            if (r.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, file, overwrite: true);
                var duration = await ProbeDurationAsync(file, ct);
                await _store.UpsertRecordingAsync(new Recording
                {
                    EventId = eventId, Path = file, SizeBytes = new FileInfo(file).Length, DurationSec = duration, Finalized = true,
                }, ct);
                _logger.LogInformation("Finalised master {File} ({Duration:0.0}s)", file, duration);
            }
            else
            {
                ok = false;
                File.Delete(tmp);
                // The fragmented file is still playable; keep it and record it as not finalised.
                await _store.UpsertRecordingAsync(new Recording { EventId = eventId, Path = file, SizeBytes = new FileInfo(file).Length }, ct);
                _logger.LogError("Finalising {File} failed: {Err}", file, r.Stderr);
            }
        }
        MasterFinalised?.Invoke(eventId, ok);
    }

    // ---- crash/power-loss resume marker (FR-OPS-04) ----
    public static LiveMarker? ReadMarker(AppPaths paths)
    {
        var file = Path.Combine(paths.DataRoot, "live-session.json");
        try { return File.Exists(file) ? JsonSerializer.Deserialize<LiveMarker>(File.ReadAllText(file)) : null; }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException) { return null; }
    }

    private void WriteMarker(LiveMarker m)
    {
        try { File.WriteAllText(MarkerFile, JsonSerializer.Serialize(m)); }
        catch (IOException ex) { _logger.LogWarning(ex, "Could not write the live-session marker"); }
    }

    private void DeleteMarker()
    {
        try { File.Delete(MarkerFile); }
        catch (IOException) { }
    }

    // ---- helpers ----

    /// <summary>
    /// D-110: work that runs on its own (restarts, notifications, the end of the cloud upload). A failure is logged with
    /// what failed, instead of ending the task silently (seen only, if at all, as an "unobserved task exception").
    /// </summary>
    private void InBackground(Func<Task> work, string what) => _ = Task.Run(async () =>
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "{What} failed", what); }
    }, CancellationToken.None);
    private static string Describe(SourceKind kind) => kind switch
    {
        SourceKind.Phone => "phone camera",
        SourceKind.Network => "network camera",
        _ => "camera",
    };

    private async Task<bool> SetStateIfAsync(Guid eventId, EventState from, EventState to, CancellationToken ct = default)
    {
        try
        {
            var e = await _store.GetAsync(eventId, ct);
            if (e?.State != from) return false;
            await _store.SetStateAsync(eventId, to, from == EventState.Live && to == EventState.Paused && _phase != PipelinePhase.Running ? "System" : "Operator", ct);
            await SafeNotify(eventId, to);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // D-110: a database error here (not only a refused change) must not stop the restart that follows.
            _logger.LogWarning(ex, "State change {From}->{To} skipped", from, to);
            return false;
        }
    }

    private async Task AddIncidentAsync(IncidentType type, string detail)
    {
        if (_session is not { } s) return;
        try { await _store.AddIncidentAsync(new Incident { SessionId = s.Id, Type = type, Detail = detail }); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not record incident"); }
    }

    private async Task<double?> ProbeDurationAsync(string file, CancellationToken ct)
    {
        var probe = _locator.FindFfprobe();
        if (probe is null) return null;
        var r = await FfmpegRunner.RunAsync(probe, ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file], TimeSpan.FromSeconds(30), ct);
        return double.TryParse(r.Stdout.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private async Task SafeNotify(Guid eventId, EventState state)
    {
        try { await Notifier.EventStateChangedAsync(eventId, state); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not notify guests"); }
    }

}
