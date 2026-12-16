using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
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
/// live status, resume after a crash or restart. D-111: Go live, pause and End go through <see cref="LiveControl"/>,
/// which the paired phone uses too; this screen follows its changes. Split by topic: this file (selections, status,
/// going live), <c>.Sources</c> (cameras, profile, phone preview), <c>.Feedback</c> (timer, stats, cloud, meters,
/// health) and <c>.Phone</c> (pairing and the phone's status).
/// </summary>
public sealed partial class StudioViewModel : ObservableObject
{
    private readonly IDeviceService _devices;
    private readonly IEncoderProbe _encoderProbe;
    private readonly LivePipelineRunner _runner;
    private readonly LiveSessionService _live;
    private readonly LiveControl _control;
    private readonly EventService _events;
    private readonly LinkService _links;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly AppPaths _paths;
    private readonly ILogger<StudioViewModel> _logger;
    private readonly WebHostController _web;
    private readonly PhoneRelay _phone;
    private readonly PhonePreview _phonePreview;
    private readonly FfmpegLocator _locator;
    private readonly DispatcherTimer _health;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _clock;
    private bool _localBusy; // this screen's own work (device list, camera test); Go live/End busy comes from LiveControl
    private bool _testing;   // the camera test shows preview and meters like live, without LiveControl
    private readonly bool _constructed;

    public StudioViewModel(
        IDeviceService devices, IEncoderProbe encoderProbe, LivePipelineRunner runner, LiveSessionService live, LiveControl control,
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
        _control = control;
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
        GuestRenditions = settings.GuestRenditions;
        _constructed = true; // from here on, choices are copied to the settings as they change
        UpdatePhoneLimits();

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
        _control.Changed += () => _ui.BeginInvoke(SyncFromControl);
        _control.Ended += id => _ui.BeginInvoke(async () => await OnEndedAsync(id));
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

    /// <summary>
    /// D-061: send the phone's own video to guests (no re-encode). The phone then sends at the Studio's quality preset
    /// (its resolution and bitrate) — what guests download. Off: the PC re-encodes into a fixed 16:9 frame as before.
    /// </summary>
    [ObservableProperty] public partial bool PhonePassThrough { get; set; }

    /// <summary>D-097: with pass-through, the PC also makes 720p/480p copies for guests with slow internet.</summary>
    [ObservableProperty] public partial bool GuestRenditions { get; set; }

    /// <summary>The choices that shape the stream; kept in the settings as they change so the phone's Go live uses them (D-111).</summary>
    private static readonly HashSet<string> StreamChoices =
    [
        nameof(SelectedResolution), nameof(SelectedFps), nameof(SelectedPreset), nameof(AudioDelayMs), nameof(Deinterlace),
        nameof(Rotation), nameof(Mirror), nameof(PhonePassThrough), nameof(GuestRenditions),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && StreamChoices.Contains(name) && _constructed)
        {
            CopyStreamChoices();
            UpdatePhoneLimits();
        }
    }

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
    [ObservableProperty] public partial string StatusMessage { get; set; } = "Ready.";
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    /// <summary>FR-LIVE-07/FR-SRC-09: shown while the stream restarts itself (operator needn't act).</summary>
    [ObservableProperty] public partial string? HealingMessage { get; set; }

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
        GuestUrl = access is null ? "" : _events.LinkUrl(_links.GuestBaseUrl, e, access);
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

    private void SetBusy(bool busy)
    {
        _localBusy = busy;
        IsBusy = busy || _control.IsBusy;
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

    // ---- go live / end / resume (FR-LIVE-02, FR-LIVE-07, FR-OPS-04) ------------------------
    private bool CanGoLive() => !IsLive && !IsBusy && SelectedEvent is not null && InterruptedEvent is null;
    private bool CanEnd() => (IsLive || InterruptedEvent is not null) && !IsBusy;
    private bool CanResume() => !IsLive && !IsBusy && InterruptedEvent is not null;
    private bool CanPause() => IsLive && !IsBusy && _live.IsStreaming;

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

    [RelayCommand(CanExecute = nameof(CanResume))]
    private async Task ResumeAsync()
    {
        if (InterruptedEvent is { } e) await StartAsync(e.Id);
    }

    private async Task StartAsync(Guid eventId, StreamProfile? savedProfile = null)
    {
        ClearError();
        SetBusy(true);
        try
        {
            var profile = savedProfile ?? await BuildProfileAsync();
            if (profile is null) return;
            if (savedProfile is null) SaveSettings();
            if (await _control.GoLiveAsync(eventId, profile) is { } error)
                ReportError(error, "Check the camera is plugged in and not open in another app (Camera, Teams, Zoom), then try again.");
        }
        finally
        {
            SetBusy(false);
            SyncFromControl(); // at once, not only when the queued Changed arrives: callers read IsLive next
        }
    }

    /// <summary>FR-LIVE-06: guests see "We'll be right back"; the video keeps running (e.g. while moving the camera).</summary>
    [RelayCommand(CanExecute = nameof(CanPause))]
    private async Task TogglePauseAsync()
    {
        if (_control.LiveEventId is not { } id) return;
        if (await _control.SetPausedAsync(id, !IsPaused) is { } error) ReportError(error, "Try again.");
        SyncFromControl();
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

        SetBusy(true);
        StatusMessage = "Ending the event and saving the recording…";
        try
        {
            if (await _control.EndAsync() is { } error)
                ReportError(error, "Try again; if it keeps failing, restart EventStudio.");
        }
        finally
        {
            SetBusy(false);
            SyncFromControl();
            InterruptedEvent = null;
            await RefreshEventsAsync();
        }
    }

    /// <summary>
    /// D-111: this screen shows what <see cref="LiveControl"/> did, whoever asked (this screen or the phone). Runs on the
    /// UI thread; safe to call more than once.
    /// </summary>
    private void SyncFromControl()
    {
        IsBusy = _localBusy || _control.IsBusy;
        if (_testing) return;
        if (IsPaused != _control.IsPaused)
        {
            IsPaused = _control.IsPaused;
            StatusMessage = IsPaused ? "Guests see \"We'll be right back\". Press Back live when ready." : "Back live.";
        }
        if (_control.LiveEventId is { } id && !IsLive) EnterLiveUi(id);
        else if (_control.LiveEventId is null && IsLive) EndLiveUi();
    }

    private void EnterLiveUi(Guid eventId)
    {
        HealingMessage = null;
        ResetLiveStats();
        InterruptedEvent = null;
        IsLive = true; // first: a source change below then doesn't start the phone preview
        // The phone may have started it: show its source, and remember it like a Go live from here would.
        if (_control.Profile?.Source.Kind is { } kind && kind != SelectedSourceKind.Kind)
            SelectedSourceKind = SourceKinds.First(k => k.Kind == kind);
        SaveSettings();
        PowerManagement.PreventSleep(true);
        _clock.Start();
        if (StudioEvents.Any(e => e.Id == eventId)) Select(eventId);
        else _ = RefreshThenSelectAsync(eventId);
        StatusMessage = "LIVE — guests with the link can watch now." +
                        (_links.IsLanOnly ? " (Link works on this Wi-Fi only until a domain is set up.)" : "") +
                        (PowerManagement.IsOnBattery() ? "  ⚠ On battery: plug in the charger." : "");
    }

    private async Task RefreshThenSelectAsync(Guid eventId)
    {
        await RefreshEventsAsync();
        Select(eventId);
    }

    private void EndLiveUi()
    {
        IsPaused = false;
        HealingMessage = null;
        _clock.Stop();
        PowerManagement.PreventSleep(false);
        IsLive = false;
        ClearMeters();
        PreviewImage = null;
    }

    private async Task OnEndedAsync(Guid eventId)
    {
        await Moderation.FlushWatchTimeAsync(eventId);
        StatusMessage = "Event ended. Guests now see the replay. Finalising the recording in the background…";
        InterruptedEvent = null;
        await RefreshEventsAsync();
    }

    private void OnHealing(Guid eventId, int attempt, TimeSpan delay, string reason) => _ui.BeginInvoke(() =>
    {
        HealingMessage = StudioText.Healing(attempt, delay);
        _logger.LogWarning("Self-healing attempt {Attempt}: {Reason}", attempt, reason);
    });

    /// <summary>FR-OPS-04: after a crash or power cut, continue the interrupted event with the same camera settings.</summary>
    public async Task AutoResumeAsync(LiveMarker marker)
    {
        if (InterruptedEvent?.Id != marker.EventId) return;
        _logger.LogWarning("Resuming event {EventId} automatically after an unexpected shutdown", marker.EventId);
        await StartAsync(marker.EventId, marker.Profile);
        if (IsLive) StatusMessage = "EventStudio closed unexpectedly — the stream was resumed automatically.";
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

    /// <summary>The stream choices into the (shared) settings object; written to disk by <see cref="SaveSettings"/>.</summary>
    private void CopyStreamChoices()
    {
        _settings.CaptureWidth = SelectedResolution.Width;
        _settings.CaptureHeight = SelectedResolution.Height;
        _settings.Fps = SelectedFps;
        _settings.Preset = SelectedPreset.Preset;
        _settings.AudioDelayMs = AudioDelayMs;
        _settings.Deinterlace = Deinterlace;
        _settings.RotationDegrees = Rotation;
        _settings.Mirror = Mirror;
        _settings.PhonePassThrough = PhonePassThrough;
        _settings.GuestRenditions = GuestRenditions;
    }

    private void SaveSettings()
    {
        _settings.LastSourceKind = SelectedSourceKind.Kind;
        _settings.LastVideoDevice = SelectedVideo?.Device?.Name;
        _settings.LastAudioDevice = SelectedAudio?.Device?.Name;
        _settings.LastNetworkUrl = NetworkUrl;
        CopyStreamChoices();
        try
        {
            _store.Save(_settings);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not save settings");
        }
    }
}
