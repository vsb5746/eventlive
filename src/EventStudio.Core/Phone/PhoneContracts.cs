namespace EventStudio.Core.Phone;

/// <summary>Snapshot of the phone camera connection for the Studio and the phone page (FR-PHONE-04/05).</summary>
/// <param name="Connected">A phone is publishing video (WebRTC session up and tracks known).</param>
/// <param name="MimeType">The phone's tracks, e.g. "H264 + Opus".</param>
/// <param name="FeedingPipeline">FFmpeg is reading the phone's video (the live pipeline or the Studio's test).</param>
public sealed record PhoneFeedStatus(
    bool Connected,
    string? MimeType,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastDataAt,
    long BytesReceived,
    bool FeedingPipeline)
{
    /// <summary>How recent the last data must be for the phone to count as sending (D-081).</summary>
    public static readonly TimeSpan SendingWithin = TimeSpan.FromSeconds(3);

    /// <summary>
    /// D-081: the phone's video reaches the PC — connected, with a video track, and data arrived in the last
    /// <see cref="SendingWithin"/>. The data counter covers sound too, so this can't prove pictures.
    /// </summary>
    public bool IsSendingVideo(DateTimeOffset now) =>
        Connected && HasVideoTrack(MimeType) && LastDataAt is { } t && now - t <= SendingWithin;

    /// <summary>No phone on this path.</summary>
    public static readonly PhoneFeedStatus None = new(false, null, null, null, 0, false);

    public static bool HasVideoTrack(string? tracks) =>
        tracks is not null && tracks.Split('+', StringSplitOptions.TrimEntries)
            .Any(x => x is "H264" or "H265" or "VP8" or "VP9" or "AV1");
}

/// <summary>
/// D-121: which camera a phone is. The main phone is the one guests normally see; a backup phone stands by and is put
/// on air automatically while the main phone sends no video, until the main phone has sent steadily again.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<CameraRole>))]
public enum CameraRole { Main, Backup }

/// <summary>D-121: both phones' connections and which one is on air (for the phone pages).</summary>
public sealed record PhoneFeeds(PhoneFeedStatus Main, PhoneFeedStatus Backup, CameraRole Active)
{
    public PhoneFeedStatus Of(CameraRole role) => role == CameraRole.Backup ? Backup : Main;
}

/// <summary>
/// What the phone should send (D-061): with pass-through its video goes to guests as is, so the Studio's quality preset
/// becomes the phone's resolution and maximum bitrate. Width/height are the landscape size; the phone swaps them when
/// held upright.
/// </summary>
public sealed record PhoneLimits(int Width, int Height, int MaxKbps);

/// <summary>Answer to a WHIP publish request (RFC 9725), relayed to the phone page.</summary>
/// <param name="StatusCode">HTTP status for the phone (201 on success).</param>
/// <param name="AnswerSdp">The relay's SDP answer (on success).</param>
/// <param name="SessionId">Id for ending the session later (DELETE).</param>
public sealed record WhipResult(int StatusCode, string? AnswerSdp, string? SessionId, string? Error);

/// <summary>
/// The phone camera's WebRTC relay (FR-PHONE-03, D-050): the phone publishes over WebRTC (WHIP) to the bundled
/// MediaMTX, and FFmpeg reads the stream from it locally. The web server only relays the signalling (offer/answer),
/// after checking the phone is paired; the video goes straight to MediaMTX's media port.
/// </summary>
public interface IPhoneRelay
{
    /// <summary>The camera on air (<see cref="Active"/>): what FFmpeg reads.</summary>
    PhoneFeedStatus Status { get; }
    event Action? StatusChanged;

    /// <summary>D-121: both phones and which one is on air.</summary>
    PhoneFeeds Feeds { get; }

    /// <summary>Null when the relay is running; otherwise why the phone camera can't be used now.</summary>
    string? UnavailableReason { get; }

    /// <summary>
    /// WHIP publish: the phone's SDP offer in, the relay's answer out. A new phone in the same role replaces the previous
    /// one (D-121: main and backup are separate).
    /// </summary>
    Task<WhipResult> PublishAsync(string offerSdp, string? userAgent, CameraRole role, CancellationToken ct = default);

    /// <summary>WHIP session end (the phone stopped the camera).</summary>
    Task EndPublishAsync(string sessionId, CameraRole role, CancellationToken ct = default);

    /// <summary>Drops both phones' video at once (FR-PHONE-06 Disconnect phone, event ended).</summary>
    Task DisconnectAsync(CancellationToken ct = default);

    /// <summary>The PC gets no video from a connected phone: that phone's page should restart its camera (D-056).</summary>
    event Action<CameraRole>? CameraRestartRequested;

    /// <summary>Limits the phone must keep to (pass-through, D-061); null: the phone's own quality choice applies.</summary>
    PhoneLimits? Limits { get; }
    event Action? LimitsChanged;
    void SetLimits(PhoneLimits? limits);

    /// <summary>Where FFmpeg reads the phone on air on this PC (D-110, D-121).</summary>
    string ReadUrl { get; }
}

/// <summary>
/// Live controls the paired phone may use for ITS event only (FR-PHONE-04, SEC-01: no admin functions).
/// Implemented by the media layer's LiveControl, which the Studio uses too (D-111). Returns null on success, else a
/// message for the phone.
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
