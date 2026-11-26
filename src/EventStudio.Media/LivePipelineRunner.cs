using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media;

/// <summary>
/// Runs one capture → HLS (+ master, + preview) pipeline for an event folder.
/// M0 scope: start, stop, events. M1's LiveSessionService orchestrates this with the DB/web/state machine;
/// M3 adds restart with back-off (FR-LIVE-07) using <see cref="LiveOutputs.ContinueAtSegment"/>.
/// </summary>
public sealed class LivePipelineRunner(FfmpegLocator locator, AppPaths paths, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<LivePipelineRunner>();
    private FfmpegProcess? _process;

    public event Action<FfmpegProgress>? Progress;
    public event Action<AudioLevels>? Levels;
    public event Action<byte[]>? PreviewFrame;
    public event Action<int, bool>? Exited;

    public bool IsRunning => _process?.IsRunning == true;
    public FfmpegCommand? CurrentCommand => _process?.Command;
    public IReadOnlyCollection<string> RecentLog => _process?.RecentLog ?? [];

    /// <param name="freshPlaylist">Delete any previous live files first (M0 spike re-runs).</param>
    public FfmpegCommand Start(string eventId, StreamProfile profile, bool freshPlaylist)
    {
        if (IsRunning) throw new InvalidOperationException("A pipeline is already running (one live event at a time, FR-EVT-10).");

        var liveDir = paths.EventLiveDir(eventId);
        if (freshPlaylist && Directory.Exists(liveDir)) Directory.Delete(liveDir, recursive: true);
        Directory.CreateDirectory(liveDir);
        var masterDir = paths.EventMasterDir(eventId);
        Directory.CreateDirectory(masterDir);

        var command = PipelineBuilder.BuildLive(profile, new LiveOutputs
        {
            HlsDir = liveDir,
            MasterDir = masterDir,
            StartedAt = DateTimeOffset.UtcNow,
        });

        var p = new FfmpegProcess(locator.RequireFfmpeg(), command, loggerFactory.CreateLogger<FfmpegProcess>());
        p.Progress += x => Progress?.Invoke(x);
        p.Levels += x => Levels?.Invoke(x);
        p.PreviewFrame += x => PreviewFrame?.Invoke(x);
        p.Exited += (code, unexpected) => Exited?.Invoke(code, unexpected);
        _process = p;
        p.Start();
        return command;
    }

    /// <summary>Graceful stop; then marks the playlist ended so it becomes the replay (FR-REC-03).</summary>
    public async Task StopAsync()
    {
        var p = _process;
        if (p is null) return;
        await p.StopAsync().ConfigureAwait(false);
        if (p.Command.HlsPlaylistPath is { } playlist)
        {
            await HlsPlaylist.EnsureEndedAsync(playlist).ConfigureAwait(false);
        }
        _logger.LogInformation("Pipeline stopped. Master: {Master}", p.Command.MasterPath);
        await p.DisposeAsync().ConfigureAwait(false);
        _process = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
