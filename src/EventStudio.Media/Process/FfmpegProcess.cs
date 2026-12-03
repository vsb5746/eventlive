using System.Diagnostics;
using EventStudio.Media.Pipeline;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media.Process;

/// <summary>
/// One running FFmpeg pipeline: starts it, streams progress/levels/preview/log events,
/// and stops it gracefully by sending <c>q</c> on stdin (§9.3 "Graceful stop").
/// Restart with back-off (FR-LIVE-07) is layered on top by the live session (M3).
/// </summary>
public sealed class FfmpegProcess : IAsyncDisposable
{
    private readonly string _exe;
    private readonly FfmpegCommand _command;
    private readonly ILogger _logger;
    private readonly FfmpegStderrParser _parser = new();
    private readonly CancellationTokenSource _cts = new();
    private System.Diagnostics.Process? _process;
    private Task _stdoutTask = Task.CompletedTask;
    private Task _stderrTask = Task.CompletedTask;
    private volatile bool _stopRequested;

    public FfmpegProcess(string ffmpegExe, FfmpegCommand command, ILogger logger)
    {
        _exe = ffmpegExe;
        _command = command;
        _logger = logger;
        _parser.Progress += p => Progress?.Invoke(p);
        _parser.Levels += l => Levels?.Invoke(l);
        _parser.LogLine += OnLogLine;
    }

    public event Action<FfmpegProgress>? Progress;
    public event Action<AudioLevels>? Levels;
    public event Action<byte[]>? PreviewFrame;
    public event Action<string>? Log;

    /// <summary>Raised once when FFmpeg exits. <c>Unexpected</c> is true unless <see cref="StopAsync"/> was called.</summary>
    public event Action<int, bool>? Exited;

    public FfmpegCommand Command => _command;

    public bool IsRunning => _process is { HasExited: false };
    public int? ProcessId => _process?.Id;

    /// <summary>Last ~50 log lines, for error messages and diagnostics.</summary>
    public IReadOnlyCollection<string> RecentLog
    {
        get { lock (_recent) return _recent.ToArray(); }
    }
    private readonly Queue<string> _recent = new();

    public void Start()
    {
        if (_process is not null) throw new InvalidOperationException("Already started.");

        var psi = new ProcessStartInfo(_exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in _command.Arguments) psi.ArgumentList.Add(a);

        _logger.LogInformation("Starting FFmpeg: {Command}", _command);
        var p = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Exited += (_, _) => OnExited();
        p.Start();
        _process = p;

        if (_command.PreviewOnStdout)
        {
            var reader = new MjpegFrameReader();
            _stdoutTask = Task.Run(() => reader.PumpAsync(p.StandardOutput.BaseStream, f => PreviewFrame?.Invoke(f), _cts.Token));
        }
        else
        {
            _stdoutTask = Task.Run(() => p.StandardOutput.BaseStream.CopyToAsync(Stream.Null, _cts.Token));
        }
        _stderrTask = Task.Run(() => PumpStderrAsync(p.StandardError, _cts.Token));
    }

    private async Task PumpStderrAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                _parser.Feed(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FFmpeg stderr reader failed");
        }
    }

    private bool _lastWasJoinNoise;

    /// <summary>
    /// Decoder messages from joining a live stream between keyframes ("non-existing PPS 0 referenced", "no frame!"):
    /// harmless and gone within a second, but ~25 lines each time the phone pipeline (re)starts (D-059). Kept in
    /// <see cref="RecentLog"/> for diagnostics, not written to the app log.
    /// </summary>
    internal static bool IsJoinNoise(string line) =>
        line.Contains("non-existing PPS", StringComparison.Ordinal) || line.EndsWith("] no frame!", StringComparison.Ordinal);

    private void OnLogLine(string line)
    {
        lock (_recent)
        {
            _recent.Enqueue(line);
            while (_recent.Count > 50) _recent.Dequeue();
        }
        var noise = IsJoinNoise(line) || (_lastWasJoinNoise && line.TrimStart().StartsWith("Last message repeated", StringComparison.Ordinal));
        _lastWasJoinNoise = noise;
        if (noise) return;
        _logger.LogInformation("[ffmpeg] {Line}", line);
        Log?.Invoke(line);
    }

    private int _exitRaised;
    private void OnExited()
    {
        if (Interlocked.Exchange(ref _exitRaised, 1) == 1) return;
        var code = _process?.ExitCode ?? -1;
        // Let the readers drain so the final log lines are captured before we report.
        try { Task.WaitAll([_stdoutTask, _stderrTask], TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        var unexpected = !_stopRequested;
        // Information, not a warning: the runner/session report real failures (with context).
        if (unexpected) _logger.LogInformation("FFmpeg exited without being asked to (code {Code})", code);
        else _logger.LogInformation("FFmpeg stopped (code {Code})", code);
        Exited?.Invoke(code, unexpected);
    }

    /// <summary>Asks FFmpeg to finish (flushes HLS + MP4); kills it if it does not exit in time.</summary>
    public async Task StopAsync(TimeSpan? timeout = null)
    {
        var p = _process;
        if (p is null || p.HasExited) return;
        _stopRequested = true;
        try
        {
            await p.StandardInput.WriteAsync('q').ConfigureAwait(false);
            await p.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* already closing */ }

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("FFmpeg did not stop within the timeout; killing it");
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await p.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Hard stop without the graceful 'q' — counts as unexpected so self-healing kicks in (stall watchdog).</summary>
    public void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _cts.Cancel();
        try { await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception) { /* readers end with the process */ }
        _process?.Dispose();
        _cts.Dispose();
    }
}
