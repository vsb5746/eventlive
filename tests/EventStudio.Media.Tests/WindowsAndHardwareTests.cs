using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>
/// Checks that need a specific FFmpeg build or a DirectShow device. They skip themselves when the
/// prerequisite is missing, and run in the "Windows E2E" CI workflow (FFmpeg Windows build + virtual camera).
/// </summary>
public class WindowsAndHardwareTests
{
    private static readonly FfmpegLocator Locator = new();

    // Errors FFmpeg prints when an *option* is wrong (as opposed to "no GPU / driver").
    private static readonly string[] OptionErrors =
    [
        "Unrecognized option", "Option not found", "Unable to parse option", "Undefined constant",
        "Error setting option", "Invalid value", "not supported by the encoder",
    ];

    /// <summary>
    /// D-006: hardware encoder flags cannot be run without the GPU, but FFmpeg parses every option before it
    /// opens the device, so an option typo shows up even on a machine without NVIDIA/Intel/AMD hardware.
    /// </summary>
    [Theory]
    [InlineData(EncoderKind.Nvenc)]
    [InlineData(EncoderKind.Qsv)]
    [InlineData(EncoderKind.Amf)]
    [InlineData(EncoderKind.X264)]
    public async Task Encoder_options_are_accepted_by_ffmpeg(EncoderKind encoder)
    {
        var exe = Locator.FindFfmpeg();
        Assert.SkipWhen(exe is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;

        var list = await FfmpegRunner.RunAsync(exe!, ["-hide_banner", "-encoders"], TimeSpan.FromSeconds(20), ct);
        Assert.SkipUnless(list.Stdout.Contains(" " + encoder.FfmpegName() + " ", StringComparison.Ordinal),
            $"{encoder.FfmpegName()} is not compiled into this FFmpeg build");

        foreach (var live in new[] { true, false })
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=25", "-frames:v", "10" };
            args.AddRange(PipelineBuilder.VideoEncoderArgs(encoder, live ? 2500 : 8000, 25, live));
            args.AddRange(["-f", "null", "-"]);

            var r = await FfmpegRunner.RunAsync(exe!, args, TimeSpan.FromSeconds(30), ct);
            TestContext.Current.SendDiagnosticMessage($"{encoder} live={live} exit={r.ExitCode}: {r.Stderr.Trim()}");
            OptionErrors.Should().NotContain(e => r.Stderr.Contains(e, StringComparison.OrdinalIgnoreCase),
                $"FFmpeg rejected an option for {encoder} (live={live}):\n{r.Stderr}");
            if (encoder == EncoderKind.X264) r.ExitCode.Should().Be(0, r.Stderr);
        }
    }

    /// <summary>
    /// End-to-end DirectShow capture (AT-M0 #1/#2 without real hardware): enumerate devices, read the
    /// capture modes, pick one, and stream it to HLS. CI installs a virtual camera for this.
    /// </summary>
    [Fact]
    public async Task DirectShow_device_streams_to_hls()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DirectShow is Windows-only");
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;

        var service = new DshowDeviceService(Locator, NullLogger<DshowDeviceService>.Instance);
        var devices = await service.ListDevicesAsync(ct);
        TestContext.Current.SendDiagnosticMessage("DirectShow devices: " + string.Join(" | ", devices));

        var wanted = Environment.GetEnvironmentVariable("ES_DSHOW_TEST_DEVICE");
        var video = devices.FirstOrDefault(d => d.Kind.HasFlag(DeviceKind.Video) &&
                                                (string.IsNullOrEmpty(wanted) || d.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)));
        Assert.SkipWhen(video is null, "No DirectShow video device on this machine");
        var audio = devices.FirstOrDefault(d => d.Kind.HasFlag(DeviceKind.Audio));

        var ambiguous = devices.Count(d => d.Name == video!.Name) > 1;
        var caps = await service.ListVideoCapabilitiesAsync(video!, ambiguous, ct);
        TestContext.Current.SendDiagnosticMessage($"{video!.Name} modes: " + string.Join(", ", caps.Select(c => $"{c.FormatLabel} {c.Width}x{c.Height} {c.MinFps}-{c.MaxFps}")));
        var cap = CapabilitySelector.Select(caps, 1280, 720, 25);

        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-dshow").FullName);
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var frames = 0;
        var unexpected = false;
        runner.PreviewFrame += _ => Interlocked.Increment(ref frames);
        runner.Exited += (_, u) => unexpected |= u;

        var profile = new StreamProfile
        {
            Source = new SourceSpec
            {
                Kind = SourceKind.DirectShow,
                VideoDevice = video.FfmpegId(ambiguous),
                AudioDevice = audio?.FfmpegId(devices.Count(d => d.Name == audio.Name) > 1),
                Capability = cap,
            },
            CaptureWidth = cap?.Width ?? 1280,
            CaptureHeight = cap?.Height ?? 720,
            Preset = QualityPreset.Weak,
            Encoder = EncoderKind.X264,
            MasterVideoKbps = 2000,
        };
        var cmd = runner.Start("dshow", profile, freshPlaylist: true);
        TestContext.Current.SendDiagnosticMessage("Command: " + cmd);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        await runner.StopAsync();

        unexpected.Should().BeFalse("FFmpeg exited early:\n" + string.Join('\n', runner.RecentLog));
        Directory.GetFiles(paths.EventLiveDir("dshow"), "seg_*.ts").Length.Should().BeGreaterThanOrEqualTo(2, string.Join('\n', runner.RecentLog));
        File.ReadAllText(cmd.HlsPlaylistPath!).Should().Contain(HlsPlaylist.EndTag);
        frames.Should().BeGreaterThan(10);
    }
}
