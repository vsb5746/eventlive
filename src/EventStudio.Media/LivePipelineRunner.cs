using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Media.Phone;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media;

/// <summary>
/// Runs one capture → HLS (+ master, + preview) pipeline for an event folder.
/// M0 scope: start, stop, events. M1's LiveSessionService orchestrates this with the DB/web/state machine;
/// M3 adds restart with back-off (FR-LIVE-07) using <see cref="LiveOutputs.ContinueAtSegment"/>.
/// </summary>
/// <param name="phoneFeed">Source of phone camera video (FR-PHONE-03); only used for <see cref="SourceKind.Phone"/> profiles.</param>
public sealed class LivePipelineRunner(FfmpegLocator locator, AppPaths paths, ILoggerFactory loggerFactory, PhoneFeed? phoneFeed = null)
    : IAsyncDisposable
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<LivePipelineRunner>();
    private FfmpegProcess? _process;

    public event Action<FfmpegProgress>? Progress;
    public event Action<AudioLevels>? Levels;
    public event Action<byte[]>? PreviewFrame;
    public event Action<int, bool>? Exited;

    /// <summary>
    /// The phone started a new recording and FFmpeg finished the old one — a planned switch, not a failure (D-048).
    /// The live session restarts the pipeline its own way (returns true); otherwise (e.g. the Studio's test recording)
    /// the runner restarts the same pipeline itself. Either way <see cref="Exited"/> is not raised.
    /// </summary>
    public Func<bool>? SwitchHandler { get; set; }

    private (string EventId, StreamProfile Profile)? _lastStart;

    public bool IsRunning => _process?.IsRunning == true;
    public FfmpegCommand? CurrentCommand => _process?.Command;
    public IReadOnlyCollection<string> RecentLog => _process?.RecentLog ?? [];

    /// <param name="freshPlaylist">Delete any previous live files first (self-test re-runs).</param>
    public FfmpegCommand Start(string eventId, StreamProfile profile, bool freshPlaylist) =>
        Start(eventId, profile, freshPlaylist, continuePlaylist: false);

    /// <param name="continuePlaylist">
    /// FR-LIVE-07 / FR-OPS-04: append to an existing (unfinished) playlist with a discontinuity instead of
    /// overwriting it, so guests' players carry on and the replay keeps everything.
    /// </param>
    public FfmpegCommand Start(string eventId, StreamProfile profile, bool freshPlaylist, bool continuePlaylist)
    {
        if (IsRunning) throw new InvalidOperationException("A pipeline is already running (one live event at a time, FR-EVT-10).");
        if (_process is { } dead)
        {
            _process = null;
            _ = dead.DisposeAsync().AsTask(); // previous run that exited on its own
        }

        var liveDir = paths.EventLiveDir(eventId);
        if (freshPlaylist && Directory.Exists(liveDir)) Directory.Delete(liveDir, recursive: true);
        Directory.CreateDirectory(liveDir);
        var masterDir = paths.EventMasterDir(eventId);
        Directory.CreateDirectory(masterDir);

        var playlistPath = Path.Combine(liveDir, PipelineBuilder.PlaylistName);
        var append = continuePlaylist && File.Exists(playlistPath) && File.ReadAllText(playlistPath).Contains(".ts", StringComparison.Ordinal);

        // Two starts within the same second (quick restart, phone reconnect) would reuse the master file name and
        // FFmpeg refuses to overwrite it: move to the next free second so names stay unique and in time order.
        var startedAt = DateTimeOffset.UtcNow;
        while (File.Exists(Path.Combine(masterDir, PipelineBuilder.MasterFileName(startedAt)))) startedAt = startedAt.AddSeconds(1);

        var command = PipelineBuilder.BuildLive(profile, new LiveOutputs
        {
            HlsDir = liveDir,
            MasterDir = masterDir,
            StartedAt = startedAt,
            AppendToPlaylist = append,
        });

        var p = new FfmpegProcess(locator.RequireFfmpeg(), command, loggerFactory.CreateLogger<FfmpegProcess>());
        p.Progress += x => Progress?.Invoke(x);
        p.Levels += x => Levels?.Invoke(x);
        p.PreviewFrame += x => PreviewFrame?.Invoke(x);
        Stream? stdin = null; // captured at start: a planned phone switch is recognised by the input it closed
        p.Exited += (code, unexpected) =>
        {
            if (unexpected && stdin is not null && phoneFeed?.ConsumeSwitch(stdin) == true)
            {
                _logger.LogInformation("Phone started a new recording: switching the pipeline over");
                if (SwitchHandler?.Invoke() != true) _ = Task.Run(RestartAfterSwitch);
                return;
            }
            Exited?.Invoke(code, unexpected);
        };
        _process = p;
        _lastStart = (eventId, profile);
        p.Start();
        if (command.InputFromStdin)
        {
            var feed = phoneFeed ?? throw new InvalidOperationException("Phone camera is not available in this build.");
            // FR-REC-01 for phones: save the phone's original video (no second encode, D-047).
            if (profile.RecordMaster) feed.StartRecording(masterDir);
            else feed.StopRecording();
            var input = p.InputStream!;
            stdin = input;
            p.Exited += (_, _) => feed.Detach(input);
            _ = feed.Attach(input);
        }
        return command;
    }

    private void RestartAfterSwitch()
    {
        if (_lastStart is not { } last || IsRunning) return;
        try { Start(last.EventId, last.Profile, freshPlaylist: false, continuePlaylist: true); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            _logger.LogError(ex, "Restart after a phone switch failed");
        }
    }

    /// <summary>Graceful stop. With <paramref name="endPlaylist"/>, marks the playlist ended so it becomes the replay (FR-REC-03).</summary>
    public async Task StopAsync(bool endPlaylist = true)
    {
        var p = _process;
        if (p is null) return;
        _lastStart = null; // stopped on purpose: no restart after a phone switch
        if (p.Command.InputFromStdin) phoneFeed?.StopRecording(); // a restart (self-healing) starts it again
        await p.StopAsync().ConfigureAwait(false);
        if (endPlaylist && p.Command.HlsPlaylistPath is { } playlist)
        {
            await HlsPlaylist.EnsureEndedAsync(playlist).ConfigureAwait(false);
        }
        _logger.LogInformation("Pipeline stopped. Master: {Master}", p.Command.MasterPath);
        await p.DisposeAsync().ConfigureAwait(false);
        _process = null;
    }

    /// <summary>Kills a stalled FFmpeg (no graceful stop); the Exited event reports it as unexpected.</summary>
    public void Kill() => _process?.Kill();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
