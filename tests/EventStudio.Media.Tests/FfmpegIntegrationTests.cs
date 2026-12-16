using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Media.Encoders;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>
/// Runs the real pipeline with the test-pattern source (§0.4: validate FFmpeg commands by running them).
/// Skipped when no FFmpeg is installed.
/// </summary>
[Collection(RealtimeCollection.Name)]
public class FfmpegIntegrationTests
{
    private static readonly FfmpegLocator Locator = new();

    [Fact]
    public async Task Test_pattern_produces_hls_master_preview_levels_and_progress()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");

        var root = Directory.CreateTempSubdirectory("es-it").FullName;
        var paths = new AppPaths(root);
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);

        var frames = 0;
        var levels = 0;
        FfmpegProgress? last = null;
        var unexpectedExit = false;
        runner.PreviewFrame += _ => Interlocked.Increment(ref frames);
        runner.Levels += _ => Interlocked.Increment(ref levels);
        runner.Progress += p => last = p;
        runner.Exited += (_, unexpected) => unexpectedExit |= unexpected;

        var profile = new StreamProfile
        {
            Source = SourceSpec.TestPattern(),
            CaptureWidth = 1280,
            CaptureHeight = 720,
            Preset = QualityPreset.Weak,
            Encoder = EncoderKind.X264,
            MasterVideoKbps = 2000,
        };
        var cmd = runner.Start("it", profile, freshPlaylist: true);

        await Task.Delay(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
        await runner.StopAsync();

        unexpectedExit.Should().BeFalse(string.Join('\n', runner.RecentLog));
        var playlist = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, TestContext.Current.CancellationToken);
        playlist.Should().Contain("#EXT-X-PLAYLIST-TYPE:EVENT").And.Contain("seg_00000.ts").And.Contain(HlsPlaylist.EndTag);
        Directory.GetFiles(paths.EventLiveDir("it"), "seg_*.ts").Length.Should().BeGreaterThanOrEqualTo(2);

        new FileInfo(cmd.MasterPath!).Length.Should().BeGreaterThan(10_000);
        // D-076 (F-15j): the finalised master plays from start to end and is as long as the run (7 s, minus start-up).
        var final = Path.Combine(root, "final.mp4");
        (await FfmpegRunner.RunAsync(Locator.RequireFfmpeg(), PipelineBuilder.BuildFinaliseMaster(cmd.MasterPath!, final).Arguments,
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken)).ExitCode.Should().Be(0);
        (await MasterCheck.PlaysEndToEndAsync(Locator, final, TestContext.Current.CancellationToken)).Should().BeInRange(3, 8);
        frames.Should().BeGreaterThan(20, "preview runs at 10 fps");
        levels.Should().BeGreaterThan(20, "meters update every 100 ms");
        last.Should().NotBeNull();
        last!.Frame.Should().BeGreaterThan(100);
    }

    [Fact]
    public async Task Fragmented_master_finalises_to_faststart_mp4()
    {
        var exe = Locator.FindFfmpeg();
        Assert.SkipWhen(exe is null, "FFmpeg not installed");
        var dir = Directory.CreateTempSubdirectory("es-fin").FullName;
        var frag = Path.Combine(dir, "frag.mp4");
        var ct = TestContext.Current.CancellationToken;

        var make = await FfmpegRunner.RunAsync(exe!, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=320x240:r=25",
            "-t", "3", "-c:v", "libx264", "-g", "50", "-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", frag],
            TimeSpan.FromSeconds(30), ct);
        make.ExitCode.Should().Be(0, make.Stderr);

        var final = Path.Combine(dir, "final.mp4");
        var fin = PipelineBuilder.BuildFinaliseMaster(frag, final);
        var r = await FfmpegRunner.RunAsync(exe!, fin.Arguments, TimeSpan.FromSeconds(30), ct);
        r.ExitCode.Should().Be(0, r.Stderr);
        File.Exists(final).Should().BeTrue();
    }

    [Fact]
    public async Task Encoder_probe_finds_software_encoder()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var results = await new EncoderProbe(Locator, NullLogger<EncoderProbe>.Instance).ProbeAsync(TestContext.Current.CancellationToken);
        results.Should().HaveCount(4);
        results.Single(r => r.Encoder == EncoderKind.X264).Available.Should().BeTrue();
    }

    [Fact]
    public async Task Lower_copy_keeps_a_normal_level_when_FFmpeg_guesses_90000_fps()
    {
        // D-112: after a restart FFmpeg guessed 90000 fps from SRT and x264 then declared level 6.2 on the copies.
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var file = Path.Combine(Directory.CreateTempSubdirectory("es-lvl").FullName, "copy.h264");
        string[] args = ["-hide_banner", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=90000", "-frames:v", "10",
            .. PipelineBuilder.RenditionEncoderArgs(EncoderKind.X264, 2500), "-f", "h264", file];
        var r = await FfmpegRunner.RunAsync(Locator.RequireFfmpeg(), args, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        r.ExitCode.Should().Be(0, r.Stderr);

        var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        var sps = Enumerable.Range(0, bytes.Length - 7).First(i => bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 && (bytes[i + 3] & 0x1f) == 7);
        bytes[sps + 6].Should().Be(40, "level_idc (profile, constraints, level follow the SPS NAL header)");
    }
}
