using System.Net;
using SysProcess = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Core.Phone;
using EventStudio.Media.Phone;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>
/// FR-PHONE-03/05, D-050 with the real MediaMTX and FFmpeg: a phone publishes over WebRTC (FFmpeg's WHIP muxer plays
/// the phone), the relay reports it, the live pipeline reads it into HLS + a copied master, and a phone that leaves
/// ends the pipeline by itself. Ports differ from the app's so a running EventStudio doesn't interfere.
/// </summary>
[Collection(RealtimeCollection.Name)]
public sealed class PhonePipelineTests : IAsyncLifetime
{
    private static readonly FfmpegLocator Locator = new();
    private static readonly MediaMtxOptions Ports = new() { MediaPort = 28189, RtspPort = 28554, SrtPort = 28890, WebRtcHttpPort = 28889, ApiPort = 29997 };
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("es-phone").FullName);
    private PhoneRelay? _relay;
    private readonly ListLogger _log = new();
    private string RelayLog => string.Join("\n", _log.Lines.TakeLast(60));

    private StreamProfile Profile => new()
    {
        Source = new SourceSpec { Kind = SourceKind.Phone, Url = _relay!.ReadUrl, NetworkHasAudio = true },
        Preset = QualityPreset.Weak,
        Encoder = EncoderKind.X264,
        CaptureWidth = 1280,
        CaptureHeight = 720,
        EmitPreview = false,
    };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_relay is not null) await _relay.DisposeAsync();
    }

    private async Task<PhoneRelay> StartRelayAsync(CancellationToken ct)
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        Assert.SkipWhen(new MediaMtxLocator().Find() is null, "MediaMTX not installed (tools/mediamtx)");
        _relay = new PhoneRelay(new MediaMtxLocator(), _paths, _log, Ports);
        _relay.Start();
        using var http = new HttpClient();
        await WaitForAsync(() =>
        {
            try { return http.GetAsync($"http://127.0.0.1:{Ports.ApiPort}/v3/paths/list", ct).Result.IsSuccessStatusCode; }
            catch (AggregateException) { return false; }
        }, ct, because: () => _relay.UnavailableReason ?? "MediaMTX API not answering");
        return _relay;
    }

    [Fact]
    public async Task Phone_over_webrtc_goes_live_and_ends_when_the_phone_leaves()
    {
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        Assert.SkipWhen(!HasMuxer("whip"), "FFmpeg build without the WHIP muxer");
        // The Windows FFmpeg's DTLS (Schannel) can't complete the handshake with MediaMTX (0x80090331). Only the test
        // "phone" is affected: phones use their browser's WebRTC. Linux CI runs this; Windows E2E drives Edge.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "FFmpeg's WHIP muxer on Windows can't do the DTLS handshake");

        // The web server's part (pairing check aside): relay the offer/answer, as /camera/whip does.
        using var shim = new WhipShim(relay);
        using var phone = StartFfmpeg(["-re", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "18",
            "-c:v", "libx264", "-profile:v", "baseline", "-preset", "veryfast", "-tune", "zerolatency", "-g", "60", "-bf", "0",
            "-pix_fmt", "yuv420p", "-c:a", "libopus", "-ar", "48000", "-ac", "2", "-f", "whip", shim.Url]);
        await WaitForAsync(() => relay.Status.Connected, ct, because: () => "phone not connected: " + phone.StandardError.ReadToEnd());
        relay.Status.MimeType.Should().Contain("H264").And.Contain("Opus");

        await using var runner = new LivePipelineRunner(Locator, _paths, NullLoggerFactory.Instance);
        var exited = false;
        runner.Exited += (_, unexpected) => exited = unexpected;
        var cmd = runner.Start("phone", Profile, freshPlaylist: true, continuePlaylist: false);
        cmd.Arguments.Should().ContainInOrder("-i", relay.ReadUrl);
        int Segments() => File.Exists(cmd.HlsPlaylistPath) ? File.ReadAllLines(cmd.HlsPlaylistPath!).Count(l => l.StartsWith("seg_")) : 0;
        await WaitForAsync(() => Segments() >= 2, ct, because: () => $"segments {Segments()}; ffmpeg: {string.Join(" | ", runner.RecentLog)}\nrelay:\n{RelayLog}");
        await WaitForAsync(() => relay.Status.FeedingPipeline, ct);

        // The phone stops (WHIP DELETE): FFmpeg's input ends, it flushes and exits; self-healing takes it from there.
        await phone.WaitForExitAsync(ct);
        await WaitForAsync(() => exited && !runner.IsRunning, ct, because: () => string.Join(" | ", runner.RecentLog));
        await WaitForAsync(() => !relay.Status.Connected, ct);
        shim.Ended.Should().BeTrue("the phone ended its session (DELETE)");

        // The master is the phone's own video, copied (D-050).
        var final = Path.Combine(_paths.EventMasterDir("phone"), "final.mp4");
        (await FfmpegRunner.RunAsync(Locator.RequireFfmpeg(), PipelineBuilder.BuildFinaliseMaster(cmd.MasterPath!, final).Arguments,
            TimeSpan.FromMinutes(1), ct)).ExitCode.Should().Be(0);
        (await ProbeSizeAsync(final, 2, ct)).Should().Be("640x360", "the phone's own picture, not re-encoded or resized");
        // D-076 (F-15j): the copied recording plays end to end; the phone sent 18 s (past MediaMTX's first timing report
        // at ~10 s, D-110) and FFmpeg joined after it connected.
        (await MasterCheck.PlaysEndToEndAsync(Locator, final, ct)).Should().BeInRange(8, 19);
        // D-110: over RTSP, MediaMTX's first timing report (~10 s in) made FFmpeg re-time both streams backwards, and the
        // recording got packets squeezed onto consecutive ticks (half a second of sound and picture lost there).
        foreach (var stream in new[] { "v:0", "a:0" })
            (await SqueezedPacketsAsync(final, stream, ct)).Should().Be(0, $"{stream} keeps steady timestamps (D-110)");
    }

    [Fact]
    public async Task Rotated_phone_is_fitted_in_the_stream_and_kept_original_in_the_recording()
    {
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        // A real Chromium recording of a phone turning upright (H.264 1280x720 → 720x1280 + Opus), published as is.
        var sample = Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm");
        using var phone = StartFfmpeg(["-re", "-stream_loop", "2", "-i", sample, "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", relay.LocalPublishUrl]);
        await WaitForAsync(() => relay.Status.Connected, ct, because: () => "not publishing: " + phone.StandardError.ReadToEnd());

        await using var runner = new LivePipelineRunner(Locator, _paths, NullLoggerFactory.Instance);
        var exited = false;
        runner.Exited += (_, _) => exited = true;
        var cmd = runner.Start("rot", Profile, freshPlaylist: true, continuePlaylist: false);
        await phone.WaitForExitAsync(ct);
        await WaitForAsync(() => exited, ct);
        File.Exists(cmd.HlsPlaylistPath).Should().BeTrue($"FFmpeg: {string.Join(" | ", runner.RecentLog)}\nrelay:\n{RelayLog}");

        // Recording: the phone's original video, copied — it keeps the rotation (D-047/D-050).
        var final = Path.Combine(_paths.EventMasterDir("rot"), "final.mp4");
        (await FfmpegRunner.RunAsync(Locator.RequireFfmpeg(), PipelineBuilder.BuildFinaliseMaster(cmd.MasterPath!, final).Arguments,
            TimeSpan.FromMinutes(1), ct)).ExitCode.Should().Be(0);
        // FFmpeg joins the (looped) clip somewhere: look at the whole recording and stream, not a fixed moment.
        var sizes = await FrameSizesAsync(final, ct);
        sizes.Should().Contain("1280x720").And.Contain("720x1280", "original orientation kept, not stretched");

        // Guests: upright → black bars left and right, picture in the middle; landscape fills the frame.
        var hls = cmd.HlsPlaylistPath!;
        var frames = new List<byte[]>();
        for (var t = 0.5; t < 9; t += 1) frames.Add(await GrabAsync(hls, t, ct));
        frames.Should().Contain(px => Brightness(px, 1, 9) < 30 && Brightness(px, 30, 9) < 30 && Brightness(px, 16, 12) > 40,
            "an upright moment: picture fitted between black bars");
        frames.Should().Contain(px => Brightness(px, 1, 9) > 40, "a landscape moment fills the frame");
    }

    private static async Task<HashSet<string>> FrameSizesAsync(string file, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-i", file, "-vf", "showinfo", "-f", "null", "-" }) psi.ArgumentList.Add(a);
        using var p = SysProcess.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return [.. System.Text.RegularExpressions.Regex.Matches(err, @" s:(\d+x\d+) ").Select(m => m.Groups[1].Value)];
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<PhoneRelay>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));
    }

    [Fact]
    public async Task Studio_previews_the_phone_before_going_live()
    {
        // D-051: a connected phone shows in the Studio before Go Live (small MJPEG picture from the relay).
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        var sample = Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm");
        using var phone = StartFfmpeg(["-re", "-stream_loop", "3", "-i", sample, "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", relay.LocalPublishUrl]);
        await WaitForAsync(() => relay.Status.Connected, ct);

        await using var preview = new PhonePreview(Locator);
        var frames = new System.Collections.Concurrent.ConcurrentBag<byte[]>();
        preview.Frame += frames.Add;
        preview.Start(relay.ReadUrl);
        await WaitForAsync(() => frames.Count >= 5, ct, because: () => $"{frames.Count} frames");
        frames.Should().OnlyContain(f => f.Length > 1000 && f[0] == 0xFF && f[1] == 0xD8, "JPEG pictures");
        await WaitForAsync(() => relay.Status.FeedingPipeline, ct);
        await preview.StopAsync();
        preview.IsRunning.Should().BeFalse();
        phone.Kill();
    }

    [Fact]
    public async Task Pass_through_sends_the_phones_own_video_to_guests_across_a_rotation()
    {
        // D-061: no re-encode — guests get the phone's H.264 as is, including its orientation change; the watchdog still
        // sees frame progress, the Studio preview still gets pictures, and the recording is the same copy.
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        var sample = Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm");
        using var phone = StartFfmpeg(["-re", "-stream_loop", "2", "-i", sample, "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", relay.LocalPublishUrl]);
        await WaitForAsync(() => relay.Status.Connected, ct, because: () => "not publishing: " + phone.StandardError.ReadToEnd());

        await using var runner = new LivePipelineRunner(Locator, _paths, NullLoggerFactory.Instance);
        long frames = 0;
        var previews = 0;
        runner.Progress += p => Interlocked.Exchange(ref frames, p.Frame);
        runner.PreviewFrame += _ => Interlocked.Increment(ref previews);
        var exited = false;
        runner.Exited += (_, _) => exited = true;
        var profile = Profile with { Source = Profile.Source with { PassThrough = true }, EmitPreview = true, PreviewFps = 5 };
        var cmd = runner.Start("pass", profile, freshPlaylist: true, continuePlaylist: false);
        cmd.Arguments.Should().ContainInOrder("-map", "0:v", "-c:v", "copy").And.NotContain("libx264");
        await WaitForAsync(() => Interlocked.Read(ref frames) > 30 && Volatile.Read(ref previews) > 3, ct,
            because: () => $"frames {frames}, previews {previews}; ffmpeg: {string.Join(" | ", runner.RecentLog)}");
        await phone.WaitForExitAsync(ct);
        await WaitForAsync(() => exited, ct);

        // Guests' segments: the phone's own pictures (both orientations), H.264 copied, AAC audio.
        var hls = cmd.HlsPlaylistPath!;
        await HlsPlaylist.EnsureEndedAsync(hls, ct); // as End does: otherwise a reader waits for more live segments
        var playlist = await File.ReadAllTextAsync(hls, ct);
        playlist.Split('\n').Count(l => l.StartsWith("seg_")).Should().BeGreaterThan(3);
        var sizes = await FrameSizesAsync(hls, ct);
        sizes.Should().Contain("1280x720").And.Contain("720x1280", "no fixed 16:9 frame: the phone's own pictures");
        var codecs = await ProbeCodecsAsync(Path.Combine(Path.GetDirectoryName(hls)!, "seg_00001.ts"), ct);
        codecs.Should().Contain("h264").And.Contain("aac");
        File.Exists(cmd.MasterPath).Should().BeTrue();
    }

    [Fact]
    public async Task Lower_copies_for_guests_start_their_chunks_with_the_phones_across_a_rotation()
    {
        // D-097: a 720p phone → a 480p copy in a fixed 16:9 frame, chunks cut at the same moments as the phone's own (a
        // player can switch quality at any chunk), and both finished at End.
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        var sample = Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm");
        using var phone = StartFfmpeg(["-re", "-stream_loop", "2", "-i", sample, "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", relay.LocalPublishUrl]);
        await WaitForAsync(() => relay.Status.Connected, ct, because: () => "not publishing: " + phone.StandardError.ReadToEnd());

        await using var runner = new LivePipelineRunner(Locator, _paths, NullLoggerFactory.Instance);
        var exited = false;
        runner.Exited += (_, _) => exited = true;
        var profile = Profile with { Preset = QualityPreset.Normal, Source = Profile.Source with { PassThrough = true, GuestRenditions = true } };
        var cmd = runner.Start("copies", profile, freshPlaylist: true, continuePlaylist: false);
        var live = Path.GetDirectoryName(cmd.HlsPlaylistPath)!;
        GuestRenditions.Uris(await File.ReadAllTextAsync(Path.Combine(live, GuestRenditions.MasterName), ct))
            .Should().Equal("index.m3u8", "480p/index.m3u8");
        await phone.WaitForExitAsync(ct);
        await WaitForAsync(() => exited, ct, because: () => "FFmpeg still running: " + string.Join(" | ", runner.RecentLog.TakeLast(5)));
        await runner.StopAsync(); // as End does: every quality's playlist finished
        var top = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct);
        var low = await File.ReadAllTextAsync(Path.Combine(live, "480p", "index.m3u8"), ct);
        top.Should().Contain(HlsPlaylist.EndTag, $"FFmpeg: {string.Join(" | ", runner.RecentLog)}");
        low.Should().Contain(HlsPlaylist.EndTag);

        static double[] Durations(string pl) => [.. pl.Split('\n').Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal))
            .Select(l => double.Parse(l[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture))];
        var (a, b) = (Durations(top), Durations(low));
        a.Length.Should().BeGreaterThan(3);
        b.Length.Should().BeInRange(a.Length - 1, a.Length + 1, "one chunk per phone chunk");
        // The first chunk may differ: the copy can begin with pictures from before the phone's first keyframe, which the
        // copied quality leaves out. From the first keyframe on, every chunk ends at the same moment.
        for (var k = 1; k < Math.Min(a.Length, b.Length) - 1; k++)
            b[k].Should().BeApproximately(a[k], 0.15, $"chunk {k} cut at the phone's keyframe ({string.Join(",", a)} vs {string.Join(",", b)})");

        (await FrameSizesAsync(Path.Combine(live, "480p", "index.m3u8"), ct)).Should().Equal(["854x480"], "a fixed frame, upright or not");
        (await FrameSizesAsync(cmd.HlsPlaylistPath!, ct)).Should().Contain("1280x720").And.Contain("720x1280", "the top quality is still the phone's own");
    }

    private static async Task<string> ProbeCodecsAsync(string file, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-i", file }) psi.ArgumentList.Add(a);
        using var p = SysProcess.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return err;
    }

    [Fact]
    public async Task A_backup_phone_takes_over_when_the_main_phone_leaves_and_hands_back_when_it_returns()
    {
        // D-121 with the real relay, FFmpeg and live session: two phones publish; the main one leaves mid-stream and the
        // live pipeline carries on with the backup's video into the same playlist, without "We'll be right back"; when
        // the main phone has sent steadily again, the pipeline moves back to it.
        var ct = TestContext.Current.CancellationToken;
        var relay = await StartRelayAsync(ct);
        relay.ReturnAfter = TimeSpan.FromSeconds(5);
        var sample = Path.Combine(AppContext.BaseDirectory, "Assets", "phone-rotation.webm");
        SysProcess Publish(CameraRole role) =>
            StartFfmpeg(["-re", "-stream_loop", "-1", "-i", sample, "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", relay.LocalPublishUrlFor(role)]);
        var main = Publish(CameraRole.Main);
        using var backup = Publish(CameraRole.Backup);
        try
        {
            await WaitForAsync(() => relay.Feeds is { Main.Connected: true, Backup.Connected: true }, ct, because: () => RelayLog);
            relay.Active.Should().Be(CameraRole.Main);

            var store = new LiveSessionServiceTests.FakeStore();
            var ev = store.Add(new EventStudio.Core.Events.LiveEvent { Title = "Backup", State = EventStudio.Core.Events.EventState.Scheduled });
            await using var runner = new LivePipelineRunner(Locator, _paths, NullLoggerFactory.Instance);
            var live = new LiveSessionService(store, runner, Locator, _paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveSessionService>.Instance)
            {
                // As the app wires it (App.xaml.cs).
                SourceReady = _ => relay.Status.IsSendingVideo(DateTimeOffset.UtcNow),
                ResolveSource = src => src with { Url = relay.ReadUrl },
            };
            relay.ActiveChanged += live.SourceSwitched;
            var cmd = await live.GoLiveAsync(ev.Id, Profile with { Source = Profile.Source with { PassThrough = true } }, ct);
            int Segments() => File.Exists(cmd.HlsPlaylistPath)
                ? File.ReadAllText(cmd.HlsPlaylistPath!).Split('\n').Count(l => l.StartsWith("seg_", StringComparison.Ordinal)) : 0;
            await WaitForAsync(() => relay.Feeds.Main.FeedingPipeline && Segments() >= 2, ct, because: () => RelayLog);

            // The main phone leaves: the backup goes on air and the stream continues.
            main.Kill();
            await main.WaitForExitAsync(ct);
            main.Dispose();
            await WaitForAsync(() => relay.Active == CameraRole.Backup && relay.Feeds.Backup.FeedingPipeline, ct, because: () => RelayLog);
            var atSwitch = Segments();
            await WaitForAsync(() => Segments() >= atSwitch + 2, ct, because: () => $"FFmpeg: {string.Join(" | ", runner.RecentLog)}\n{RelayLog}");
            store.Events[ev.Id].State.Should().Be(EventStudio.Core.Events.EventState.Live, "guests never saw \"We'll be right back\"");

            // The main phone returns: after sending steadily for ReturnAfter it is on air again.
            main = Publish(CameraRole.Main);
            await WaitForAsync(() => relay.Feeds.Main.Connected, ct, because: () => RelayLog);
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            relay.Active.Should().Be(CameraRole.Backup, "not steady for long enough yet");
            await WaitForAsync(() => relay.Active == CameraRole.Main && relay.Feeds.Main.FeedingPipeline && !relay.Feeds.Backup.FeedingPipeline,
                ct, because: () => RelayLog);
            var back = Segments();
            await WaitForAsync(() => Segments() >= back + 2, ct, because: () => $"FFmpeg: {string.Join(" | ", runner.RecentLog)}\n{RelayLog}");
            store.Events[ev.Id].State.Should().Be(EventStudio.Core.Events.EventState.Live);
            _log.Lines.Should().Contain(l => l.Contains("backup phone is on air now", StringComparison.Ordinal))
                .And.Contain(l => l.Contains("it is on air again", StringComparison.Ordinal));
            await live.EndAsync(ct);
            (await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct)).Should().Contain("#EXT-X-DISCONTINUITY", "each phone's video starts afresh for players");
        }
        finally
        {
            try { main.Kill(); } catch (InvalidOperationException) { }
            main.Dispose();
            backup.Kill();
        }
    }

    [Theory]
    [InlineData(false, true)]  // its EventStudio is gone: the leftover relay is stopped
    [InlineData(true, false)]  // another EventStudio still runs it: left alone (D-056)
    public async Task A_leftover_relay_is_stopped_only_when_its_app_is_gone(bool ownerRunning, bool stopped)
    {
        var ct = TestContext.Current.CancellationToken;
        var exe = new MediaMtxLocator().Find();
        Assert.SkipWhen(exe is null, "MediaMTX not installed (tools/mediamtx)");
        var dir = Directory.CreateDirectory(Path.Combine(_paths.DataRoot, "mediamtx")).FullName;
        // A stand-in "leftover" MediaMTX on other ports, and a stand-in owner app.
        var cfg = Path.Combine(dir, "leftover.yml");
        await File.WriteAllTextAsync(cfg, MediaMtxConfig.Build(new MediaMtxOptions { MediaPort = 38189, RtspPort = 38554, SrtPort = 38890, WebRtcHttpPort = 38889, ApiPort = 39997 }, "x1", []), ct);
        using var leftover = SysProcess.Start(new ProcessStartInfo(exe!, cfg) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        using var owner = SysProcess.Start(new ProcessStartInfo(Locator.RequireFfmpeg(), "-hide_banner -re -f lavfi -i anullsrc -t 60 -f null -") { RedirectStandardError = true, RedirectStandardInput = true })!;
        if (!ownerRunning) { owner.Kill(); await owner.WaitForExitAsync(ct); }
        await File.WriteAllTextAsync(Path.Combine(dir, "relay.pid"), $"{leftover.Id} {owner.Id}", ct);

        await StartRelayAsync(ct);
        await Task.Delay(500, ct);
        leftover.HasExited.Should().Be(stopped);
        if (!leftover.HasExited) leftover.Kill();
        if (!owner.HasExited) owner.Kill();
    }

    private static SysProcess StartFfmpeg(string[] args)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg()) { RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        return SysProcess.Start(psi)!;
    }

    private static bool HasMuxer(string name)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg(), "-hide_banner -muxers") { RedirectStandardOutput = true };
        using var p = SysProcess.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Contains($" {name} ", StringComparison.Ordinal);
    }

    /// <summary>Plays the web server's WHIP relay for FFmpeg's WHIP muxer: POST → offer/answer, DELETE → end.</summary>
    private sealed class WhipShim : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly PhoneRelay _relay;
        public string Url { get; }
        public bool Ended { get; private set; }

        public WhipShim(PhoneRelay relay)
        {
            _relay = relay;
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}/whip";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                if (ctx.Request.HttpMethod == "POST")
                {
                    using var reader = new StreamReader(ctx.Request.InputStream);
                    var r = await _relay.PublishAsync(await reader.ReadToEndAsync(), "ffmpeg-test", EventStudio.Core.Phone.CameraRole.Main);
                    ctx.Response.StatusCode = r.StatusCode;
                    if (r.AnswerSdp is not null)
                    {
                        ctx.Response.ContentType = "application/sdp";
                        ctx.Response.Headers["Location"] = $"/whip/{r.SessionId}";
                        // FFmpeg's WHIP muxer uses the first candidate and supports only UDP; browsers take either.
                        var answer = string.Join("\r\n", r.AnswerSdp.Split("\r\n").Where(l => !(l.StartsWith("a=candidate:") && l.Contains(" tcp "))));
                        var bytes = System.Text.Encoding.UTF8.GetBytes(answer);
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                    }
                }
                else if (ctx.Request.HttpMethod == "DELETE")
                {
                    await _relay.EndPublishAsync(ctx.Request.Url!.Segments[^1], EventStudio.Core.Phone.CameraRole.Main);
                    Ended = true;
                    ctx.Response.StatusCode = 200;
                }
                else ctx.Response.StatusCode = 405;
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }

    /// <summary>Packets whose time is at most one tick after the one before (FFmpeg's fix-up for time going backwards).</summary>
    private static async Task<int> SqueezedPacketsAsync(string file, string stream, CancellationToken ct)
    {
        var r = await FfmpegRunner.RunAsync(Locator.FindFfprobe()!, ["-v", "error", "-select_streams", stream, "-show_entries", "packet=dts",
            "-of", "csv=p=0", file], TimeSpan.FromSeconds(30), ct);
        var dts = r.Stdout.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(v => long.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        dts.Should().HaveCountGreaterThan(50, r.Stderr);
        return dts.Zip(dts.Skip(1)).Count(p => p.Second - p.First <= 1);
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

    private static bool HasEncoder(string name)
    {
        var psi = new ProcessStartInfo(Locator.RequireFfmpeg(), "-hide_banner -encoders") { RedirectStandardOutput = true };
        using var p = SysProcess.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Contains($" {name} ", StringComparison.Ordinal);
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct, int seconds = 30, Func<string>? because = null)
    {
        for (var i = 0; i < seconds * 5 && !condition(); i++) await Task.Delay(200, ct);
        if (!condition()) condition().Should().BeTrue(because?.Invoke() ?? ""); // the message may wait for a process: only on failure
    }
}
