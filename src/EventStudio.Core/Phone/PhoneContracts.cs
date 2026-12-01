namespace EventStudio.Core.Phone;

/// <summary>Snapshot of the phone camera connection for the Studio and the phone page (FR-PHONE-04/05).</summary>
public sealed record PhoneFeedStatus(
    bool Connected,
    string? MimeType,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastDataAt,
    long BytesReceived,
    bool FeedingPipeline);

/// <summary>
/// Receives the phone's MediaRecorder chunks (FR-PHONE-03). Implemented by the media layer's PhoneFeed;
/// the web server's ingest WebSocket writes to it.
/// </summary>
public interface IPhoneVideoSink
{
    PhoneFeedStatus Status { get; }
    event Action? StatusChanged;

    /// <summary>A pipeline needs the start of a recording (keyframe): the phone page should begin a new one.</summary>
    event Action? FreshStreamRequested;

    /// <summary>A phone started a new recording (new container). Returns the id its writes must carry.</summary>
    Task<long> BeginStreamAsync(string mimeType, CancellationToken ct = default);

    Task WriteAsync(long generation, ReadOnlyMemory<byte> data, CancellationToken ct = default);

    void EndStream(long generation);
}

/// <summary>
/// Live controls the paired phone may use for ITS event only (FR-PHONE-04, SEC-01: no admin functions).
/// Implemented by the desktop app so the Studio stays in step. Returns null on success, else a message for the phone.
/// </summary>
public interface IPhoneCameraController
{
    Task<string?> GoLiveAsync(Guid eventId, CancellationToken ct = default);
    Task<string?> SetPausedAsync(Guid eventId, bool paused, CancellationToken ct = default);
    Task<string?> EndAsync(Guid eventId, CancellationToken ct = default);
}

/// <summary>Used when no desktop app is attached (tests, headless): controls are unavailable.</summary>
public sealed class NullPhoneCameraController : IPhoneCameraController
{
    public static readonly NullPhoneCameraController Instance = new();
    private const string Message = "Open EventStudio on the PC to use the live controls.";
    public Task<string?> GoLiveAsync(Guid eventId, CancellationToken ct = default) => Task.FromResult<string?>(Message);
    public Task<string?> SetPausedAsync(Guid eventId, bool paused, CancellationToken ct = default) => Task.FromResult<string?>(Message);
    public Task<string?> EndAsync(Guid eventId, CancellationToken ct = default) => Task.FromResult<string?>(Message);
}
