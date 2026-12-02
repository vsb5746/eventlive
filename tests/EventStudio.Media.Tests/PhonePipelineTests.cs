using SysProcess = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Media.Phone;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>
/// FR-PHONE-03/05 with a real FFmpeg: phone-style MediaRecorder chunks (fragmented MP4 like iPhone Safari, WebM like
/// Android Chrome) are written to FFmpeg's stdin and become HLS segments, across a disconnect, a reconnect with a
/// different container, and an FFmpeg crash in the middle of a phone stream.
/// </summary>
public class PhonePipelineTests
{
    private static readonly FfmpegLocator Locator = new();

    private static StreamProfile Profile => new()
    {
        Source = new SourceSpec { Kind = SourceKind.Phone },
        Preset = QualityPreset.Weak,
        Encoder = EncoderKind.X264,
        MasterVideoKbps = 1000,
        EmitPreview = false,
    };

    [Fact]
    public async Task Phone_chunks_become_hls_across_disconnect_reconnect_and_crash()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        Assert.SkipWhen(!HasEncoder("libvpx") || !HasEncoder("libopus"), "FFmpeg build without libvpx/libopus (needed to make a WebM sample)");
        var ct = TestContext.Current.CancellationToken;
        var work = Directory.CreateTempSubdirectory("es-phone").FullName;
        var paths = new AppPaths(Path.Combine(work, "data"));
        var mp4 = await MakeSampleAsync(work, "phone.mp4", ["-c:v", "libx264", "-preset", "veryfast", "-g", "30", "-c:a", "aac",
            "-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "1000000"], ct);
        var webm = await MakeSampleAsync(work, "phone.webm", ["-c:v", "libvpx", "-deadline", "realtime", "-b:v", "1M", "-g", "30",
            "-c:a", "libopus", "-cluster_time_limit", "1000", "-f", "webm"], ct);
        var mp4Chunks = SplitBefore(mp4, "moof"u8.ToArray(), offset: -4);
        var webmChunks = SplitBefore(webm, [0x1F, 0x43, 0xB6, 0x75], offset: 0);
        mp4Chunks.Count.Should().BeGreaterThan(6);
        webmChunks.Count.Should().BeGreaterThan(6);

        var feed = new PhoneFeed { SwitchGrace = TimeSpan.Zero };
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance, feed);
        var exited = 0;
        runner.Exited += (_, _) => Interlocked.Increment(ref exited);
        var cmd = runner.Start("phone", Profile, freshPlaylist: true, continuePlaylist: false);
        cmd.InputFromStdin.Should().BeTrue();
        cmd.Arguments.Should().ContainInOrder("-i", "pipe:0");
        int Segments() => File.Exists(cmd.HlsPlaylistPath) ? File.ReadAllLines(cmd.HlsPlaylistPath!).Count(l => l.StartsWith("seg_")) : 0;

        // 1. iPhone-style fragmented MP4.
        var gen1 = await feed.BeginStreamAsync("video/mp4", ct);
        foreach (var c in mp4Chunks) await WriteAsync(feed, gen1, c, ct);
        await WaitForAsync(() => Segments() >= 3, ct, because: () => $"segments {Segments()}; ffmpeg: {string.Join(" | ", runner.RecentLog)}");

        // 2. Phone disconnects: FFmpeg gets end-of-input, flushes and exits (self-healing would restart it).
        feed.EndStream(gen1);
        await WaitForAsync(() => exited == 1 && !runner.IsRunning, ct);
        var afterMp4 = Segments();

        // 3. Reconnect as Android-style WebM into the same playlist.
        runner.Start("phone", Profile, freshPlaylist: false, continuePlaylist: true);
        var gen2 = await feed.BeginStreamAsync("video/webm", ct);
        var half = webmChunks.Count / 2;
        foreach (var c in webmChunks.Take(half)) await WriteAsync(feed, gen2, c, ct);
        await WaitForAsync(() => Segments() > afterMp4, ct, because: () => $"segments {Segments()} (before {afterMp4}); ffmpeg: {string.Join(" | ", runner.RecentLog)}");
        var beforeCrash = Segments();

        // 4. FFmpeg dies mid-stream. The restarted FFmpeg asks for a new recording (it can't join mid-stream: browsers
        //    put a keyframe only at the start of a recording) and the phone starts one, as the phone page does.
        var requested = 0;
        feed.FreshStreamRequested += () => Interlocked.Increment(ref requested);
        SysProcess.GetProcessById(GetPid(runner)).Kill();
        await WaitForAsync(() => exited == 2 && !runner.IsRunning, ct);
        runner.Start("phone", Profile, freshPlaylist: false, continuePlaylist: true);
        await WriteAsync(feed, gen2, webmChunks[half], ct);
        await WaitForAsync(() => requested == 1, ct);
        var gen3 = await feed.BeginStreamAsync("video/webm", ct);
        foreach (var c in webmChunks) await WriteAsync(feed, gen3, c, ct);
        await WaitForAsync(() => Segments() > beforeCrash, ct, because: () => $"segments {Segments()} (before crash {beforeCrash}); ffmpeg: {string.Join(" | ", runner.RecentLog)}");
        feed.Status.FeedingPipeline.Should().BeTrue();

        await runner.StopAsync(endPlaylist: true);
        var playlist = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct);
        playlist.Should().Contain("#EXT-X-ENDLIST");
        var seconds = playlist.Split('\n').Where(l => l.StartsWith("#EXTINF:"))
            .Sum(l => double.Parse(l[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture));
        seconds.Should().BeInRange(14, 40, "about 8 s of MP4 + 4 s + 8 s of WebM (a restart may skip a moment, never minutes)");
    }

    [Fact]
    public async Task Phone_switching_recordings_restarts_at_once_without_a_failure()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var work = Directory.CreateTempSubdirectory("es-switch").FullName;
        var paths = new AppPaths(Path.Combine(work, "data"));
        var sample = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm"), ct);
        var store = new LiveSessionServiceTests.FakeStore();
        var ev = store.Add(new EventStudio.Core.Events.LiveEvent { Title = "Switch", State = EventStudio.Core.Events.EventState.Scheduled });
        var feed = new PhoneFeed { FreshStreamWait = TimeSpan.Zero };
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance, feed);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);
        var healing = 0;
        live.Healing += (_, _, _, _) => Interlocked.Increment(ref healing);

        var cmd = await live.GoLiveAsync(ev.Id, Profile, ct);
        int Segments() => File.Exists(cmd.HlsPlaylistPath) ? File.ReadAllLines(cmd.HlsPlaylistPath!).Count(l => l.StartsWith("seg_")) : 0;
        long lastGen = 0;
        async Task SendRecordingAsync()
        {
            if (lastGen != 0) feed.EndStream(lastGen); // the page closes the old connection, then opens the new one
            var gen = lastGen = await feed.BeginStreamAsync("video/webm;codecs=h264,opus", ct);
            for (var i = 0; i < sample.Length; i += 32 * 1024)
            {
                await feed.WriteAsync(gen, sample.AsMemory(i, Math.Min(32 * 1024, sample.Length - i)), ct);
                await Task.Delay(40, ct);
            }
        }
        await SendRecordingAsync();
        await WaitForAsync(() => Segments() >= 1, ct);
        var before = Segments();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var switching = SendRecordingAsync(); // Front/Back: a new phone recording
        await WaitForAsync(() => runner.IsRunning && sw.Elapsed > TimeSpan.FromMilliseconds(200), ct);
        await switching;
        await WaitForAsync(() => Segments() > before, ct);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));

        healing.Should().Be(0, "a planned switch is not a failure: no 'stream stopped' message");
        store.Incidents.Should().BeEmpty("no crash recorded");
        store.Events[ev.Id].State.Should().Be(EventStudio.Core.Events.EventState.Live);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task Phone_switch_while_not_live_restarts_the_pipeline_itself()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-testrec").FullName);
        var sample = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm"), ct);
        var feed = new PhoneFeed();
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance, feed); // no live session: Studio test recording
        var exited = 0;
        runner.Exited += (_, _) => Interlocked.Increment(ref exited);
        runner.Start("camera-test", Profile, freshPlaylist: true);
        var gen1 = await feed.BeginStreamAsync("video/webm;codecs=h264,opus", ct);
        await feed.WriteAsync(gen1, sample.AsMemory(0, 64 * 1024), ct);
        await WaitForAsync(() => feed.Status.FeedingPipeline, ct);
        var firstPid = GetPid(runner);

        var gen2 = await feed.BeginStreamAsync("video/webm;codecs=h264,opus", ct); // Front/Back during the test
        await WaitForAsync(() => runner.IsRunning && GetPid(runner) != firstPid, ct, seconds: 15);
        await feed.WriteAsync(gen2, sample, ct);
        await WaitForAsync(() => feed.Status.FeedingPipeline, ct);
        exited.Should().Be(0, "a planned switch is not reported as a failure");
        await runner.StopAsync();
    }

    [Fact]
    public async Task Rotated_phone_is_fitted_in_the_stream_and_kept_original_in_the_recording()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-rotate").FullName);
        var sample = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm"), ct);
        var feed = new PhoneFeed { SwitchGrace = TimeSpan.Zero };
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance, feed);
        var exited = false;
        runner.Exited += (_, _) => exited = true;
        var profile = Profile with { CaptureWidth = 1280, CaptureHeight = 720 };
        var cmd = runner.Start("rot", profile, freshPlaylist: true, continuePlaylist: false);
        var gen = await feed.BeginStreamAsync("video/webm;codecs=h264", ct);
        for (var i = 0; i < sample.Length; i += 64 * 1024) await feed.WriteAsync(gen, sample.AsMemory(i, Math.Min(64 * 1024, sample.Length - i)), ct);
        feed.EndStream(gen); // end of input: FFmpeg flushes and exits
        await WaitForAsync(() => exited, ct);
        File.Exists(cmd.HlsPlaylistPath).Should().BeTrue("FFmpeg: " + string.Join(" | ", runner.RecentLog));

        // The recording is the phone's original video (D-047), repackaged losslessly; it keeps the rotation.
        cmd.MasterPath.Should().BeNull();
        var store = new LiveSessionServiceTests.FakeStore();
        var ev = store.Add(new EventStudio.Core.Events.LiveEvent { Title = "Rotation", State = EventStudio.Core.Events.EventState.Ended });
        var masterDir = paths.EventMasterDir("rot");
        var phoneFile = Directory.GetFiles(masterDir, "*.phone.webm").Single();
        var eventDir = Directory.CreateDirectory(paths.EventMasterDir(ev.Id)).FullName;
        File.Copy(phoneFile, Path.Combine(eventDir, Path.GetFileName(phoneFile)));
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);
        bool? finalised = null;
        live.MasterFinalised += (_, okay) => finalised = okay;
        await live.FinaliseMastersAsync(ev.Id, ct);
        finalised.Should().BeTrue();
        var mp4 = Directory.GetFiles(eventDir, "*.phone.mp4").Single();
        (await GrabAsync(mp4, 1.5, ct)).Length.Should().Be(32 * 18 * 3);
        (await ProbeSizeAsync(mp4, 4.5, ct)).Should().Be("720x1280", "original orientation kept, not stretched");

        // The guest stream: 4.5 s is after the phone turned upright — black bars left and right, picture in the middle.
        foreach (var file in new[] { cmd.HlsPlaylistPath! })
        {
            var px = await GrabAsync(file, 4.5, ct);
            Brightness(px, 1, 9).Should().BeLessThan(30, $"{Path.GetFileName(file)}: side bar is black (picture fitted)");
            Brightness(px, 30, 9).Should().BeLessThan(30, $"{Path.GetFileName(file)}: side bar is black (picture fitted)");
            Brightness(px, 16, 12).Should().BeGreaterThan(40, $"{Path.GetFileName(file)}: the picture is in the middle");
            var early = await GrabAsync(file, 1.5, ct);
            Brightness(early, 1, 9).Should().BeGreaterThan(40, $"{Path.GetFileName(file)}: landscape fills the frame");
        }
    }

    private static async Task<string> ProbeSizeAsync(string file, double at, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-ss", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", file,
                     "-frames:v", "1", "-vf", "showinfo", "-f", "null", "-" }) psi.ArgumentList.Add(a);
        using var p = SysProcess.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        var m = System.Text.RegularExpressions.Regex.Match(err, @" s:(\d+x\d+) ");
        return m.Success ? m.Groups[1].Value : err;
    }

    /// <summary>One frame scaled to 32x18 RGB.</summary>
    private static async Task<byte[]> GrabAsync(string file, double at, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-ss", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", file,
                     "-frames:v", "1", "-vf", "scale=32:18", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" }) psi.ArgumentList.Add(a);
        using var p = SysProcess.Start(psi)!;
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await p.WaitForExitAsync(ct);
        ms.Length.Should().Be(32 * 18 * 3, await p.StandardError.ReadToEndAsync(ct));
        return ms.ToArray();
    }

    private static int Brightness(byte[] rgb, int x, int y)
    {
        var i = (y * 32 + x) * 3;
        return (rgb[i] + rgb[i + 1] + rgb[i + 2]) / 3;
    }

    private static async Task WriteAsync(PhoneFeed feed, long gen, byte[] chunk, CancellationToken ct)
    {
        await feed.WriteAsync(gen, chunk, ct);
        await Task.Delay(120, ct); // a phone sends about one chunk per second; faster keeps the test short
    }

    private static async Task<byte[]> MakeSampleAsync(string dir, string name, string[] codecArgs, CancellationToken ct)
    {
        var path = Path.Combine(dir, name);
        string[] args = ["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "8", .. codecArgs, path];
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = SysProcess.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        p.ExitCode.Should().Be(0, err);
        return await File.ReadAllBytesAsync(path, ct);
    }

    private static bool HasEncoder(string name)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg(), "-hide_banner -encoders") { RedirectStandardOutput = true };
        using var p = SysProcess.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Contains($" {name} ", StringComparison.Ordinal);
    }

    /// <summary>Cuts a file into chunks starting at each occurrence of <paramref name="marker"/> (+ offset), like MediaRecorder timeslices.</summary>
    private static List<byte[]> SplitBefore(byte[] data, byte[] marker, int offset)
    {
        var cuts = new List<int> { 0 };
        for (var i = 1; i + marker.Length <= data.Length; i++)
        {
            if (data.AsSpan(i, marker.Length).SequenceEqual(marker) && i + offset > cuts[^1]) cuts.Add(i + offset);
        }
        // The first chunk carries the header and the first fragment, as MediaRecorder's first blob does.
        if (cuts.Count > 2) cuts.RemoveAt(1);
        cuts.Add(data.Length);
        return [.. cuts.Zip(cuts.Skip(1), (a, b) => data[a..b]).Where(c => c.Length > 0)];
    }

    private static int GetPid(LivePipelineRunner runner)
    {
        var field = typeof(LivePipelineRunner).GetField("_process", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((FfmpegProcess)field.GetValue(runner)!).ProcessId!.Value;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct, int seconds = 30, Func<string>? because = null)
    {
        for (var i = 0; i < seconds * 5 && !condition(); i++) await Task.Delay(200, ct);
        condition().Should().BeTrue(because?.Invoke() ?? "");
    }
}
