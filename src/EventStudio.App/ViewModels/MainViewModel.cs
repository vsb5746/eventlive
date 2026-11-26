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
using EventStudio.Core.Media;
using EventStudio.Core.Settings;
using EventStudio.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Encoders;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using EventStudio.Network;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.ViewModels;

/// <summary>
/// M0 Studio screen: pick a source, go live to a LAN test stream, watch preview/meters/stats.
/// Event management, pre-flight checks and private links arrive in M1.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>The M0 spike streams into a fixed event folder: events\spike\live.</summary>
    public const string SpikeEventId = "spike";

    private readonly IDeviceService _devices;
    private readonly IEncoderProbe _encoderProbe;
    private readonly LivePipelineRunner _runner;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly AppPaths _paths;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _clock;
    private readonly Dictionary<string, IReadOnlyList<VideoCapability>> _capsCache = new();
    private DateTime _liveStartedUtc;
    private long _lastSegmentBytes;
    private DateTime _lastBytesSampleUtc;
    private int _previewPending;

    public MainViewModel(
        IDeviceService devices,
        IEncoderProbe encoderProbe,
        LivePipelineRunner runner,
        AppSettings settings,
        SettingsStore store,
        AppPaths paths,
        ILogger<MainViewModel> logger)
    {
        _devices = devices;
        _encoderProbe = encoderProbe;
        _runner = runner;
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

        _runner.Progress += OnProgress;
        _runner.Levels += OnLevels;
        _runner.PreviewFrame += OnPreviewFrame;
        _runner.Exited += OnPipelineExited;

        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnClockTick(), _ui);
    }

    // ---- option lists ---------------------------------------------------------------------
    public IReadOnlyList<SourceKindOption> SourceKinds { get; } =
    [
        new(SourceKind.DirectShow, "Camera / capture dongle"),
        new(SourceKind.Network, "Network camera (RTSP/SRT/RTMP)"),
        new(SourceKind.TestPattern, "Test pattern (no camera)"),
    ];
    public ObservableCollection<DeviceOption> VideoDevices { get; } = [];
    public ObservableCollection<DeviceOption> AudioDevices { get; } = [];
    public IReadOnlyList<ResolutionOption> Resolutions { get; } = [ResolutionOption.P1080, ResolutionOption.P720];
    public IReadOnlyList<int> FpsOptions { get; } = [25, 30, 50, 60];
    public IReadOnlyList<PresetSettings> Presets { get; } = QualityPresets.All;
    public IReadOnlyList<DeinterlaceMode> DeinterlaceModes { get; } = Enum.GetValues<DeinterlaceMode>();
    public IReadOnlyList<int> Rotations { get; } = [0, 90, 180, 270];

    // ---- selections -----------------------------------------------------------------------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectShow), nameof(IsNetwork))]
    public partial SourceKindOption SelectedSourceKind { get; set; }

    public bool IsDirectShow => SelectedSourceKind.Kind == SourceKind.DirectShow;
    public bool IsNetwork => SelectedSourceKind.Kind == SourceKind.Network;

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
    [NotifyCanExecuteChangedFor(nameof(GoLiveCommand), nameof(StopCommand), nameof(RefreshDevicesCommand))]
    public partial bool IsLive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings))]
    [NotifyCanExecuteChangedFor(nameof(GoLiveCommand), nameof(StopCommand), nameof(RefreshDevicesCommand))]
    public partial bool IsBusy { get; set; }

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
    [ObservableProperty] public partial string? ErrorWhatToDo { get; set; }
    [ObservableProperty] public partial string GuestUrl { get; set; } = "";
    [ObservableProperty] public partial string DataFolder { get; set; } = "";

    // ---- lifecycle --------------------------------------------------------------------------
    public async Task InitializeAsync()
    {
        DataFolder = _paths.DataRoot;
        var ip = LocalNetwork.GetLanAddresses().FirstOrDefault();
        GuestUrl = ip is null ? $"http://localhost:{_settings.HttpPort}/" : $"http://{ip}:{_settings.HttpPort}/";

        await RefreshDevicesAsync();
        await DetectEncoderAsync();
    }

    /// <summary>Self-test: go live without operator input (test pattern unless a camera is requested and present).</summary>
    public async Task StartSelfTestAsync(bool useCamera)
    {
        var kind = useCamera && VideoDevices.Count > 0 ? SourceKind.DirectShow : SourceKind.TestPattern;
        SelectedSourceKind = SourceKinds.First(s => s.Kind == kind);
        if (kind == SourceKind.DirectShow)
        {
            SelectedResolution = ResolutionOption.P720;
        }
        await GoLiveCommand.ExecuteAsync(null);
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
            StatusMessage = $"Found {VideoDevices.Count} camera(s) and {AudioDevices.Count - 1} microphone(s).";
            if (VideoDevices.Count == 0 && IsDirectShow)
            {
                StatusMessage = "No camera found. Plug in the camera or capture dongle, or choose Test pattern.";
            }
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

    /// <summary>Called by the window when Windows reports a device was plugged/unplugged.</summary>
    public void OnDevicesChanged()
    {
        if (IsLive)
        {
            // FR-SRC-09 (alert + auto-reconnect) is M3; for now just log it.
            _logger.LogWarning("Device change detected while live");
            return;
        }
        if (RefreshDevicesCommand.CanExecute(null)) RefreshDevicesCommand.Execute(null);
    }

    partial void OnSelectedVideoChanged(DeviceOption? value) => _ = LoadCapabilitiesAsync(value?.Device);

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

    // ---- go live / stop -------------------------------------------------------------------
    private bool CanGoLive() => !IsLive && !IsBusy;
    private bool CanStop() => IsLive && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanGoLive))]
    private async Task GoLiveAsync()
    {
        ClearError();
        IsBusy = true;
        try
        {
            var profile = await BuildProfileAsync();
            if (profile is null) return;
            SaveSettings();

            var cmd = _runner.Start(SpikeEventId, profile, freshPlaylist: true);
            _logger.LogInformation("Live (M0 spike) with {Encoder}, preset {Preset}", profile.Encoder, profile.Preset);
            _liveStartedUtc = DateTime.UtcNow;
            _lastSegmentBytes = 0;
            _lastBytesSampleUtc = _liveStartedUtc;
            IsLive = true;
            PowerManagement.PreventSleep(true);
            _clock.Start();
            StatusMessage = "LIVE — open the guest link on a phone on the same Wi-Fi." +
                            (PowerManagement.IsOnBattery() ? "  ⚠ On battery: plug in the charger." : "");
            _logger.LogDebug("FFmpeg command: {Cmd}", cmd);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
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
            default:
                source = SourceSpec.TestPattern();
                break;
        }

        return new StreamProfile
        {
            Source = source,
            CaptureWidth = SelectedResolution.Width,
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

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        var answer = MessageBox.Show("End the stream?\n\nGuests will stop seeing live video.", "End stream",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        IsBusy = true;
        StatusMessage = "Stopping and saving the recording…";
        try
        {
            await _runner.StopAsync();
        }
        finally
        {
            EndLiveUi();
            IsBusy = false;
            StatusMessage = "Stream ended. The recording is in the data folder (events\\spike\\master).";
        }
    }

    private void EndLiveUi()
    {
        _clock.Stop();
        PowerManagement.PreventSleep(false);
        IsLive = false;
        LeftDb = RightDb = AudioLevels.Silence;
    }

    private void OnPipelineExited(int code, bool unexpected)
    {
        if (!unexpected) return;
        _ui.BeginInvoke(() =>
        {
            var last = _runner.RecentLog.LastOrDefault() ?? $"exit code {code}";
            EndLiveUi();
            // FR-LIVE-07 automatic restart arrives in M3; for M0 tell the operator plainly.
            ReportError("The stream stopped unexpectedly: " + last,
                "Check the camera cable and that no other app is using the camera, then press Go Live again.");
            _ = _runner.StopAsync();
        });
    }

    // ---- live feedback -------------------------------------------------------------------
    private void OnProgress(FfmpegProgress p) => _ui.BeginInvoke(() =>
    {
        _lastProgress = p;
    });
    private FfmpegProgress? _lastProgress;

    private void OnClockTick()
    {
        var elapsed = DateTime.UtcNow - _liveStartedUtc;
        LiveTimer = elapsed.ToString(@"hh\:mm\:ss");

        // HLS progress reports bitrate=N/A, so measure it from the segments written.
        var now = DateTime.UtcNow;
        var bytes = HlsPlaylist.TotalSegmentBytes(_paths.EventLiveDir(SpikeEventId));
        var seconds = (now - _lastBytesSampleUtc).TotalSeconds;
        string rate = "…";
        if (seconds >= 4 && bytes > _lastSegmentBytes)
        {
            rate = $"{(bytes - _lastSegmentBytes) * 8 / seconds / 1_000_000:0.0} Mbps";
            _lastSegmentBytes = bytes;
            _lastBytesSampleUtc = now;
            _lastRate = rate;
        }
        else if (_lastRate is not null)
        {
            rate = _lastRate;
        }

        var p = _lastProgress;
        StatsText = p is null
            ? "Starting…"
            : $"Encoder FPS {p.Fps:0.#}   ·   Outgoing {rate}   ·   Dropped {p.DropFrames}   ·   Duplicated {p.DupFrames}   ·   Speed {p.Speed:0.00}×";
    }
    private string? _lastRate;

    private void OnLevels(AudioLevels l) => _ui.BeginInvoke(DispatcherPriority.Background, () =>
    {
        LeftDb = l.LeftDb;
        RightDb = l.RightDb;
    });

    private void OnPreviewFrame(byte[] jpeg)
    {
        // Drop frames if the UI is behind, so preview never builds a backlog.
        if (Interlocked.Exchange(ref _previewPending, 1) == 1) return;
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
                PreviewImage = bmp;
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
    private void CopyGuestUrl() => Clipboard.SetText(GuestUrl);

    [RelayCommand]
    private void OpenGuestUrl() => Process.Start(new ProcessStartInfo(GuestUrl) { UseShellExecute = true });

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
