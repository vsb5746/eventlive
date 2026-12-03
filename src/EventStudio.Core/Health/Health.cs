using EventStudio.Core.Media;
using EventStudio.Core.Planning;

namespace EventStudio.Core.Health;

public enum CheckStatus { Ok, Warning, Fail }

/// <summary>One pre-flight line (FR-LIVE-01). Critical failures cannot be overridden.</summary>
public sealed record PreflightItem(string Name, CheckStatus Status, string Message, bool Critical = false)
{
    public string Icon => Status switch { CheckStatus.Ok => "✅", CheckStatus.Warning => "⚠️", _ => "❌" };
}

/// <summary>What the machine looks like right now (gathered by the desktop app).</summary>
public sealed record SystemSnapshot(
    long FreeBytes,
    bool OnBattery,
    bool UpdateRestartPending,
    bool ActiveHoursSet,
    double CpuPercent);

/// <summary>Everything the pre-flight check needs (FR-LIVE-01).</summary>
public sealed record PreflightInput(
    SourceKind Source,
    bool VideoDevicePresent,
    bool AudioDeviceSelected,
    bool EncoderAvailable,
    bool WebServerRunning,
    bool LinksWorkOnInternet,
    PresetSettings Preset,
    int MasterVideoKbps,
    int MasterAudioKbps,
    TimeSpan PlannedDuration,
    double UploadMbps,
    int ExpectedViewers,
    SystemSnapshot System,
    bool CloudDelivery = false);

public sealed record HealthWarning(string Key, CheckStatus Level, string Message, string WhatToDo);

/// <summary>Pure rules for pre-flight (FR-LIVE-01) and live health warnings (FR-LIVE-05/09/10, NFR-05).</summary>
public static class HealthRules
{
    public const long WarnFreeBytes = 10L * 1000 * 1000 * 1000;   // NFR-05: warn below 10 GB
    public const long StopMasterBytes = 2L * 1000 * 1000 * 1000;  // NFR-05: stop master below 2 GB

    public static IReadOnlyList<PreflightItem> Preflight(PreflightInput i)
    {
        var items = new List<PreflightItem>();
        var gb = i.System.FreeBytes / 1e9;

        items.Add(i.Source == SourceKind.TestPattern
            ? new("Camera", CheckStatus.Warning, "Test pattern selected — guests will see colour bars, not your camera.")
            : i.Source == SourceKind.Phone
                ? i.VideoDevicePresent
                    ? new("Camera", CheckStatus.Ok, "Phone camera connected and sending.")
                    : new("Camera", CheckStatus.Fail, "No phone is sending video. Pair a phone and press Start camera on it.", Critical: true)
            : i.VideoDevicePresent
                ? new("Camera", CheckStatus.Ok, "Camera found.")
                : new("Camera", CheckStatus.Fail, "The selected camera is not connected. Plug it in and press Refresh.", Critical: true));

        items.Add(i.Source == SourceKind.DirectShow && !i.AudioDeviceSelected
            ? new("Sound", CheckStatus.Warning, "No microphone selected — the stream will be silent.")
            : new("Sound", CheckStatus.Ok, "Sound source selected. Check the L/R meters move when someone speaks."));

        items.Add(i.EncoderAvailable
            ? new("Encoder", CheckStatus.Ok, "Video encoder ready.")
            : new("Encoder", CheckStatus.Fail, "FFmpeg is missing or not working. Reinstall EventStudio.", Critical: true));

        var need = CapacityPlanner.EstimateDiskBytes(i.Preset, i.MasterVideoKbps, i.MasterAudioKbps, i.PlannedDuration);
        items.Add(CapacityPlanner.HasEnoughDisk(i.System.FreeBytes, need)
            ? new("Disk space", CheckStatus.Ok, $"{gb:0} GB free; this event needs about {need / 1e9:0.#} GB.")
            : new("Disk space", CheckStatus.Fail,
                $"Only {gb:0.#} GB free; this event needs about {need / 1e9:0.#} GB (plus 50% margin). Free up space or record to another drive."));

        items.Add(i.WebServerRunning
            ? new("Guest website", i.LinksWorkOnInternet ? CheckStatus.Ok : CheckStatus.Warning,
                i.LinksWorkOnInternet ? "Running and reachable by link." : "Running, but links only work on this Wi-Fi (no domain set up).")
            : new("Guest website", CheckStatus.Fail, "The guest website is not running — guests can't watch. Check Settings → ports.", Critical: true));

        if (i.CloudDelivery)
        {
            // D-065: one upload serves every guest; only a single copy has to fit.
            var oneCopy = i.Preset.PerViewerMbps;
            items.Add(i.UploadMbps <= 0 || i.UploadMbps * CapacityPlanner.UsableUploadFraction >= oneCopy
                ? new("Upload speed", CheckStatus.Ok, $"Cloud delivery is on: this PC uploads one copy ({oneCopy:0.#} Mbps) for any number of viewers.")
                : new("Upload speed", CheckStatus.Warning,
                    $"Cloud delivery needs about {oneCopy:0.#} Mbps upload at {i.Preset.Label}; yours is {i.UploadMbps:0.#} Mbps. Choose a lower quality."));
        }
        else if (i.UploadMbps > 0)
        {
            var cap = CapacityPlanner.MaxViewers(i.UploadMbps, i.Preset);
            items.Add(cap >= i.ExpectedViewers
                ? new("Upload speed", CheckStatus.Ok, $"Enough for about {cap} viewers at {i.Preset.Label}.")
                : new("Upload speed", CheckStatus.Warning,
                    $"{i.ExpectedViewers} viewers expected but the upload allows about {cap} at {i.Preset.Label}. Choose a lower quality or set a viewer limit."));
        }
        else
        {
            items.Add(new("Upload speed", CheckStatus.Warning, "Upload speed unknown — enter it in Settings to check capacity."));
        }

        items.Add(i.System.OnBattery
            ? new("Power", CheckStatus.Warning, "Running on battery — plug in the charger.")
            : new("Power", CheckStatus.Ok, "Plugged in."));

        items.Add(i.System.UpdateRestartPending
            ? new("Windows Update", CheckStatus.Warning, "Windows wants to restart for updates — restart before the event or pause updates (Settings → Windows Update → Pause).")
            : !i.System.ActiveHoursSet
                ? new("Windows Update", CheckStatus.Warning, "Active hours not set — Windows might restart during an event. Set them in Settings → Windows Update → Advanced options.")
                : new("Windows Update", CheckStatus.Ok, "No restart pending."));
        return items;
    }

    public static bool CanStart(IReadOnlyList<PreflightItem> items) => !items.Any(x => x.Critical && x.Status == CheckStatus.Fail);
    public static bool NeedsOverride(IReadOnlyList<PreflightItem> items) => items.Any(x => !x.Critical && x.Status == CheckStatus.Fail);

    /// <summary>Warnings while the app runs / is live (FR-LIVE-05/09/10, NFR-05).</summary>
    public static IReadOnlyList<HealthWarning> Live(SystemSnapshot s, bool isLive, long liveBytesPerHour)
    {
        var w = new List<HealthWarning>();
        if (s.FreeBytes < StopMasterBytes)
            w.Add(new("disk", CheckStatus.Fail, $"Disk almost full ({s.FreeBytes / 1e9:0.0} GB free).",
                isLive ? "The full-quality recording was stopped to keep the live stream going. Free up space now." : "Free up space before the next event."));
        else if (s.FreeBytes < WarnFreeBytes)
            w.Add(new("disk", CheckStatus.Warning,
                $"Disk space low: {s.FreeBytes / 1e9:0.0} GB free" + (isLive && liveBytesPerHour > 0 ? $" (about {s.FreeBytes / (double)liveBytesPerHour:0.#} hours left)." : "."),
                "Delete old recordings or move them to a USB drive."));
        if (isLive && s.OnBattery)
            w.Add(new("battery", CheckStatus.Warning, "The laptop is running on battery.", "Plug in the charger now."));
        if (s.UpdateRestartPending)
            w.Add(new("update", CheckStatus.Warning, "Windows Update wants to restart the PC.",
                "Don't restart during the event. Pause updates: Settings → Windows Update → Pause updates."));
        if (isLive && s.CpuPercent > 90)
            w.Add(new("cpu", CheckStatus.Warning, $"The computer is working very hard (CPU {s.CpuPercent:0}%).",
                "Close other programs, or choose a lower stream quality next time."));
        return w;
    }
}
