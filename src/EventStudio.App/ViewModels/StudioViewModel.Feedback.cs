using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using EventStudio.App.Services;
using EventStudio.Core.Health;
using EventStudio.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;

namespace EventStudio.App.ViewModels;

/// <summary>Studio screen while live: timer, encoder stats, cloud line (D-065), meters, preview, PC health.</summary>
public sealed partial class StudioViewModel
{
    private readonly EventStudio.Media.Cloud.CloudMirror _cloud;
    private DateTime _liveStartedUtc;
    private long _lastSegmentBytes;
    private DateTime _lastBytesSampleUtc;
    private int _previewPending;
    private int _previewCounter;
    private FfmpegProgress? _lastProgress;
    private string? _lastRate;
    private bool _masterStopRequested;

    [ObservableProperty] public partial double LeftDb { get; set; } = AudioLevels.Silence;
    [ObservableProperty] public partial double RightDb { get; set; } = AudioLevels.Silence;
    [ObservableProperty] public partial string LiveTimer { get; set; } = "00:00:00";
    [ObservableProperty] public partial string StatsText { get; set; } = "";
    [ObservableProperty] public partial string? CloudText { get; set; }
    [ObservableProperty] public partial bool CloudProblem { get; set; }

    /// <summary>FR-LIVE-05/09/10, NFR-05: disk, battery, Windows Update, CPU warnings.</summary>
    public ObservableCollection<HealthWarning> HealthWarnings { get; } = [];
    [ObservableProperty] public partial string SystemText { get; set; } = "";

    private void ResetLiveStats()
    {
        _liveStartedUtc = DateTime.UtcNow;
        _lastSegmentBytes = 0;
        _lastBytesSampleUtc = _liveStartedUtc;
        _lastRate = null;
        _lastProgress = null;
    }

    private void ClearMeters() => LeftDb = RightDb = AudioLevels.Silence;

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

        (CloudText, CloudProblem) = StudioText.Cloud(_cloud.Status, DateTimeOffset.UtcNow);
        StatsText = StudioText.Stats(_lastProgress, _lastRate);
    }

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

    private void OnLevels(AudioLevels l) => _ui.BeginInvoke(DispatcherPriority.Background, () =>
    {
        LeftDb = l.LeftDb;
        RightDb = l.RightDb;
    });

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
}
