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
    private readonly Lock _freshLock = new();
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
    private Stream? _switchedInput;
    // The phone's own recordings (FR-REC-01, D-047). Own lock, never held while writing to FFmpeg, so stopping the
    // recording (End, low disk) can't wait on a stalled encoder. One file per phone recording, kept open until that
    // recording ends, so its last chunk (sent after the next one has started) is still saved.
    private readonly SemaphoreSlim _rec = new(1, 1);
    private readonly Dictionary<long, FileStream> _files = [];
    private volatile string? _recordingDir;
    private bool _recordingFreshRequested;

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
            _recordingFreshRequested = false;
            if (_stream is not null && _streamGeneration != -1)
            {
                _switchedInput = _stream; // a planned switch, not a failure (smooth restart, D-048)
                EndInput();               // FFmpeg holds the old container
            }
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
            if (generation != _generation)
            {
                // A newer recording took over (switch): this one's last chunk still belongs in its saved file.
                await RecordLateAsync(generation, data, ct).ConfigureAwait(false);
                return;
            }
            var index = _chunkIndex++;
            var bytes = data.ToArray();
            if (index == 0)
            {
                var headerLength = PhoneStreamHeader.HeaderLength(bytes);
                _header = headerLength > 0 ? bytes[..headerLength] : null;
                if (_header is null) _logger.LogWarning("Phone stream {Generation}: unknown container ({Mime})", generation, _mime);
                // Diagnosis (D-049): shows whether a phone's recorder delivers data at all, and when.
                _logger.LogInformation("Phone stream {Generation}: first chunk {Bytes} bytes after {Ms} ms, header {Header} bytes",
                    generation, bytes.Length, (long)(DateTimeOffset.UtcNow - (_connectedAt ?? DateTimeOffset.UtcNow)).TotalMilliseconds,
                    headerLength);
            }
            Interlocked.Add(ref _bytes, bytes.Length);
            _lastDataAt = DateTimeOffset.UtcNow;
            request = await RecordAsync(generation, index, bytes, ct).ConfigureAwait(false);
            Enqueue(index, bytes);
            request |= await PumpAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _io.Release();
        }
        if (request) RaiseFreshStreamRequested();
    }

    /// <summary>
    /// The phone stopped this recording. If no new recording follows within <see cref="SwitchGrace"/> (the page opens
    /// the next one when switching camera/quality or reconnecting), FFmpeg gets end-of-input so it flushes the last
    /// segment; otherwise the new recording takes over as a planned switch (D-048).
    /// </summary>
    public void EndStream(long generation)
    {
        CloseRecording(generation);
        _io.Wait();
        try
        {
            if (generation != _generation)
            {
                _logger.LogInformation("Phone camera stream {Generation} ended (replaced)", generation);
                return;
            }
            _logger.LogInformation("Phone camera stream {Generation}: {Chunks} chunk(s), {Bytes} bytes", generation, _chunkIndex,
                Interlocked.Read(ref _bytes));
            _connected = false;
            _pending.Clear();
            _freshRequestedAt = null;
        }
        finally
        {
            _io.Release();
        }
        _ = EndInputAfterGraceAsync(generation);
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

    /// <summary>How long a stopped phone recording waits for the next one before FFmpeg's input is ended.</summary>
    public TimeSpan SwitchGrace { get; set; } = TimeSpan.FromSeconds(2);

    private async Task EndInputAfterGraceAsync(long generation)
    {
        if (SwitchGrace > TimeSpan.Zero) await Task.Delay(SwitchGrace).ConfigureAwait(false);
        await _io.WaitAsync().ConfigureAwait(false);
        try
        {
            // A new recording started meanwhile: BeginStreamAsync has handled the switch.
            if (generation == _generation && !_connected && _stream is not null && _streamGeneration != -1) EndInput();
        }
        finally
        {
            _io.Release();
        }
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// True (once) if <paramref name="input"/> was ended because the phone started a new recording (Front/Back, quality,
    /// reconnect): the pipeline should restart at once, without back-off or a failure report (D-048).
    /// </summary>
    public bool ConsumeSwitch(Stream input) => ReferenceEquals(Interlocked.CompareExchange(ref _switchedInput, null, input), input);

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

    private long _freshAskedGeneration = -1;
    private long _freshAskedAtTicks;

    private void RaiseFreshStreamRequested()
    {
        // One request per recording: at Go Live both the encoder (mid-stream attach) and the master recording ask at
        // once, and two requests made the phone start two recordings, which iPhone can't run together (D-049).
        var gen = Interlocked.Read(ref _generation);
        var now = Environment.TickCount64;
        lock (_freshLock)
        {
            if (_freshAskedGeneration == gen && now - _freshAskedAtTicks < (long)FreshStreamWait.TotalMilliseconds + 1000) return;
            _freshAskedGeneration = gen;
            _freshAskedAtTicks = now;
        }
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

    /// <summary>
    /// Saves the phone's own recordings into <paramref name="directory"/> while live (FR-REC-01): best quality (the
    /// phone's original video, nothing re-encoded) and no CPU for a second encode (D-047). One file per phone recording
    /// (<c>master_{time}.phone.webm|mp4</c>); <see cref="LiveSessionService.FinaliseMastersAsync"/> repackages them.
    /// A recording already under way is asked to restart so the file begins with a keyframe.
    /// </summary>
    public void StartRecording(string directory)
    {
        bool request;
        _rec.Wait();
        try
        {
            if (_recordingDir == directory) return;
            CloseAllRecordings();
            _recordingDir = directory;
            // Mid-recording: the file must start at a recording's beginning (keyframe) — ask for a new one.
            request = _connected && Volatile.Read(ref _chunkIndex) > 0;
            _recordingFreshRequested = request;
        }
        finally
        {
            _rec.Release();
        }
        if (request) RaiseFreshStreamRequested();
    }

    /// <summary>Stops saving (event ended, low disk space). Never waits on FFmpeg.</summary>
    public void StopRecording()
    {
        _rec.Wait();
        try
        {
            _recordingDir = null;
            CloseAllRecordings();
        }
        finally
        {
            _rec.Release();
        }
    }

    /// <summary>The file of the current phone recording, if any (tests, diagnostics).</summary>
    public string? RecordingFile
    {
        get
        {
            _rec.Wait();
            try { return _files.TryGetValue(_generation, out var f) ? f.Name : null; }
            finally { _rec.Release(); }
        }
    }

    private async Task<bool> RecordAsync(long generation, int index, byte[] data, CancellationToken ct)
    {
        if (_recordingDir is null) return false;
        await _rec.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_recordingDir is not { } dir) return false;
            if (!_files.TryGetValue(generation, out var file))
            {
                if (index != 0)
                {
                    // Joined mid-recording: ask once for a new one (keyframe first); nothing is saved until it starts.
                    if (_recordingFreshRequested) return false;
                    _recordingFreshRequested = true;
                    return true;
                }
                try
                {
                    Directory.CreateDirectory(dir);
                    var ext = _mime?.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase) == true ? "mp4" : "webm";
                    var at = DateTimeOffset.UtcNow;
                    string path;
                    // Unique across both extensions: finalising turns .webm into .mp4 of the same name.
                    while (File.Exists(path = Name(at, ext)) || File.Exists(Name(at, ext == "mp4" ? "webm" : "mp4"))) at = at.AddSeconds(1);
                    file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
                    _files[generation] = file;
                    _logger.LogInformation("Saving the phone's recording to {File}", path);

                    string Name(DateTimeOffset t, string e) => Path.Combine(dir, $"master_{t.UtcDateTime:yyyyMMdd_HHmmss}.phone.{e}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Could not create the phone recording file");
                    _recordingDir = null;
                    return false;
                }
            }
            await WriteFileAsync(generation, file, data, ct).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _rec.Release();
        }
    }

    /// <summary>Last chunks of a recording that a newer one has replaced: saved, not sent to FFmpeg.</summary>
    private async Task RecordLateAsync(long generation, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _rec.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_files.TryGetValue(generation, out var file)) await WriteFileAsync(generation, file, data, ct).ConfigureAwait(false);
        }
        finally
        {
            _rec.Release();
        }
    }

    private async Task WriteFileAsync(long generation, FileStream file, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            await file.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk problem: keep streaming, stop saving (the low-disk check also stops it, NFR-05).
            _logger.LogError(ex, "Writing the phone recording failed; streaming continues without it");
            CloseFile(generation);
            _recordingDir = null;
        }
    }

    private void CloseRecording(long generation)
    {
        _rec.Wait();
        try { CloseFile(generation); }
        finally { _rec.Release(); }
    }

    private void CloseFile(long generation)
    {
        if (!_files.Remove(generation, out var f)) return;
        try { f.Dispose(); }
        catch (IOException ex) { _logger.LogWarning(ex, "Closing the phone recording failed"); }
    }

    private void CloseAllRecordings()
    {
        foreach (var g in _files.Keys.ToList()) CloseFile(g);
    }

    private void EndInput()
    {
        try { _stream?.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _stream = null;
        _streamGeneration = -1;
    }
}
