using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Phone;

/// <summary>
/// Shows the phone's picture in the Studio while it is connected but not live (FR-PHONE-04, D-051), so the operator
/// can frame the shot. One small FFmpeg reading the local relay; it ends by itself when the phone stops sending.
/// </summary>
public sealed class PhonePreview(FfmpegLocator locator, ILogger<PhonePreview>? logger = null) : IAsyncDisposable
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private FfmpegProcess? _process;

    public event Action<byte[]>? Frame;
    /// <summary>The preview FFmpeg ended (the phone stopped sending, or it was stopped).</summary>
    public event Action? Ended;

    public bool IsRunning => _process?.IsRunning == true;

    public void Start(string relayUrl)
    {
        if (IsRunning) return;
        if (_process is { } old) { _process = null; _ = old.DisposeAsync().AsTask(); }
        var p = new FfmpegProcess(locator.RequireFfmpeg(), PipelineBuilder.BuildPhonePreview(relayUrl), _logger);
        p.PreviewFrame += f => Frame?.Invoke(f);
        p.Exited += (_, _) => Ended?.Invoke();
        _process = p;
        p.Start();
    }

    public async Task StopAsync()
    {
        if (_process is not { } p) return;
        _process = null;
        await p.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        await p.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
