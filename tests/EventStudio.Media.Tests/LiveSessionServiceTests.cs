using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

[Collection(RealtimeCollection.Name)]
public class LiveSessionServiceTests
{
    private static readonly FfmpegLocator Locator = new();

    private static StreamProfile Profile => new()
    {
        Source = SourceSpec.TestPattern(),
        CaptureWidth = 640,
        CaptureHeight = 360,
        Preset = QualityPreset.Weak,
        Encoder = EncoderKind.X264,
        MasterVideoKbps = 1000,
        EmitPreview = false,
    };

    [Fact]
    public async Task Killed_ffmpeg_heals_itself_within_10_seconds_then_end_and_finalise()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-live").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Test", State = EventState.Scheduled });
        var notifier = new RecordingNotifier();
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = notifier, StableAfter = TimeSpan.FromSeconds(4),
        };
        var healing = new List<int>();
        var healed = 0;
        live.Healing += (_, attempt, _, _) => healing.Add(attempt);
        live.Healed += _ => Interlocked.Increment(ref healed);

        var cmd = await live.GoLiveAsync(ev.Id, Profile, ct);
        store.Events[ev.Id].State.Should().Be(EventState.Live);
        LiveSessionService.ReadMarker(paths)!.EventId.Should().Be(ev.Id, "FR-OPS-04 marker while live");
        await WaitForAsync(() => notifier.States.Contains(EventState.Live), ct);
        await Task.Delay(4000, ct);
        var listedBefore = (await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct)).Split('\n').Count(l => l.StartsWith("seg_"));

        // AT-M3 #2: kill FFmpeg during live → it comes back by itself within 10 s.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill();
        await WaitForAsync(() => runner.IsRunning && healing.Count == 1, ct);
        var segsAfter = () => File.ReadAllText(cmd.HlsPlaylistPath!).Split('\n').Count(l => l.StartsWith("seg_"));
        await WaitForAsync(() => segsAfter() > listedBefore + 1, ct);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "NFR-02: recover from an FFmpeg crash within 10 s");
        store.Incidents.Should().Contain(i => i.Type == IncidentType.FfmpegCrash);
        store.Events[ev.Id].State.Should().Be(EventState.Live, "a single crash doesn't pause guests");
        await WaitForAsync(() => healed == 1, ct);

        // End → replay + finalised masters (one per run).
        var finalise = await live.EndAsync(ct);
        store.Events[ev.Id].State.Should().Be(EventState.Ended);
        notifier.States.Should().Contain(EventState.Ended);
        LiveSessionService.ReadMarker(paths).Should().BeNull();
        await finalise.WaitAsync(TimeSpan.FromSeconds(60), ct);

        var playlist = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct);
        playlist.Should().Contain("seg_00000.ts", "segments from before the crash are kept for the replay");
        playlist.Should().Contain("#EXT-X-MEDIA-SEQUENCE:0", "players must not see the sequence shift");
        System.Text.RegularExpressions.Regex.Matches(playlist, "#EXT-X-DISCONTINUITY").Count.Should().Be(1);
        var segs = playlist.Split('\n').Where(l => l.StartsWith("seg_")).ToList();
        segs.Select(l => int.Parse(l[4..9])).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        playlist.TrimEnd().Should().EndWith(HlsPlaylist.EndTag);

        store.Recordings.Should().HaveCount(2, "one master per run");
        store.Recordings.Should().OnlyContain(r => r.Finalized && r.DurationSec > 1);
        foreach (var r in store.Recordings)
        {
            var head = new byte[64 * 1024];
            await using (var fs = File.OpenRead(r.Path)) await fs.ReadAtLeastAsync(head, Math.Min(head.Length, (int)fs.Length), throwOnEndOfStream: false, ct);
            var text = System.Text.Encoding.ASCII.GetString(head);
            text.IndexOf("moov", StringComparison.Ordinal).Should().BeGreaterThan(0).And.BeLessThan(Math.Max(text.IndexOf("mdat", StringComparison.Ordinal), 1),
                "+faststart puts the index first (FR-REC-02)");
        }
    }

    [Fact]
    public async Task Lost_camera_shows_be_right_back_and_recovers_when_it_returns()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-lost").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Lost", State = EventState.Scheduled });
        var notifier = new RecordingNotifier();
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var cameraBack = false;
        // A network camera nobody is serving fails immediately — like an unplugged dongle.
        var dead = Profile with { Source = new SourceSpec { Kind = SourceKind.Network, Url = "rtsp://127.0.0.1:9/none" } };
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            // A refused RTSP connect hangs on Windows until the watchdog: keep the old 10 s first-frame limit here
            // (this test is about pausing and recovering, not the D-067 start-up allowance).
            Notifier = notifier, StableAfter = TimeSpan.FromSeconds(4), StartupTimeout = TimeSpan.FromSeconds(10),
            RestartProfileOverride = p => cameraBack ? Profile : dead,
        };
        var healed = 0;
        live.Healed += _ => Interlocked.Increment(ref healed);

        await live.GoLiveAsync(ev.Id, Profile, ct);
        await Task.Delay(3000, ct);
        System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill(); // "unplug"

        // Restarts keep failing → guests see "We'll be right back" (FR-SRC-09 / FR-LIVE-06).
        await WaitForAsync(() => store.Events[ev.Id].State == EventState.Paused, ct);
        notifier.States.Should().Contain(EventState.Paused);

        cameraBack = true; // "plug back in" → next retry works → back to Live by itself
        // Back-off is up to 10 s between attempts and a refused RTSP connect is slow on Windows: allow a full minute.
        await WaitForAsync(() => store.Events[ev.Id].State == EventState.Live && Volatile.Read(ref healed) >= 1, ct, seconds: 60);
        runner.IsRunning.Should().BeTrue();
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task A_failed_state_change_does_not_stop_self_healing()
    {
        // D-110: showing guests "We'll be right back" after repeated failures could throw a database error; that ended
        // the background task before its restart, so the stream never came back.
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-dbfail").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "DbFail", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance) { Notifier = new RecordingNotifier() };
        var healing = 0;
        live.Healing += (_, _, _, _) => Interlocked.Increment(ref healing);

        await live.GoLiveAsync(ev.Id, Profile, ct);
        store.FailSetState = to => to == EventState.Paused ? new IOException("database is locked") : null;
        for (var i = 1; i <= 2; i++)                    // two quick failures: the second tries to pause guests (and fails)
        {
            await WaitForAsync(() => runner.IsRunning, ct, seconds: 10);
            System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill();
            await WaitForAsync(() => Volatile.Read(ref healing) == i, ct);
        }
        await WaitForAsync(() => runner.IsRunning, ct, seconds: 10); // restarted all the same
        store.FailSetState = null;
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task A_recording_that_cannot_be_finished_is_reported()
    {
        // D-110: a failure while finishing the recording used to end the background task silently: the Studio never
        // heard "recording ready" or "failed".
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-finfail").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "FinFail", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance) { Notifier = new RecordingNotifier() };
        bool? finalised = null;
        live.MasterFinalised += (_, ok) => finalised = ok;

        await live.GoLiveAsync(ev.Id, Profile, ct);
        await WaitForAsync(() => Directory.Exists(paths.EventMasterDir(ev.Id)), ct, seconds: 10);
        store.FailRecordings = new IOException("database is locked");
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct); // completes, doesn't throw
        finalised.Should().BeFalse("the Studio is told the recording could not be finished");
    }

    [Fact]
    public async Task A_new_source_session_ends_the_back_off_and_starts_counting_again()
    {
        // D-082 (review 0.13.0 item 3): the phone reconnected at 09:28:42.7 but the restart waited for the back-off
        // until 09:28:47.8. A new session now restarts at once and the back-off starts again from its first step.
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-skip").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Skip", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = new RecordingNotifier(),
        };
        var healing = new List<(int Attempt, TimeSpan Delay)>();
        live.Healing += (_, attempt, delay, _) => { lock (healing) healing.Add((attempt, delay)); };
        int Count() { lock (healing) return healing.Count; }

        await live.GoLiveAsync(ev.Id, Profile, ct);
        for (var i = 1; i <= 3; i++)                                  // three quick failures: back-off 1 s, 2 s, then 5 s
        {
            await WaitForAsync(() => runner.IsRunning, ct, seconds: 10);
            System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill();
            await WaitForAsync(() => Count() == i, ct);
        }
        lock (healing) healing[^1].Delay.Should().Be(TimeSpan.FromSeconds(5));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        live.SourceReconnected();                                     // the phone's new session
        await WaitForAsync(() => runner.IsRunning, ct, seconds: 5);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the 5-s back-off wait ends at once");

        System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill();
        await WaitForAsync(() => Count() == 4, ct);
        lock (healing) healing[^1].Should().Be((1, TimeSpan.FromSeconds(1)), "counting starts again");
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task Waits_for_a_missing_source_without_starting_ffmpeg_then_recovers()
    {
        // D-056: with the phone gone, self-healing used to start FFmpeg every few seconds (404s flooding the log).
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-wait").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Wait", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var sourceReady = true;
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            // D-073: long wait interval and steady-run time, so only the new paths can bring it back in time: the
            // source's "I'm back" restarts at once (F-3), the first new chunk brings guests back to Live (F-2).
            Notifier = new RecordingNotifier(), StableAfter = TimeSpan.FromSeconds(30),
            SourceWaitInterval = TimeSpan.FromSeconds(30),
            SourceReady = _ => Volatile.Read(ref sourceReady),
        };

        await live.GoLiveAsync(ev.Id, Profile, ct);
        await Task.Delay(2000, ct);
        Volatile.Write(ref sourceReady, false);                      // the phone goes away…
        var pid = GetPid(runner);
        System.Diagnostics.Process.GetProcessById(pid).Kill();       // …and FFmpeg's input ends
        await WaitForAsync(() => store.Events[ev.Id].State == EventState.Paused && !runner.IsRunning, ct);
        await Task.Delay(3000, ct);
        runner.IsRunning.Should().BeFalse("no FFmpeg is started while the source is missing");

        Volatile.Write(ref sourceReady, true);                       // the phone is back
        live.SourceMayBeReady();                                     // what the relay's status change does
        await WaitForAsync(() => runner.IsRunning, ct, seconds: 3);
        await WaitForAsync(() => store.Events[ev.Id].State == EventState.Live, ct, seconds: 15);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task Stall_watchdog_reports_the_stalled_source()
    {
        // D-056: for the phone camera the app asks the phone to restart its camera when video stops. A source that
        // connects nothing (an SRT listener nobody calls) keeps FFmpeg alive without frames — a stall.
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-stall").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Stall", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = new RecordingNotifier(), StallTimeout = TimeSpan.FromSeconds(3), StartupTimeout = TimeSpan.FromSeconds(3),
        };
        var stalled = new List<SourceKind>();
        var warmFlags = new List<bool>();
        live.SourceStalled += (_, kind, warm) => { lock (stalled) { stalled.Add(kind); warmFlags.Add(warm); } };
        var reasons = new List<string>();
        live.PipelineFailed += (_, reason) => { lock (reasons) reasons.Add(reason); };
        var silent = Profile with { Source = new SourceSpec { Kind = SourceKind.Network, Url = "srt://127.0.0.1:39001?mode=listener" } };
        await live.GoLiveAsync(ev.Id, silent, ct);
        await WaitForAsync(() => { lock (stalled) return stalled.Count > 0; }, ct, seconds: 20);
        await WaitForAsync(() => { lock (reasons) return reasons.Count > 0; }, ct, seconds: 20);
        lock (stalled)
        {
            stalled[0].Should().Be(SourceKind.Network);
            warmFlags[0].Should().BeFalse("no SourceWarm: a cold start keeps the D-067 handling");
        }
        // D-110: the log and the incident name the real reason, not FFmpeg's last (often unrelated) line.
        lock (reasons) reasons[0].Should().StartWith("no new video for ");
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task A_slow_start_gets_more_time_than_a_stall()
    {
        // D-067: the first frames may take ~10 s (phone just connected); only a source still silent after the startup
        // allowance counts as stalled.
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-slow").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Slow", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = new RecordingNotifier(), StallTimeout = TimeSpan.FromSeconds(2), StartupTimeout = TimeSpan.FromSeconds(8),
        };
        var stalls = 0;
        live.SourceStalled += (_, _, _) => Interlocked.Increment(ref stalls);
        var silent = Profile with { Source = new SourceSpec { Kind = SourceKind.Network, Url = "srt://127.0.0.1:39002?mode=listener" } };
        await live.GoLiveAsync(ev.Id, silent, ct);
        await Task.Delay(5000, ct);
        Volatile.Read(ref stalls).Should().Be(0, "no frames yet, but still within the startup allowance");
        await WaitForAsync(() => Volatile.Read(ref stalls) > 0, ct, seconds: 20);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task A_start_with_the_source_already_sending_gets_little_time_to_its_first_picture()
    {
        // D-096: the phone already sending when Go live starts FFmpeg → frames within seconds. In the logs the stuck
        // starts never got any and guests waited 40–50 s; now such a start counts as stalled after WarmStartupTimeout,
        // and the stall says so (the phone's camera is restarted at once).
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-warm").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Warm", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = new RecordingNotifier(), StallTimeout = TimeSpan.FromSeconds(2), StartupTimeout = TimeSpan.FromSeconds(30),
            WarmStartupTimeout = TimeSpan.FromSeconds(3), SourceWarm = _ => true,
        };
        var stalls = new List<bool>();
        var started = DateTimeOffset.UtcNow;
        TimeSpan? after = null;
        live.SourceStalled += (_, _, warmStartFailed) => { lock (stalls) { stalls.Add(warmStartFailed); after ??= DateTimeOffset.UtcNow - started; } };
        var silent = Profile with { Source = new SourceSpec { Kind = SourceKind.Network, Url = "srt://127.0.0.1:39003?mode=listener" } };
        await live.GoLiveAsync(ev.Id, silent, ct);
        await WaitForAsync(() => { lock (stalls) return stalls.Count > 0; }, ct, seconds: 20);
        lock (stalls)
        {
            stalls[0].Should().BeTrue("a warm start that never got a picture");
            after!.Value.Should().BeLessThan(TimeSpan.FromSeconds(15), "the warm allowance, not the 30 s startup one");
        }
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task Low_disk_stops_master_but_keeps_live()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-disk").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Disk", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var mirror = new RecordingMirror();
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance) { Mirror = mirror };

        await live.GoLiveAsync(ev.Id, Profile, ct);
        await Task.Delay(3000, ct);
        await live.StopMasterRecordingAsync();
        runner.IsRunning.Should().BeTrue("NFR-05: the live stream continues");
        mirror.Stops.Should().Be(0, "the cloud upload continues too (D-065)");
        runner.CurrentCommand!.MasterPath.Should().BeNull();
        live.MasterRecordingStopped.Should().BeTrue();
        store.Incidents.Should().Contain(i => i.Type == IncidentType.DiskLow);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    [Fact]
    public async Task App_closed_while_live_leaves_playlist_open_for_resume()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-live3").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "T", State = EventState.Scheduled });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);

        var cmd = await live.GoLiveAsync(ev.Id, Profile, ct);
        await Task.Delay(5000, ct);
        await live.SuspendForShutdownAsync(); // what App.OnExit does
        LiveSessionService.ReadMarker(paths)!.ClosedByOperator.Should().BeTrue("deliberate close → no automatic resume");
        (await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct)).Should().NotContain(HlsPlaylist.EndTag, "guests must not see 'ended'");

        await live.GoLiveAsync(ev.Id, Profile, ct); // resume after restart (FR-OPS-04)
        await Task.Delay(4000, ct);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(60), ct);
        var playlist = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct);
        System.Text.RegularExpressions.Regex.Matches(playlist, "#EXT-X-ENDLIST").Count.Should().Be(1);
        playlist.Should().Contain("#EXT-X-DISCONTINUITY").And.Contain("#EXT-X-MEDIA-SEQUENCE:0");
    }

    [Fact]
    public async Task Refuses_second_live_event_and_ended_events()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-live2").FullName);
        var store = new FakeStore();
        var a = store.Add(new LiveEvent { Title = "A", State = EventState.Live });
        var b = store.Add(new LiveEvent { Title = "B", State = EventState.Scheduled });
        var c = store.Add(new LiveEvent { Title = "C", State = EventState.Ended });
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);

        await FluentActions.Invoking(() => live.GoLiveAsync(b.Id, Profile)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*\"A\" is still live*");
        await FluentActions.Invoking(() => live.GoLiveAsync(c.Id, Profile)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*has ended*");
        _ = a;
    }

    [Fact]
    public async Task Empty_masters_from_runs_without_video_are_removed_not_reported_as_failed()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-empty").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Phone away", State = EventState.Ended });
        var dir = Directory.CreateDirectory(paths.EventMasterDir(ev.Id)).FullName;
        var empty = Path.Combine(dir, "master_20261201_221524.mp4");
        await File.WriteAllBytesAsync(empty, [], ct);
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);
        bool? ok = null;
        live.MasterFinalised += (_, success) => ok = success;

        await live.FinaliseMastersAsync(ev.Id, ct);

        File.Exists(empty).Should().BeFalse();
        ok.Should().BeTrue("an FFmpeg run that never got video is not a failed recording");
        (await store.GetRecordingsAsync(ev.Id, ct)).Should().BeEmpty();
    }

    private static int GetPid(LivePipelineRunner runner)
    {
        var field = typeof(LivePipelineRunner).GetField("_process", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((FfmpegProcess)field.GetValue(runner)!).ProcessId!.Value;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct, int seconds = 20)
    {
        for (var i = 0; i < seconds * 5 && !condition(); i++) await Task.Delay(200, ct);
        condition().Should().BeTrue();
    }

    private sealed class RecordingNotifier : IGuestNotifier
    {
        public List<EventState> States { get; } = [];
        public Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default)
        {
            lock (States) States.Add(state);
            return Task.CompletedTask;
        }
    }


    private sealed class RecordingMirror : ILiveMirror
    {
        public int Stops;
        public void Start(Guid eventId) { }
        public bool IsActive(Guid eventId) => false;
        public bool IsReady(Guid eventId) => false;
        public int LastUploadedSegment(Guid eventId) => -1;
        public Task FinishAsync(Guid eventId) => Task.CompletedTask;
        public Task StopAsync() { Interlocked.Increment(ref Stops); return Task.CompletedTask; }
    }
    internal sealed class FakeStore : ILiveEventStore
    {
        public Dictionary<Guid, LiveEvent> Events { get; } = [];
        public List<Incident> Incidents { get; } = [];
        public List<Recording> Recordings { get; } = [];

        /// <summary>Makes a state change fail as a database error would (D-110 tests).</summary>
        public Func<EventState, Exception?>? FailSetState { get; set; }
        /// <summary>Makes reading the recordings fail (D-110 tests).</summary>
        public Exception? FailRecordings { get; set; }

        /// <summary>Holds every read of an event until it completes (D-111: a request while another is running).</summary>
        public Task? Hold { get; set; }

        public LiveEvent Add(LiveEvent e) { Events[e.Id] = e; return e; }
        public async Task<LiveEvent?> GetAsync(Guid id, CancellationToken ct = default)
        {
            if (Hold is { } hold) await hold;
            return Events.GetValueOrDefault(id);
        }
        public Task<LiveEvent?> GetOnAirAsync(CancellationToken ct = default) =>
            Task.FromResult(Events.Values.FirstOrDefault(e => EventStateMachine.IsOnAir(e.State)));
        public Task<LiveEvent> SetStateAsync(Guid id, EventState state, string actor, CancellationToken ct = default)
        {
            if (FailSetState?.Invoke(state) is { } fail) throw fail;
            var e = Events[id];
            e.State = EventStateMachine.Transition(e.State, state);
            return Task.FromResult(e);
        }
        public Task<StreamSession> StartSessionAsync(StreamSession s, CancellationToken ct = default) => Task.FromResult(s);
        public Task EndSessionAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddIncidentAsync(Incident i, CancellationToken ct = default) { lock (Incidents) Incidents.Add(i); return Task.CompletedTask; }
        public Task UpsertRecordingAsync(Recording r, CancellationToken ct = default)
        {
            lock (Recordings) { Recordings.RemoveAll(x => x.Path == r.Path); Recordings.Add(r); }
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<Recording>> GetRecordingsAsync(Guid id, CancellationToken ct = default) =>
            FailRecordings is { } fail ? Task.FromException<IReadOnlyList<Recording>>(fail)
                : Task.FromResult<IReadOnlyList<Recording>>(Recordings.Where(r => r.EventId == id).ToList());
    }
}

[Collection(RealtimeCollection.Name)]
public class PauseTests
{
    [Fact]
    public async Task Pause_and_resume_change_state_and_notify_guests()
    {
        var locator = new FfmpegLocator();
        Assert.SkipWhen(locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-pause").FullName);
        var store = new LiveSessionServiceTests.FakeStore();
        var ev = store.Add(new LiveEvent { Title = "P", State = EventState.Scheduled });
        var notified = new List<EventState>();
        await using var runner = new LivePipelineRunner(locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, locator, paths, NullLogger<LiveSessionService>.Instance)
        {
            Notifier = new Recorder(notified),
        };
        await live.GoLiveAsync(ev.Id, new StreamProfile { Source = SourceSpec.TestPattern(), CaptureWidth = 320, CaptureHeight = 240, Preset = QualityPreset.Weak, EmitPreview = false, RecordMaster = false }, ct);

        await live.SetPausedAsync(true, ct);
        store.Events[ev.Id].State.Should().Be(EventState.Paused);
        runner.IsRunning.Should().BeTrue("the stream continues while paused");
        await live.SetPausedAsync(false, ct);
        store.Events[ev.Id].State.Should().Be(EventState.Live);
        notified.Should().ContainInOrder(EventState.Paused, EventState.Live);

        await live.SetPausedAsync(true, ct);
        await (await live.EndAsync(ct)).WaitAsync(TimeSpan.FromSeconds(30), ct);
        store.Events[ev.Id].State.Should().Be(EventState.Ended, "End works from Paused");
    }

    private sealed class Recorder(List<EventState> list) : IGuestNotifier
    {
        public Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default)
        {
            lock (list) list.Add(state);
            return Task.CompletedTask;
        }
    }
}
