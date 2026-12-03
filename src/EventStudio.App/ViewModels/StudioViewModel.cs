using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.App.Services;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Health;
using EventStudio.Core.Media;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Encoders;
using EventStudio.Media.Phone;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.ViewModels;

/// <summary>
/// Studio (Go Live) screen (§13 #3): pick the event and source, check preview/meters, Go Live / End,
/// live status, resume after a crash or restart.
/// </summary>
public sealed partial class StudioViewModel : ObservableObject
{
    private readonly IDeviceService _devices;
    private readonly IEncoderProbe _encoderProbe;
    private readonly LivePipelineRunner _runner;
    private readonly LiveSessionService _live;
    private readonly EventService _events;
    private readonly LinkService _links;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly AppPaths _paths;
    private readonly ILogger<StudioViewModel> _logger;
    private readonly WebHostController _web;
    private readonly PhoneRelay _phone;
    private readonly PhonePreview _phonePreview;
    private DateTime _phonePreviewStarted;
    private readonly FfmpegLocator _locator;
    private readonly DispatcherTimer _health;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _clock;
    private readonly Dictionary<string, IReadOnlyList<VideoCapability>> _capsCache = new();
    private DateTime _liveStartedUtc;
    private long _lastSegmentBytes;
    private DateTime _lastBytesSampleUtc;
    private int _previewPending;
    private FfmpegProgress? _lastProgress;
    private string? _lastRate;

    public StudioViewModel(
        IDeviceService devices, IEncoderProbe encoderProbe, LivePipelineRunner runner, LiveSessionService live,
        EventService events, LinkService links, AppSettings settings, SettingsStore store, AppPaths paths,
        ModerationViewModel moderation, WebHostController web, FfmpegLocator locator, PhoneRelay phone,
        EventStudio.Media.Cloud.CloudMirror cloud, ILogger<StudioViewModel> logger)
    {
        Moderation = moderation;
        _cloud = cloud;
        _phone = phone;
        _web = web;
        _locator = locator;
        // Before anything below sets properties whose change handlers use it (SelectedSourceKind → UpdatePhonePreview).
        _phonePreview = new PhonePreview(_locator);
        _devices = devices;
        _encoderProbe = encoderProbe;
        _runner = runner;
        _live = live;
        _events = events;
        _links = links;
        _settings = settings;
        _store = store;
        _paths = paths;
        _logger = logger;
        _ui = Dispatcher.CurrentDispatcher;

        SelectedSourceKind = SourceKinds.FirstOrDefault(s => s.Kind == settings.LastSourceKind) ?? SourceKinds[0];
        NetworkUrl = settings.LastNetworkUrl ?? "";
        SelectedResolution = Resolutions.FirstOrDefault(r => r.Width == settings.CaptureWidth && r.Height == settings.CaptureHeight) ?? ResolutionOption.P1080;
        SelectedFps = FpsOptions.Contains(settings.Fps) ? settings.Fps : 25;
        SelectedPreset = QualityPresets.Get(settings.Preset);
        AudioDelayMs = settings.AudioDelayMs;
        Deinterlace = settings.Deinterlace;
        Rotation = settings.RotationDegrees;
        Mirror = settings.Mirror;
        PhonePassThrough = settings.PhonePassThrough;

        _runner.Progress += p => _ui.BeginInvoke(() => _lastProgress = p);
        _runner.Levels += OnLevels;
        _runner.PreviewFrame += OnPreviewFrame;
        _live.Healing += OnHealing;
        _live.Healed += _ => _ui.BeginInvoke(() =>
        {
            HealingMessage = null;
            StatusMessage = "Stream is back to normal.";
        });
        _live.MasterFinalised += (id, ok) => _ui.BeginInvoke(() =>
            StatusMessage = ok ? "Recording saved and finalised. Open it from the Events screen." : "Recording saved, but finalising failed — the file is still playable. See the log.");
        _events.EventChanged += _ => _ui.BeginInvoke(async () => await RefreshEventsAsync());
        _phone.StatusChanged += () => _ui.BeginInvoke(UpdatePhoneStatus);
        _phonePreview.Frame += OnPreviewFrame;
        _phonePreview.Ended += () => _ui.BeginInvoke(() => { if (!IsLive) PreviewImage = null; });

        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnClockTick(), _ui);
        _health = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, async (_, _) => await CheckHealthAsync(), _ui);
        _health.Start();
    }

    /// <summary>Chat &amp; moderation panel for the selected/live event (FR-MOD-01).</summary>
    public ModerationViewModel Moderation { get; }

    // ---- option lists ---------------------------------------------------------------------
    public IReadOnlyList<SourceKindOption> SourceKinds { get; } =
    [
        new(SourceKind.DirectShow, "Camera / capture dongle"),
        new(SourceKind.Network, "Network camera (RTSP/SRT/RTMP)"),
        new(SourceKind.Phone, "Phone camera (web page)"),
        new(SourceKind.TestPattern, "Test pattern (no camera)"),
    ];
    public ObservableCollection<LiveEvent> StudioEvents { get; } = [];
    public ObservableCollection<DeviceOption> VideoDevices { get; } = [];
    public ObservableCollection<DeviceOption> AudioDevices { get; } = [];
    public IReadOnlyList<ResolutionOption> Resolutions { get; } = [ResolutionOption.P1080, ResolutionOption.P720];
    public IReadOnlyList<int> FpsOptions { get; } = [25, 30, 50, 60];
    public IReadOnlyList<PresetSettings> Presets { get; } = QualityPresets.All;
    public IReadOnlyList<DeinterlaceMode> DeinterlaceModes { get; } = Enum.GetValues<DeinterlaceMode>();
    public IReadOnlyList<int> Rotations { get; } = [0, 90, 180, 270];

    // ---- selections -----------------------------------------------------------------------
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GoLiveCommand))]
    public partial LiveEvent? SelectedEvent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectShow), nameof(IsNetwork), nameof(IsPhone), nameof(IsLocalCapture))]
    public partial SourceKindOption SelectedSourceKind { get; set; }

    public bool IsDirectShow => SelectedSourceKind.Kind == SourceKind.DirectShow;
    public bool IsNetwork => SelectedSourceKind.Kind == SourceKind.Network;
    public bool IsPhone => SelectedSourceKind.Kind == SourceKind.Phone;
    /// <summary>Capture size/frame rate/sync settings apply to cameras on this PC, not to the phone (it sends its own).</summary>
    public bool IsLocalCapture => !IsPhone;

    [ObservableProperty] public partial DeviceOption? SelectedVideo { get; set; }
    [ObservableProperty] public partial DeviceOption? SelectedAudio { get; set; }
    [ObservableProperty] public partial string NetworkUrl { get; set; }
    [ObservableProperty] public partial ResolutionOption SelectedResolution { get; set; }
    [ObservableProperty] public partial int SelectedFps { get; set; }
    [ObservableProperty] public partial PresetSettings SelectedPreset { get; set; }
    [ObservableProperty] public partial int AudioDelayMs { get; set; }
    [ObservableProperty] public partial DeinterlaceMode Deinterlace { get; set; }
    [ObservableProperty] public partial int Rotation { get; set; }
    [ObservableProperty] public partial bool Mirror { get; set; }
    [ObservableProperty] public partial string CapabilitiesText { get; set; } = "";

    // ---- status -----------------------------------------------------------------------------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(GoLiveCommand), nameof(EndCommand), nameof(RefreshDevicesCommand), nameof(ResumeCommand), nameof(TestRecordingCommand), nameof(TogglePauseCommand))]
    public partial bool IsLive { get; set; }

    /// <summary>FR-LIVE-06 "We'll be right back" is showing to guests.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseLabel))]
    public partial bool IsPaused { get; set; }

    public string PauseLabel => IsPaused ? "▶ Back live" : "⏸ Be right back";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(GoLiveCommand), nameof(EndCommand), nameof(RefreshDevicesCommand), nameof(ResumeCommand), nameof(TestRecordingCommand), nameof(TogglePauseCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>An event is Live/Paused but nothing is streaming (crash, app restart): offer Resume or End.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResumeCommand), nameof(EndCommand))]
    public partial LiveEvent? InterruptedEvent { get; set; }

    public bool CanEditSettings => !IsLive && !IsBusy;

    [ObservableProperty] public partial EncoderKind Encoder { get; set; } = EncoderKind.X264;
    [ObservableProperty] public partial string EncoderStatus { get; set; } = "Detecting encoder…";
    [ObservableProperty] public partial ImageSource? PreviewImage { get; set; }
    [ObservableProperty] public partial double LeftDb { get; set; } = AudioLevels.Silence;
    [ObservableProperty] public partial double RightDb { get; set; } = AudioLevels.Silence;
    [ObservableProperty] public partial string LiveTimer { get; set; } = "00:00:00";
    [ObservableProperty] public partial string StatsText { get; set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; set; } = "Ready.";
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    /// <summary>FR-LIVE-07/FR-SRC-09: shown while the stream restarts itself (operator needn't act).</summary>
    [ObservableProperty] public partial string? HealingMessage { get; set; }

    /// <summary>FR-LIVE-05/09/10, NFR-05: disk, battery, Windows Update, CPU warnings.</summary>
    public ObservableCollection<HealthWarning> HealthWarnings { get; } = [];
    [ObservableProperty] public partial string SystemText { get; set; } = "";

    /// <summary>Self-test runs unattended, so it skips the pre-flight dialog.</summary>
    public bool SkipPreflight { get; set; }
    [ObservableProperty] public partial string? ErrorWhatToDo { get; set; }
    [ObservableProperty] public partial string GuestUrl { get; set; } = "";
    [ObservableProperty] public partial string DataFolder { get; set; } = "";

    // ---- lifecycle --------------------------------------------------------------------------
    public async Task InitializeAsync()
    {
        DataFolder = _paths.DataRoot;
        await RefreshEventsAsync();
        await RefreshDevicesAsync();
        await DetectEncoderAsync();
    }

    public async Task RefreshEventsAsync()
    {
        var keep = SelectedEvent?.Id;
        var list = (await _events.ListAsync(EventFilter.Live)).Concat(await _events.ListAsync(EventFilter.Upcoming)).ToList();
        StudioEvents.Clear();
        foreach (var e in list) StudioEvents.Add(e);
        SelectedEvent = StudioEvents.FirstOrDefault(e => e.Id == keep) ?? StudioEvents.FirstOrDefault();
        // Interrupted = on air but no live session in charge (crash / app closed). During self-healing the session
        // still owns the event, so no "Resume" is offered.
        InterruptedEvent = _live.LiveEventId is null && !_runner.IsRunning ? list.FirstOrDefault(e => EventStateMachine.IsOnAir(e.State)) : null;
        await UpdateGuestUrlAsync();
    }

    public void Select(Guid eventId)
    {
        SelectedEvent = StudioEvents.FirstOrDefault(e => e.Id == eventId) ?? SelectedEvent;
    }

    partial void OnSelectedEventChanged(LiveEvent? value)
    {
        _ = UpdateGuestUrlAsync();
        if (Moderation.EventId != value?.Id) _ = Moderation.ShowAsync(value?.Id);
    }

    private async Task UpdateGuestUrlAsync()
    {
        if (SelectedEvent is not { } e) { GuestUrl = ""; return; }
        var access = await _events.GetActiveAccessAsync(e.Id);
        GuestUrl = access is null ? "" : _events.LinkUrl(_links.BaseUrl, e, access);
    }

    public void ReportError(string message, string whatToDo)
    {
        ErrorMessage = message;
        ErrorWhatToDo = "What to do: " + whatToDo;
    }

    private void ClearError()
    {
        ErrorMessage = null;
        ErrorWhatToDo = null;
    }

    private async Task DetectEncoderAsync()
    {
        try
        {
            var results = await _encoderProbe.ProbeAsync();
            Encoder = EncoderProbe.Best(results);
            _settings.DetectedEncoder = Encoder;
            SaveSettings();
            EncoderStatus = $"Encoder: {Encoder.DisplayName()}" + (Encoder.IsHardware() ? "" : " — no hardware encoder found; CPU use will be higher.");
        }
        catch (FileNotFoundException ex)
        {
            EncoderStatus = "Encoder: FFmpeg missing";
            ReportError(ex.Message, "Reinstall EventStudio so ffmpeg.exe is present next to the app.");
        }
    }

    // ---- devices (FR-SRC-01/02/04/10) ---------------------------------------------------
    private bool CanRefresh() => CanEditSettings;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshDevicesAsync()
    {
        IsBusy = true;
        try
        {
            var all = await _devices.ListDevicesAsync();
            var keepVideo = SelectedVideo?.Device?.Name ?? _settings.LastVideoDevice;
            var keepAudio = SelectedAudio?.Device?.Name ?? _settings.LastAudioDevice;

            VideoDevices.Clear();
            foreach (var d in all.Where(d => d.Kind.HasFlag(DeviceKind.Video))) VideoDevices.Add(new DeviceOption(d.Name, d));
            AudioDevices.Clear();
            AudioDevices.Add(new DeviceOption("(No microphone – silent)", null));
            foreach (var d in all.Where(d => d.Kind.HasFlag(DeviceKind.Audio))) AudioDevices.Add(new DeviceOption(d.Name, d));

            SelectedVideo = VideoDevices.FirstOrDefault(v => v.Device?.Name == keepVideo) ?? VideoDevices.FirstOrDefault();
            SelectedAudio = AudioDevices.FirstOrDefault(a => a.Device?.Name == keepAudio) ?? AudioDevices.Skip(1).FirstOrDefault() ?? AudioDevices[0];
            _capsCache.Clear();
            StatusMessage = VideoDevices.Count == 0 && IsDirectShow
                ? "No camera found. Plug in the camera or capture dongle and press Refresh, or choose Test pattern."
                : $"Found {VideoDevices.Count} camera(s) and {AudioDevices.Count - 1} microphone(s).";
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogError(ex, "Device enumeration failed");
            ReportError("Could not list cameras.", "Make sure ffmpeg.exe is installed with EventStudio, then press Refresh.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void OnDevicesChanged()
    {
        if (IsLive)
        {
            _logger.LogWarning("Device change detected while live"); // FR-SRC-09 auto-reconnect is M3
            return;
        }
        if (RefreshDevicesCommand.CanExecute(null)) RefreshDevicesCommand.Execute(null);
    }

    partial void OnSelectedVideoChanged(DeviceOption? value) => _ = LoadCapabilitiesAsync(value?.Device);

    partial void OnSelectedSourceKindChanged(SourceKindOption value)
    {
        UpdatePhonePreview();
        UpdatePhoneLimits();
    }

    /// <summary>
    /// D-061: send the phone's own video to guests (no re-encode). The phone then sends at the Studio's quality preset
    /// (its resolution and bitrate) — what guests download. Off: the PC re-encodes into a fixed 16:9 frame as before.
    /// </summary>
    [ObservableProperty] public partial bool PhonePassThrough { get; set; }

    partial void OnPhonePassThroughChanged(bool value) => UpdatePhoneLimits();
    partial void OnSelectedPresetChanged(PresetSettings value) => UpdatePhoneLimits();

    private void UpdatePhoneLimits()
    {
        if (_phone is null || SelectedPreset is null || SelectedSourceKind is null) return; // during construction
        _phone.SetLimits(IsPhone && PhonePassThrough
            ? new EventStudio.Core.Phone.PhoneLimits(SelectedPreset.Width, SelectedPreset.Height, SelectedPreset.VideoKbps)
            : null);
    }
    partial void OnIsLiveChanged(bool value) => UpdatePhonePreview();

    /// <summary>
    /// D-051: show the phone's picture while it is connected and not live, so the shot can be framed before Go Live.
    /// Stopped while live or testing (that pipeline previews) and when another source is chosen.
    /// </summary>
    private void UpdatePhonePreview()
    {
        if (_phonePreview is null) return; // during construction
        var want = IsPhone && !IsLive && _phone.Status.Connected && _locator.FindFfmpeg() is not null;
        if (!want)
        {
            if (_phonePreview.IsRunning) _ = _phonePreview.StopAsync();
            return;
        }
        // Status updates arrive every second: don't restart a preview that just failed more than every 5 s.
        if (_phonePreview.IsRunning || DateTime.UtcNow - _phonePreviewStarted < TimeSpan.FromSeconds(5)) return;
        _phonePreviewStarted = DateTime.UtcNow;
        try { _phonePreview.Start(_phone.ReadUrl); }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Phone preview failed to start");
        }
    }

    private bool IsAmbiguous(CaptureDevice d) => VideoDevices.Count(v => v.Device?.Name == d.Name) > 1;

    private async Task<IReadOnlyList<VideoCapability>> GetCapabilitiesAsync(CaptureDevice device)
    {
        var key = device.AlternativeName ?? device.Name;
        if (_capsCache.TryGetValue(key, out var caps)) return caps;
        caps = await _devices.ListVideoCapabilitiesAsync(device, IsAmbiguous(device));
        _capsCache[key] = caps;
        return caps;
    }

    private async Task LoadCapabilitiesAsync(CaptureDevice? device)
    {
        if (device is null) { CapabilitiesText = ""; return; }
        try
        {
            var caps = await GetCapabilitiesAsync(device);
            CapabilitiesText = caps.Count == 0
                ? "Supported modes: unknown (the driver did not report them)."
                : "Supported modes: " + string.Join(", ", caps
                    .GroupBy(c => (c.Width, c.Height))
                    .OrderByDescending(g => g.Key.Width * g.Key.Height)
                    .Take(6)
                    .Select(g => $"{g.Key.Width}×{g.Key.Height} ≤{g.Max(c => c.MaxFps):0.#}fps"));
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
        {
            CapabilitiesText = "";
        }
    }

    // ---- go live / end / resume (FR-LIVE-02, FR-LIVE-07, FR-OPS-04) ------------------------
    private bool CanGoLive() => !IsLive && !IsBusy && SelectedEvent is not null && InterruptedEvent is null;
    private bool CanTest() => !IsLive && !IsBusy && InterruptedEvent is null;
    private bool CanEnd() => (IsLive || InterruptedEvent is not null) && !IsBusy;
    private bool CanResume() => !IsLive && !IsBusy && InterruptedEvent is not null;

    [RelayCommand(CanExecute = nameof(CanGoLive))]
    private async Task GoLiveAsync()
    {
        if (SelectedEvent is not { } e) return;
        if (!SkipPreflight && !await RunPreflightAsync(e)) return;
        await StartAsync(e.Id);
    }

    /// <summary>FR-LIVE-01: checklist; ❌ critical blocks, other ❌ need "Go live anyway"; PRIV-04 consent tick.</summary>
    private async Task<bool> RunPreflightAsync(LiveEvent e)
    {
        var devicePresent = true;
        if (SelectedSourceKind.Kind == SourceKind.DirectShow)
        {
            var devices = await _devices.ListDevicesAsync();
            devicePresent = SelectedVideo?.Device is { } v && devices.Any(d => d.Name == v.Name && d.Kind.HasFlag(DeviceKind.Video));
        }
        else if (SelectedSourceKind.Kind == SourceKind.Phone)
        {
            devicePresent = _phone.Status.Connected; // the phone page must be sending before going live
        }
        var expected = e.ViewerCap is { } cap ? Math.Min(cap, e.ExpectedViewers) : e.ExpectedViewers;
        var items = HealthRules.Preflight(new PreflightInput(
            SelectedSourceKind.Kind, devicePresent, SelectedAudio?.Device is not null, _locator.FindFfmpeg() is not null,
            _web.IsRunning, !_links.IsLanOnly, SelectedPreset, 8000, 192, TimeSpan.FromMinutes(Math.Max(30, e.DurationMin)),
            _settings.UploadMbps, expected, SystemStatus.Read(_paths.DataRoot), CloudDelivery: _cloud.Origin is not null));
        var dlg = new Views.PreflightWindow(e.Title, items) { Owner = Application.Current.MainWindow };
        return dlg.ShowDialog() == true;
    }

    private bool _masterStopRequested;

    private async Task CheckHealthAsync()
    {
        var snap = await Task.Run(() => SystemStatus.Read(_paths.DataRoot));
        var perHour = (long)((SelectedPreset.VideoKbps + SelectedPreset.AudioKbps + 8192) * 1000 / 8 * 3600.0);
        var warnings = HealthRules.Live(snap, IsLive, perHour);
        HealthWarnings.Clear();
        foreach (var w in warnings) HealthWarnings.Add(w);
        SystemText = $"CPU {snap.CpuPercent:0}%  ·  Disk free {(snap.FreeBytes == long.MaxValue ? 0 : snap.FreeBytes / 1e9):0} GB";

        // NFR-05: below 2 GB stop the master (not the live stream).
        if (IsLive && snap.FreeBytes < HealthRules.StopMasterBytes && !_live.MasterRecordingStopped && !_masterStopRequested)
        {
            _masterStopRequested = true;
            await _live.StopMasterRecordingAsync();
        }
        if (!IsLive) _masterStopRequested = false;
    }

    [RelayCommand(CanExecute = nameof(CanResume))]
    private async Task ResumeAsync()
    {
        if (InterruptedEvent is { } e) await StartAsync(e.Id);
    }

    private async Task StartAsync(Guid eventId, StreamProfile? savedProfile = null)
    {
        ClearError();
        IsBusy = true;
        try
        {
            var profile = savedProfile ?? await BuildProfileAsync();
            if (profile is null) return;
            if (savedProfile is null) SaveSettings();

            await _live.GoLiveAsync(eventId, profile);
            HealingMessage = null;
            _liveStartedUtc = DateTime.UtcNow;
            _lastSegmentBytes = 0;
            _lastBytesSampleUtc = _liveStartedUtc;
            _lastRate = null;
            _lastProgress = null;
            InterruptedEvent = null;
            IsLive = true;
            PowerManagement.PreventSleep(true);
            _clock.Start();
            Select(eventId);
            StatusMessage = "LIVE — guests with the link can watch now." +
                            (_links.IsLanOnly ? " (Link works on this Wi-Fi only until a domain is set up.)" : "") +
                            (PowerManagement.IsOnBattery() ? "  ⚠ On battery: plug in the charger." : "");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            _logger.LogError(ex, "Go Live failed");
            ReportError("Could not start the stream: " + ex.Message,
                "Check the camera is plugged in and not open in another app (Camera, Teams, Zoom), then try again.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<StreamProfile?> BuildProfileAsync()
    {
        SourceSpec source;
        switch (SelectedSourceKind.Kind)
        {
            case SourceKind.DirectShow:
                if (SelectedVideo?.Device is not { } video)
                {
                    ReportError("No camera selected.", "Plug in the camera, press Refresh, and choose it in the list.");
                    return null;
                }
                var caps = await GetCapabilitiesAsync(video);
                var cap = CapabilitySelector.Select(caps, SelectedResolution.Width, SelectedResolution.Height, SelectedFps);
                if (cap is not null && (cap.Width != SelectedResolution.Width || cap.Height != SelectedResolution.Height || !cap.SupportsFps(SelectedFps)))
                {
                    StatusMessage = $"Camera does not support {SelectedResolution.Label} at {SelectedFps} fps — using {cap.Width}×{cap.Height} {cap.FormatLabel}.";
                }
                source = new SourceSpec
                {
                    Kind = SourceKind.DirectShow,
                    VideoDevice = video.FfmpegId(IsAmbiguous(video)),
                    AudioDevice = SelectedAudio?.Device?.FfmpegId(AudioDevices.Count(a => a.Device?.Name == SelectedAudio.Device.Name) > 1),
                    Capability = cap,
                };
                break;
            case SourceKind.Network:
                source = new SourceSpec { Kind = SourceKind.Network, Url = NetworkUrl.Trim() };
                break;
            case SourceKind.Phone:
                // Read from the WebRTC relay (D-050). The page always sends an audio track (silent if the mic is refused).
                source = new SourceSpec { Kind = SourceKind.Phone, Url = _phone.ReadUrl, NetworkHasAudio = true, PassThrough = PhonePassThrough };
                break;
            default:
                source = SourceSpec.TestPattern();
                break;
        }

        return new StreamProfile
        {
            Source = source,
            CaptureWidth = SelectedResolution.Width,   // phones send their own size; their recording is a copy (D-050)
            CaptureHeight = SelectedResolution.Height,
            Fps = SelectedFps,
            Preset = SelectedPreset.Preset,
            Encoder = Encoder,
            AudioDelayMs = AudioDelayMs,
            Deinterlace = Deinterlace,
            RotationDegrees = Rotation,
            Mirror = Mirror,
        };
    }

    private bool CanPause() => IsLive && !IsBusy && _live.IsStreaming;

    /// <summary>FR-LIVE-06: guests see "We'll be right back"; the video keeps running (e.g. while moving the camera).</summary>
    [RelayCommand(CanExecute = nameof(CanPause))]
    private async Task TogglePauseAsync()
    {
        try
        {
            await _live.SetPausedAsync(!IsPaused);
            IsPaused = !IsPaused;
            StatusMessage = IsPaused ? "Guests see \"We'll be right back\". Press Back live when ready." : "Back live.";
        }
        catch (InvalidOperationException ex)
        {
            ReportError("Could not change pause: " + ex.Message, "Try again.");
        }
    }

    [RelayCommand(CanExecute = nameof(CanEnd))]
    private async Task EndAsync() => await EndCoreAsync(confirm: true);

    public async Task EndCoreAsync(bool confirm)
    {
        if (confirm && MessageBox.Show("End the event?\n\nGuests will see the replay page.", "End event",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Ending the event and saving the recording…";
        try
        {
            var endedId = _live.LiveEventId;
            var finalise = await _live.EndAsync();
            if (endedId is { } id) await Moderation.FlushWatchTimeAsync(id);
            StatusMessage = "Event ended. Guests now see the replay. Finalising the recording in the background…";
            _ = finalise;
        }
        catch (InvalidOperationException ex)
        {
            ReportError("Could not end the event: " + ex.Message, "Try again; if it keeps failing, restart EventStudio.");
        }
        finally
        {
            EndLiveUi();
            InterruptedEvent = null;
            IsBusy = false;
            await RefreshEventsAsync();
        }
    }

    private void EndLiveUi()
    {
        IsPaused = false;
        HealingMessage = null;
        _clock.Stop();
        PowerManagement.PreventSleep(false);
        IsLive = false;
        LeftDb = RightDb = AudioLevels.Silence;
        PreviewImage = null;
    }

    private void OnHealing(Guid eventId, int attempt, TimeSpan delay, string reason) => _ui.BeginInvoke(() =>
    {
        HealingMessage = attempt <= 1
            ? $"The stream stopped and is restarting by itself (in {delay.TotalSeconds:0} s). Guests keep their page."
            : $"Still reconnecting (attempt {attempt}). If the camera or capture dongle was unplugged, plug it back in — " +
              "guests see \"We'll be right back\" until it works again.";
        _logger.LogWarning("Self-healing attempt {Attempt}: {Reason}", attempt, reason);
    });

    // ---- live feedback -------------------------------------------------------------------
    private void OnClockTick()
    {
        var elapsed = DateTime.UtcNow - _liveStartedUtc;
        LiveTimer = elapsed.ToString(@"hh\:mm\:ss");

        // HLS progress reports bitrate=N/A, so measure it from the segments written (D-011).
        var now = DateTime.UtcNow;
        var dir = _live.LiveEventId is { } id ? _paths.EventLiveDir(id) : null;
        if (dir is not null && (now - _lastBytesSampleUtc).TotalSeconds >= 4)
        {
            var bytes = HlsPlaylist.TotalSegmentBytes(dir);
            var seconds = (now - _lastBytesSampleUtc).TotalSeconds;
            if (_lastSegmentBytes > 0 && bytes > _lastSegmentBytes)
            {
                _lastRate = $"{(bytes - _lastSegmentBytes) * 8 / seconds / 1_000_000:0.0} Mbps";
            }
            _lastSegmentBytes = bytes;
            _lastBytesSampleUtc = now;
        }

        CloudText = CloudStatusText(_cloud.Status, DateTimeOffset.UtcNow);
        var p = _lastProgress;
        StatsText = p is null
            ? "Starting…"
            : $"Encoder FPS {p.Fps:0.#}   ·   Outgoing {_lastRate ?? "…"}   ·   Dropped {p.DropFrames}   ·   Duplicated {p.DupFrames}   ·   Speed {p.Speed:0.00}×";
    }

    // ---- cloud delivery (D-065) ----
    private readonly EventStudio.Media.Cloud.CloudMirror _cloud;
    [ObservableProperty] public partial string? CloudText { get; set; }
    [ObservableProperty] public partial bool CloudProblem { get; set; }

    private string? CloudStatusText(EventStudio.Media.Cloud.CloudMirrorStatus s, DateTimeOffset now)
    {
        CloudProblem = s.Active ? !s.Healthy : s.OffReason?.Problem == true;
        if (!s.Active) return s.OffReason is { } off ? $"🖥️ Guests watch from this PC — {off.Text}." : null;
        if (!s.Healthy)
            return $"⚠️ Cloud uploads are failing — new guests watch from this PC (limited by your upload). {s.LastError}";
        if (s.LastUploadAt is not { } last) return "☁️ Cloud delivery: starting the first upload…";
        var ago = Math.Max(0, (now - last).TotalSeconds);
        return $"☁️ Guests watch from the cloud   ·   last upload {ago:0}s ago   ·   {s.SegmentsUploaded} chunks, {s.BytesUploaded / 1e6:0} MB uploaded";
    }

    private void OnLevels(AudioLevels l) => _ui.BeginInvoke(DispatcherPriority.Background, () =>
    {
        LeftDb = l.LeftDb;
        RightDb = l.RightDb;
    });

    private int _previewCounter;

    private void OnPreviewFrame(byte[] jpeg)
    {
        if (!UiPerformance.WindowVisible) return; // minimized: nobody sees it
        if (UiPerformance.LowPower && (Interlocked.Increment(ref _previewCounter) & 1) == 1) return; // 5 of 10 fps
        if (Interlocked.Exchange(ref _previewPending, 1) == 1) return; // drop frames if the UI is behind
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(jpeg);
            bmp.EndInit();
            bmp.Freeze();
            _ui.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (IsLive || _phonePreview.IsRunning) PreviewImage = bmp;
                Interlocked.Exchange(ref _previewPending, 0);
            });
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException)
        {
            Interlocked.Exchange(ref _previewPending, 0);
        }
    }

    // ---- misc commands --------------------------------------------------------------------
    [RelayCommand]
    private void CopyGuestUrl()
    {
        if (!string.IsNullOrEmpty(GuestUrl)) Clipboard.SetText(GuestUrl);
    }

    [RelayCommand]
    private void OpenGuestUrl()
    {
        if (!string.IsNullOrEmpty(GuestUrl)) Process.Start(new ProcessStartInfo(GuestUrl) { UseShellExecute = true });
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        Directory.CreateDirectory(_paths.DataRoot);
        Process.Start(new ProcessStartInfo(_paths.DataRoot) { UseShellExecute = true });
    }

    private void SaveSettings()
    {
        _settings.LastSourceKind = SelectedSourceKind.Kind;
        _settings.LastVideoDevice = SelectedVideo?.Device?.Name;
        _settings.LastAudioDevice = SelectedAudio?.Device?.Name;
        _settings.LastNetworkUrl = NetworkUrl;
        _settings.CaptureWidth = SelectedResolution.Width;
        _settings.CaptureHeight = SelectedResolution.Height;
        _settings.Fps = SelectedFps;
        _settings.Preset = SelectedPreset.Preset;
        _settings.AudioDelayMs = AudioDelayMs;
        _settings.Deinterlace = Deinterlace;
        _settings.RotationDegrees = Rotation;
        _settings.Mirror = Mirror;
        _settings.PhonePassThrough = PhonePassThrough;
        try
        {
            _store.Save(_settings);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not save settings");
        }
    }

    /// <summary>FR-OPS-04: after a crash or power cut, continue the interrupted event with the same camera settings.</summary>
    public async Task AutoResumeAsync(LiveMarker marker)
    {
        if (InterruptedEvent?.Id != marker.EventId) return;
        _logger.LogWarning("Resuming event {EventId} automatically after an unexpected shutdown", marker.EventId);
        await StartAsync(marker.EventId, marker.Profile);
        if (IsLive) StatusMessage = "EventStudio closed unexpectedly — the stream was resumed automatically.";
    }

    /// <summary>FR-SETUP step 3: record 10 s from the selected camera/microphone and play it back.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestRecordingAsync()
    {
        ClearError();
        IsBusy = true;
        try
        {
            var profile = await BuildProfileAsync();
            if (profile is null) return;
            StatusMessage = "Recording a 10-second test… say something and wave at the camera.";
            IsLive = true; // shows preview + meters
            var cmd = _runner.Start("camera-test", profile, freshPlaylist: true);
            await Task.Delay(TimeSpan.FromSeconds(10));
            await _runner.StopAsync();
            var file = cmd.MasterPath;
            if (file is not null && File.Exists(file) && new FileInfo(file).Length > 0)
            {
                StatusMessage = "Test recording saved — it opens in your video player now. Check the picture and the sound.";
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            }
            else
            {
                ReportError("The test recording is empty.", "Check the camera is on and not used by another app, then try again.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            ReportError("The camera test failed: " + ex.Message, "Check the camera is plugged in and not open in another app, then try again.");
        }
        finally
        {
            IsLive = false;
            PreviewImage = null;
            LeftDb = RightDb = AudioLevels.Silence;
            IsBusy = false;
        }
    }

    /// <summary>Self-test: choose the source without operator input (test pattern unless a camera is requested and present).</summary>
    // ---- phone camera (FR-PHONE-01/04/06) ---------------------------------------------------
    [ObservableProperty] public partial ImageSource? PhoneQr { get; set; }
    [ObservableProperty] public partial string? PhonePairUrl { get; set; }
    [ObservableProperty] public partial string? PhoneHint { get; set; }
    [ObservableProperty] public partial string PhoneStatus { get; set; } = "No phone connected. Press \"Pair phone\" and scan the QR code with the phone.";
    [ObservableProperty] public partial bool PhoneConnected { get; set; }

    /// <summary>Shows a single-use QR code (10 minutes) that opens the camera page on the phone, signed in to this event.</summary>
    [RelayCommand]
    private void PairPhone()
    {
        ClearError();
        var e = _live.LiveEventId is { } liveId ? StudioEvents.FirstOrDefault(x => x.Id == liveId) ?? SelectedEvent : SelectedEvent;
        if (e is null) { ReportError("Choose an event first.", "Pick the event in the list above, then press Pair phone."); return; }
        if (_web.Cameras is not { } cameras) { ReportError("The guest web server isn't running.", "Check Settings → Internet access, then try again."); return; }
        PhonePairUrl = $"{_links.BaseUrl}/camera/pair/{cameras.CreatePairingCode(e.Id)}";
        PhoneQr = ToImage(EventService.QrPng(PhonePairUrl, 6));
        PhoneHint = _links.IsLanOnly
            ? "⚠ Phones only allow the camera on secure https:// addresses. Set up your domain in Settings → Internet access first — " +
              "until then the phone shows how to fix it."
            : $"Scan with the phone's camera app within 10 minutes (works once). The phone streams to \"{e.Title}\" only.";
    }

    [RelayCommand]
    private void CopyPhonePairUrl()
    {
        if (!string.IsNullOrEmpty(PhonePairUrl)) Clipboard.SetText(PhonePairUrl);
        StatusMessage = "Pairing link copied — send it to the phone and open it there within 10 minutes (it works once).";
    }

    [RelayCommand]
    private void OpenPhonePairUrl()
    {
        if (!string.IsNullOrEmpty(PhonePairUrl)) Process.Start(new ProcessStartInfo(PhonePairUrl) { UseShellExecute = true });
    }

    // ---- host page on a phone (D-062) ----------------------------------------------------
    [ObservableProperty] public partial string? HostLoginUrl { get; set; }
    [ObservableProperty] public partial BitmapImage? HostQr { get; set; }
    [ObservableProperty] public partial string? HostHint { get; set; }

    /// <summary>Single-use sign-in link (10 minutes) for the host page: create events, share links, use the phone as the camera.</summary>
    [RelayCommand]
    private void ShowHostLogin()
    {
        ClearError();
        if (_web.Hosts is not { } hosts) { ReportError("The guest web server isn't running.", "Check Settings → Internet access, then try again."); return; }
        HostLoginUrl = $"{_links.BaseUrl}/host/login/{hosts.CreateLoginCode()}";
        HostQr = ToImage(EventService.QrPng(HostLoginUrl, 6));
        HostHint = _links.IsLanOnly
            ? "⚠ The host page needs a secure https:// address. Set up your domain in Settings → Internet access first."
            : "Scan with your own phone within 10 minutes (works once). It stays signed in for 30 days. Only share this with people you trust to run your events.";
    }

    [RelayCommand]
    private void CopyHostLogin()
    {
        if (string.IsNullOrEmpty(HostLoginUrl)) return;
        Clipboard.SetText(HostLoginUrl);
        StatusMessage = "Host sign-in link copied — open it on your phone within 10 minutes (it works once).";
    }

    [RelayCommand]
    private void HideHostLogin()
    {
        HostLoginUrl = null;
        HostQr = null;
        HostHint = null;
    }

    [RelayCommand]
    private void SignOutHostDevices()
    {
        if (_web.Hosts is not { } hosts) { ReportError("The guest web server isn't running.", "Check Settings → Internet access, then try again."); return; }
        hosts.SignOutAll();
        HideHostLogin();
        StatusMessage = "All phones are signed out of the host page. Show a new sign-in link to sign one in again.";
    }

    /// <summary>FR-PHONE-06: the phone loses access at once; pair again to reconnect.</summary>
    [RelayCommand]
    private async Task DisconnectPhoneAsync()
    {
        var id = _live.LiveEventId ?? SelectedEvent?.Id;
        if (id is null || _web.Cameras is not { } cameras) return;
        await cameras.DisconnectAsync(id.Value);
        PhoneQr = null;
        PhonePairUrl = null;
        PhoneHint = null;
        StatusMessage = "Phone disconnected. Press \"Pair phone\" to connect a phone again.";
    }

    private void UpdatePhoneStatus()
    {
        var s = _phone.Status;
        PhoneConnected = s.Connected;
        if (s.Connected)
        {
            PhoneQr = null; // paired: the QR has done its job
            PhoneHint = null;
        }
        PhoneStatus = _phone.UnavailableReason is { } why ? "⚠ " + why
            : !s.Connected ? "No phone connected. Press \"Pair phone\" and scan the QR code with the phone."
            : s.LastDataAt is null ? "📱 Phone connected — waiting for video…"
            : $"📱 Phone sending video{(s.MimeType is null ? "" : $" ({s.MimeType})")}, {s.BytesReceived / 1_000_000.0:0} MB received" +
              (s.FeedingPipeline && IsLive ? " — on air" : "");
        UpdatePhonePreview();
    }

    /// <summary>Phone pressed Go Live (FR-PHONE-04). The phone page has asked for the consent confirmation (PRIV-04).</summary>
    public async Task<string?> GoLiveFromPhoneAsync(Guid eventId)
    {
        if (IsLive) return _live.LiveEventId == eventId ? null : "Another event is live on the PC. End it there first.";
        if (IsBusy) return "EventStudio is busy — try again in a moment.";
        if (InterruptedEvent is { } stuck && stuck.Id != eventId) return $"\"{stuck.Title}\" is still on air. End or resume it on the PC first.";
        if (_locator.FindFfmpeg() is null) return "FFmpeg is missing on the PC. Reinstall EventStudio.";
        if (!_phone.Status.Connected) return "Start the camera on this phone first.";
        await RefreshEventsAsync();
        Select(eventId);
        SelectedSourceKind = SourceKinds.First(k => k.Kind == SourceKind.Phone);
        await StartAsync(eventId);
        return IsLive ? null : ErrorMessage ?? "Could not go live — check EventStudio on the PC.";
    }

    public async Task<string?> SetPausedFromPhoneAsync(Guid eventId, bool paused)
    {
        if (!IsLive || _live.LiveEventId != eventId) return "This event isn't live.";
        if (IsPaused != paused) await TogglePauseAsync();
        return IsPaused == paused ? null : ErrorMessage ?? "Could not change pause.";
    }

    public async Task<string?> EndFromPhoneAsync(Guid eventId)
    {
        if (_live.LiveEventId != eventId && InterruptedEvent?.Id != eventId) return "This event isn't live.";
        await EndCoreAsync(confirm: false);
        return null;
    }

    private static BitmapImage ToImage(byte[] png)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(png);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Self-test "phone" mode: the phone page (driven by the E2E script) streams and presses Go Live.</summary>
    public void UsePhoneSource()
    {
        SelectedSourceKind = SourceKinds.First(s => s.Kind == SourceKind.Phone);
    }

    public void UseSelfTestSource(bool useCamera)
    {
        var kind = useCamera && VideoDevices.Count > 0 ? SourceKind.DirectShow : SourceKind.TestPattern;
        SelectedSourceKind = SourceKinds.First(s => s.Kind == kind);
        SelectedResolution = ResolutionOption.P720;
        if (kind == SourceKind.TestPattern)
        {
            // The generated pattern plus two 720p encodes ran at ~0.78× real time on the 2-core CI runner, so the
            // measured delay grew to 17 s (D-055). 480p checks the same path at about half the CPU; the camera
            // self-test keeps covering 720p.
            SelectedResolution = new ResolutionOption(854, 480, "480p (854×480)");
            SelectedPreset = QualityPresets.Weak;
        }
    }
}
