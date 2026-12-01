using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Phone;

/// <summary>Snapshot of the phone camera connection for the Studio and the phone page (FR-PHONE-04/05).</summary>
public sealed record PhoneFeedStatus(
    bool Connected,
    string? MimeType,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastDataAt,
    long BytesReceived,
    bool FeedingPipeline);

/// <summary>
/// Hands the phone's MediaRecorder chunks to whichever FFmpeg is currently running (FR-PHONE-03/05).
/// <list type="bullet">
/// <item>The web layer calls <see cref="BeginStreamAsync"/>, <see cref="WriteAsync"/> and <see cref="EndStream"/> for each
/// phone connection ("generation"). Writes are awaited, so a slow FFmpeg slows the WebSocket and the phone sees a backlog.</item>
/// <item>The pipeline runner calls <see cref="Attach"/> with FFmpeg's stdin each time it starts a phone pipeline.</item>
/// <item>An FFmpeg started while the phone was already streaming first receives the stream header
/// (<see cref="PhoneStreamHeader"/>), then the next fragment.</item>
/// <item>A new phone connection is a new container, so an FFmpeg that already received data from the previous one is
/// given end-of-input; the live session's self-healing (D-035) then starts a fresh FFmpeg, which attaches here.</item>
/// </list>
/// </summary>
public sealed class PhoneFeed(ILogger<PhoneFeed>? logger = null)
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
    private string? _mime;
    private DateTimeOffset? _connectedAt;
    private DateTimeOffset? _lastDataAt;
    private long _bytes;
    private bool _connected;

    public event Action? StatusChanged;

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
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (generation != _generation) return; // a newer phone connection took over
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

            if (_stream is null)
            {
                Enqueue(index, bytes);
                return;
            }
            await SendAsync(index, bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _io.Release();
        }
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
        await _io.WaitAsync().ConfigureAwait(false);
        try
        {
            _stream = input;
            _streamGeneration = -1;
            while (_stream is not null && _pending.Count > 0)
            {
                var (index, data) = _pending.Dequeue();
                await SendAsync(index, data, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _io.Release();
        }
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

    private async Task SendAsync(int index, byte[] data, CancellationToken ct)
    {
        var stream = _stream!;
        try
        {
            if (_streamGeneration != _generation)
            {
                // First data for this FFmpeg. Chunk 0 already starts with the header; any later chunk needs it first.
                if (index != 0)
                {
                    if (_header is null) return; // can't resume without a header: wait for the phone's next recording
                    await stream.WriteAsync(_header, ct).ConfigureAwait(false);
                }
                _streamGeneration = _generation;
            }
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogInformation("FFmpeg input closed; keeping phone video until the pipeline restarts");
            _stream = null;
            Enqueue(index, data);
        }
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
