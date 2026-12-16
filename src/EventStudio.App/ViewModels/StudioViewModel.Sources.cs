using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using EventStudio.Core.Media;
using EventStudio.Media;
using EventStudio.Media.Devices;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.ViewModels;

/// <summary>Studio screen: cameras and microphones, the stream profile, the phone preview and the camera test.</summary>
public sealed partial class StudioViewModel
{
    private readonly Dictionary<string, IReadOnlyList<VideoCapability>> _capsCache = new();
    private DateTime _phonePreviewStarted;
    private string? _phonePreviewUrl;

    // ---- devices (FR-SRC-01/02/04/10) ---------------------------------------------------
    private bool CanRefresh() => CanEditSettings;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshDevicesAsync()
    {
        SetBusy(true);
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
            SetBusy(false);
        }
    }

    public void OnDevicesChanged()
    {
        if (IsLive)
        {
            // D-114: Windows reports any USB/audio change (headsets, phones charging); the watchdog handles a lost source.
            _logger.LogInformation("Device change detected while live"); // FR-SRC-09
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

    partial void OnIsLiveChanged(bool value) => UpdatePhonePreview();

    /// <summary>D-061: with pass-through the phone sends at the Studio's preset; only while the phone is the source.</summary>
    private void UpdatePhoneLimits()
    {
        if (_phone is null || SelectedPreset is null || SelectedSourceKind is null) return; // during construction
        _phone.SetLimits(IsPhone ? LiveControl.PhoneLimitsFor(_settings) : null);
    }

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
        // D-121: the phone on air changed (backup phone): show that one.
        if (_phonePreview.IsRunning && _phonePreviewUrl != _phone.ReadUrl)
        {
            _ = _phonePreview.StopAsync();
            _phonePreviewStarted = DateTime.MinValue;
            return; // the next status update (within a second) starts the new one
        }
        // Status updates arrive every second: don't restart a preview that just failed more than every 5 s.
        if (_phonePreview.IsRunning || DateTime.UtcNow - _phonePreviewStarted < TimeSpan.FromSeconds(5)) return;
        _phonePreviewStarted = DateTime.UtcNow;
        _phonePreviewUrl = _phone.ReadUrl;
        try { _phonePreview.Start(_phonePreviewUrl); }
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

    /// <summary>The stream profile for the chosen source; the other choices are the same as the phone's Go live uses (D-111).</summary>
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
                CopyStreamChoices();
                source = LiveControl.PhoneSource(_settings, _phone.ReadUrl);
                break;
            default:
                source = SourceSpec.TestPattern();
                break;
        }

        CopyStreamChoices();
        _settings.DetectedEncoder = Encoder;
        return LiveControl.ProfileFrom(_settings, source);
    }

    // ---- camera test (FR-SETUP step 3) -----------------------------------------------------
    private bool CanTest() => !IsLive && !IsBusy && InterruptedEvent is null;

    /// <summary>FR-SETUP step 3: record 10 s from the selected camera/microphone and play it back.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestRecordingAsync()
    {
        ClearError();
        SetBusy(true);
        try
        {
            var profile = await BuildProfileAsync();
            if (profile is null) return;
            StatusMessage = "Recording a 10-second test… say something and wave at the camera.";
            _testing = true;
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
            _testing = false;
            PreviewImage = null;
            ClearMeters();
            SetBusy(false);
        }
    }

    // ---- self-tests ------------------------------------------------------------------------
    /// <summary>Self-test "phone" mode: the phone page (driven by the E2E script) streams and presses Go Live.</summary>
    public void UsePhoneSource()
    {
        SelectedSourceKind = SourceKinds.First(s => s.Kind == SourceKind.Phone);
    }

    /// <summary>Self-test: choose the source without operator input (test pattern unless a camera is requested and present).</summary>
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
