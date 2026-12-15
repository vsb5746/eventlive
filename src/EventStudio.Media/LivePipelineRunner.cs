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
public sealed class LivePipelineRunner(FfmpegLocator locator, AppPaths paths, ILoggerFactory loggerFactory)
    : IAsyncDisposable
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

        WriteGuestMaster(liveDir, profile, command);
        if (command.LowerCopies.Count > 0)
            _logger.LogInformation("Guests can choose their quality: the phone's own picture, and {Copies} made on this PC (D-097)",
                string.Join(" and ", command.LowerCopies.Select(r => r.Name)));

        var p = new FfmpegProcess(locator.RequireFfmpeg(), command, loggerFactory.CreateLogger<FfmpegProcess>());
        p.Progress += x => Progress?.Invoke(x);
        p.Levels += x => Levels?.Invoke(x);
        p.PreviewFrame += x => PreviewFrame?.Invoke(x);
        p.Exited += (code, unexpected) => Exited?.Invoke(code, unexpected);
        _process = p;
        p.Start();
        return command;
    }

    /// <summary>
    /// D-097: with lower copies for guests, their folders (FFmpeg doesn't create them) and the master playlist that lists
    /// every quality; guests are given the master playlist while it exists. Without copies an old master is removed, so
    /// guests aren't sent to copies that no longer grow.
    /// </summary>
    internal static void WriteGuestMaster(string liveDir, StreamProfile profile, FfmpegCommand command)
    {
        var masterPath = Path.Combine(liveDir, GuestRenditions.MasterName);
        if (command.LowerCopies.Count == 0)
        {
            if (File.Exists(masterPath)) File.Delete(masterPath);
            return;
        }
        foreach (var r in command.LowerCopies) Directory.CreateDirectory(Path.Combine(liveDir, r.Name));
        var text = GuestRenditions.Master(QualityPresets.Get(profile.Preset), command.LowerCopies, PipelineBuilder.PlaylistName, r => r.PlaylistPath);
        var tmp = masterPath + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, masterPath, overwrite: true);
    }

    /// <summary>Graceful stop. With <paramref name="endPlaylist"/>, marks the playlist ended so it becomes the replay (FR-REC-03).</summary>
    public async Task StopAsync(bool endPlaylist = true)
    {
        var p = _process;
        if (p is null) return;
        await p.StopAsync().ConfigureAwait(false);
        if (endPlaylist && p.Command.HlsPlaylistPath is { } playlist)
        {
            await HlsPlaylist.EnsureEndedAsync(playlist).ConfigureAwait(false);
            await HlsPlaylist.EnsureCopiesEndedAsync(Path.GetDirectoryName(playlist)!).ConfigureAwait(false);
        }
        _logger.LogInformation("Pipeline stopped. Master: {Master}", p.Command.MasterPath);
        await p.DisposeAsync().ConfigureAwait(false);
        _process = null;
    }

    /// <summary>Kills a stalled FFmpeg (no graceful stop); the Exited event reports it as unexpected.</summary>
    public void Kill() => _process?.Kill();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
