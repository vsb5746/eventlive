using EventStudio.Core.Phone;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Phone;

/// <summary>
/// Hands the phone's MediaRecorder chunks to whichever FFmpeg is currently running (FR-PHONE-03/05).
/// <list type="bullet">
/// <item>The web layer calls <see cref="BeginStreamAsync"/>, <see cref="WriteAsync"/> and <see cref="EndStream"/> for each
/// phone recording ("generation"). Writes are awaited, so a slow FFmpeg slows the WebSocket and the phone sees a backlog.</item>
/// <item>The pipeline runner calls <see cref="Attach"/> with FFmpeg's stdin each time it starts a phone pipeline.</item>
/// <item>A new phone recording is a new container, so an FFmpeg that already has data from the previous one is given
/// end-of-input; the live session's self-healing (D-035) then starts a fresh FFmpeg, which attaches here.</item>
/// <item>An FFmpeg that starts while a recording is already under way (phone camera on before Go Live, FFmpeg restart)
/// can't simply join mid-stream: browsers put a keyframe only at the start of a recording, so FFmpeg would decode
/// nothing. The feed raises <see cref="FreshStreamRequested"/> (the phone page starts a new recording) and holds the
/// FFmpeg for up to <see cref="FreshStreamWait"/>; if no new recording comes, it falls back to the stored container
/// header + the latest fragments (<see cref="PhoneStreamHeader"/>), which works when fragments start with keyframes.</item>
/// </list>
/// </summary>
public sealed class PhoneFeed(ILogger<PhoneFeed>? logger = null) : IPhoneVideoSink
{
    /// <summary>Chunks kept while no FFmpeg is attached (≈ seconds of video at 1 chunk/s).</summary>
    public const int MaxPending = 6;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly Queue<(int Index, byte[] Data)> _pending = new();
    private long _generation;
    private int _chunkIndex;
    private byte[]? _header;
    private Stream? _stream;
    private long _streamGeneration = -1; // generation whose data has been written to _stream (-1: none yet)
    private DateTimeOffset? _freshRequestedAt;
    private string? _mime;
    private DateTimeOffset? _connectedAt;
    private DateTimeOffset? _lastDataAt;
    private long _bytes;
    private bool _connected;

    public event Action? StatusChanged;

    /// <summary>The attached FFmpeg needs the start of a recording: the phone should start a new one.</summary>
    public event Action? FreshStreamRequested;

    /// <summary>How long a mid-stream FFmpeg waits for a new recording before using header + fragment instead.</summary>
    public TimeSpan FreshStreamWait { get; set; } = TimeSpan.FromSeconds(4);

    public PhoneFeedStatus Status => new(_connected, _mime, _connectedAt, _lastDataAt, Interlocked.Read(ref _bytes), _stream is not null);

    /// <summary>A phone started a new recording (new container). Returns the generation id for its writes.</summary>
    public async Task<long> BeginStreamAsync(string mimeType, CancellationToken ct = default)
    {
        long gen;
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            gen = ++_generation;
            _chunkIndex = 0;
            _header = null;
            _pending.Clear();
            _freshRequestedAt = null;
            _mime = mimeType;
            _connected = true;
            _connectedAt = DateTimeOffset.UtcNow;
            _lastDataAt = null;
            Interlocked.Exchange(ref _bytes, 0);
            if (_stream is not null && _streamGeneration != -1) EndInput(); // FFmpeg holds the old container
        }
        finally
        {
            _io.Release();
        }
        _logger.LogInformation("Phone camera stream {Generation} started ({Mime})", gen, mimeType);
        StatusChanged?.Invoke();
        return gen;
    }

    public async Task WriteAsync(long generation, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (data.IsEmpty) return;
        var request = false;
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (generation != _generation) return; // a newer phone recording took over
            var index = _chunkIndex++;
            var bytes = data.ToArray();
            if (index == 0)
            {
                var headerLength = PhoneStreamHeader.HeaderLength(bytes);
                _header = headerLength > 0 ? bytes[..headerLength] : null;
                if (_header is null) _logger.LogWarning("Phone stream {Generation}: unknown container ({Mime})", generation, _mime);
            }
            Interlocked.Add(ref _bytes, bytes.Length);
            _lastDataAt = DateTimeOffset.UtcNow;
            Enqueue(index, bytes);
            request = await PumpAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _io.Release();
        }
        if (request) RaiseFreshStreamRequested();
    }

    /// <summary>The phone disconnected or stopped recording. FFmpeg gets end-of-input so it flushes the last segment.</summary>
    public void EndStream(long generation)
    {
        _io.Wait();
        try
        {
            if (generation != _generation) return;
            _connected = false;
            _pending.Clear();
            _freshRequestedAt = null;
            if (_stream is not null && _streamGeneration != -1) EndInput();
        }
        finally
        {
            _io.Release();
        }
        _logger.LogInformation("Phone camera stream {Generation} ended", generation);
        StatusChanged?.Invoke();
    }

    /// <summary>Called by the pipeline runner when an FFmpeg that reads from stdin has started.</summary>
    public async Task Attach(Stream input)
    {
        bool request;
        await _io.WaitAsync().ConfigureAwait(false);
        try
        {
            _stream = input;
            _streamGeneration = -1;
            _freshRequestedAt = null;
            _logger.LogInformation("FFmpeg attached to phone stream {Generation}: {Count} chunk(s) queued, first #{Index}",
                _generation, _pending.Count, _pending.Count > 0 ? _pending.Peek().Index : -1);
            request = await PumpAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _io.Release();
        }
        if (request) RaiseFreshStreamRequested();
        StatusChanged?.Invoke();
    }

    /// <summary>Called when that FFmpeg has exited.</summary>
    public void Detach(Stream input)
    {
        _io.Wait();
        try
        {
            if (ReferenceEquals(_stream, input)) _stream = null;
        }
        finally
        {
            _io.Release();
        }
        StatusChanged?.Invoke();
    }

    /// <summary>Sends queued chunks to the attached FFmpeg. Returns true when the phone should start a new recording.</summary>
    private async Task<bool> PumpAsync(CancellationToken ct)
    {
        var request = false;
        while (_stream is { } stream && _pending.Count > 0)
        {
            var (index, data) = _pending.Peek();
            var resuming = _streamGeneration != _generation && index != 0;
            if (resuming)
            {
                var now = DateTimeOffset.UtcNow;
                if (_freshRequestedAt is null)
                {
                    _freshRequestedAt = now;
                    request = true;
                    _logger.LogInformation("FFmpeg started mid-stream: asking the phone for a new recording");
                }
                if (now - _freshRequestedAt < FreshStreamWait) break; // hold: the phone's new recording starts with a keyframe
                if (_header is null) { _pending.Dequeue(); continue; } // can't resume without a header
                _logger.LogInformation("No new recording from the phone: resuming with header + latest fragment");
            }
            try
            {
                if (resuming) await stream.WriteAsync(_header, ct).ConfigureAwait(false);
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                _pending.Dequeue();
                _streamGeneration = _generation;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _logger.LogInformation("FFmpeg input closed; keeping phone video until the pipeline restarts");
                _stream = null;
            }
        }
        return request;
    }

    private void RaiseFreshStreamRequested()
    {
        try { FreshStreamRequested?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Fresh stream request failed"); }
    }

    private void Enqueue(int index, byte[] data)
    {
        _pending.Enqueue((index, data));
        while (_pending.Count > MaxPending)
        {
            // Never drop chunk 0 while it is the only copy of the header: later chunks are useless without it.
            var (i, _) = _pending.Peek();
            if (i == 0 && _header is null) break;
            _pending.Dequeue();
        }
    }

    private void EndInput()
    {
        try { _stream?.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _stream = null;
        _streamGeneration = -1;
    }
}
