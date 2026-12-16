using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Core.Phone;
using EventStudio.Core.Settings;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media;

/// <summary>
/// D-111: the one place for Go live, Be right back and End (FR-LIVE-02, FR-LIVE-06), used by the Studio and by the paired
/// phone (FR-PHONE-04). One at a time: a second request while one runs is answered "busy" instead of waiting. Before
/// this, the phone's buttons went through the Studio screen's code (they changed the screen's camera choice and read its
/// error text back). Answers are null on success, otherwise a message for the operator or the phone.
/// The Studio follows along through <see cref="Changed"/> and <see cref="Ended"/> (raised on any thread).
/// </summary>
public sealed class LiveControl : IPhoneCameraController
{
    public const string Busy = "EventStudio is busy — try again in a moment.";

    private readonly LiveSessionService _live;
    private readonly ILiveEventStore _store;
    private readonly AppSettings _settings;
    private readonly IPhoneRelay _phone;
    private readonly FfmpegLocator _locator;
    private readonly ILogger<LiveControl> _logger;
    private readonly SemaphoreSlim _one = new(1, 1);

    public LiveControl(LiveSessionService live, ILiveEventStore store, AppSettings settings, IPhoneRelay phone, FfmpegLocator locator,
        ILogger<LiveControl> logger)
    {
        _live = live;
        _store = store;
        _settings = settings;
        _phone = phone;
        _locator = locator;
        _logger = logger;
    }

    /// <summary>A Go live, pause or End is in progress.</summary>
    public bool IsBusy => _one.CurrentCount == 0;

    /// <summary>The live event (also while the stream restarts itself), or null.</summary>
    public Guid? LiveEventId => _live.LiveEventId;

    /// <summary>
    /// The operator's "We'll be right back" (FR-LIVE-06); self-healing's own pause isn't included. D-126: read from the live
    /// session (one state), so it is right after a resume too.
    /// </summary>
    public bool IsPaused => _live.Pause == PauseReason.Operator;

    /// <summary>What the live stream was started with (the Studio shows the phone as the source when the phone started it).</summary>
    public StreamProfile? Profile { get; private set; }

    /// <summary>Something above changed.</summary>
    public event Action? Changed;

    /// <summary>The event ended (guests see the replay; the recording finishes in the background).</summary>
    public event Action<Guid>? Ended;

    /// <summary>Goes live, or resumes an interrupted event (FR-LIVE-02, FR-OPS-04).</summary>
    public Task<string?> GoLiveAsync(Guid eventId, StreamProfile profile, CancellationToken ct = default) =>
        OneAtATimeAsync(() => StartAsync(eventId, profile, ct));

    public Task<string?> SetPausedAsync(Guid eventId, bool paused, CancellationToken ct = default) =>
        OneAtATimeAsync(async () =>
        {
            if (_live.LiveEventId != eventId) return "This event isn't live.";
            if (IsPaused == paused) return null;
            try
            {
                await _live.SetPausedAsync(paused, ct);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                return "Could not change pause: " + ex.Message;
            }
        });

    /// <summary>Ends the live event, or the interrupted one (on air with nothing streaming) when nothing is live.</summary>
    public Task<string?> EndAsync(CancellationToken ct = default) => EndCoreAsync(null, ct);

    /// <summary>Phone: ends ITS event only.</summary>
    public Task<string?> EndAsync(Guid eventId, CancellationToken ct = default) => EndCoreAsync(eventId, ct);

    /// <summary>Phone pressed Go live (FR-PHONE-04); the phone page has asked for the consent confirmation (PRIV-04).</summary>
    Task<string?> IPhoneCameraController.GoLiveAsync(Guid eventId, CancellationToken ct) => OneAtATimeAsync(async () =>
    {
        if (_live.LiveEventId is { } live) return live == eventId ? null : "Another event is live on the PC. End it there first.";
        if (_locator.FindFfmpeg() is null) return "FFmpeg is missing on the PC. Reinstall EventStudio.";
        if (!_phone.Status.Connected) return "Start the camera on this phone first.";
        // The Studio's own choices (quality, pass-through, …), kept in the settings as the operator changes them.
        _phone.SetLimits(PhoneLimitsFor(_settings));
        return await StartAsync(eventId, ProfileFrom(_settings, PhoneSource(_settings, _phone.ReadUrl)), ct);
    });

    /// <summary>The stream profile for <paramref name="source"/> with the Studio's saved choices.</summary>
    public static StreamProfile ProfileFrom(AppSettings s, SourceSpec source) => new()
    {
        Source = source,
        CaptureWidth = s.CaptureWidth, // phones send their own size; their recording is a copy (D-050)
        CaptureHeight = s.CaptureHeight,
        Fps = s.Fps,
        Preset = s.Preset,
        Encoder = s.DetectedEncoder ?? EncoderKind.X264,
        AudioDelayMs = s.AudioDelayMs,
        Deinterlace = s.Deinterlace,
        RotationDegrees = s.RotationDegrees,
        Mirror = s.Mirror,
    };

    /// <summary>The phone read from the relay (D-050, D-110). The page always sends a sound track (silent without the mic).</summary>
    public static SourceSpec PhoneSource(AppSettings s, string readUrl) => new()
    {
        Kind = SourceKind.Phone,
        Url = readUrl,
        NetworkHasAudio = true,
        PassThrough = s.PhonePassThrough,
        GuestRenditions = s.PhonePassThrough && s.GuestRenditions,
    };

    /// <summary>D-061: with pass-through the phone sends at the Studio's preset; otherwise the phone chooses.</summary>
    public static PhoneLimits? PhoneLimitsFor(AppSettings s) =>
        s.PhonePassThrough && QualityPresets.Get(s.Preset) is { } p ? new PhoneLimits(p.Width, p.Height, p.VideoKbps) : null;

    private async Task<string?> StartAsync(Guid eventId, StreamProfile profile, CancellationToken ct)
    {
        try
        {
            await _live.GoLiveAsync(eventId, profile, ct);
            Profile = profile;
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or KeyNotFoundException
                                       or IOException or System.ComponentModel.Win32Exception)
        {
            _logger.LogError(ex, "Go Live failed");
            return "Could not start the stream: " + ex.Message;
        }
    }

    private Task<string?> EndCoreAsync(Guid? eventId, CancellationToken ct) => OneAtATimeAsync(async () =>
    {
        var ending = _live.LiveEventId ?? (await _store.GetOnAirAsync(ct))?.Id;
        if (ending is null || (eventId is { } only && only != ending)) return "This event isn't live.";
        try
        {
            await _live.EndAsync(ct); // the recording finishes in the background and reports itself (MasterFinalised)
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            _logger.LogError(ex, "End failed");
            return "Could not end the event: " + ex.Message;
        }
        finally
        {
            if (_live.LiveEventId is null)
            {
                Profile = null;
                Ended?.Invoke(ending.Value);
            }
        }
    });

    private async Task<string?> OneAtATimeAsync(Func<Task<string?>> action)
    {
        if (!await _one.WaitAsync(0)) return Busy;
        Changed?.Invoke(); // busy
        try
        {
            return await action();
        }
        finally
        {
            _one.Release();
            Changed?.Invoke();
        }
    }
}
