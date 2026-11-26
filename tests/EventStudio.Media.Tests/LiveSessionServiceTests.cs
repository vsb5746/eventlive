using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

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
    public async Task Go_live_crash_resume_end_and_finalise()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-live").FullName);
        var store = new FakeStore();
        var ev = store.Add(new LiveEvent { Title = "Test", State = EventState.Scheduled });
        var notifier = new RecordingNotifier();
        await using var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance) { Notifier = notifier };
        var failures = new List<string>();
        live.PipelineFailed += (_, d) => failures.Add(d);

        // Go live.
        var cmd = await live.GoLiveAsync(ev.Id, Profile, ct);
        store.Events[ev.Id].State.Should().Be(EventState.Live);
        await WaitForAsync(() => notifier.States.Contains(EventState.Live), ct);
        await Task.Delay(4000, ct);

        // Simulate FFmpeg crashing (FR-LIVE-07).
        System.Diagnostics.Process.GetProcessById(GetPid(runner)).Kill();
        await WaitForAsync(() => failures.Count == 1, ct);
        store.Events[ev.Id].State.Should().Be(EventState.Live, "guests keep the page; the operator can resume");
        store.Incidents.Should().ContainSingle(i => i.Type == IncidentType.FfmpegCrash);
        var listedBefore = (await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct)).Split('\n').Count(l => l.StartsWith("seg_"));
        listedBefore.Should().BeGreaterThan(0);

        // Resume into the same playlist.
        var resumed = await live.GoLiveAsync(ev.Id, Profile, ct);
        resumed.Arguments.Should().Contain(a => a.Contains("append_list"));
        await Task.Delay(5000, ct);

        // End → replay + finalised master.
        var finalise = await live.EndAsync(ct);
        store.Events[ev.Id].State.Should().Be(EventState.Ended);
        notifier.States.Should().Contain(EventState.Ended);
        await finalise.WaitAsync(TimeSpan.FromSeconds(60), ct);

        var playlist = await File.ReadAllTextAsync(cmd.HlsPlaylistPath!, ct);
        playlist.Should().Contain("seg_00000.ts", "segments from before the crash are kept for the replay");
        playlist.Should().Contain("#EXT-X-MEDIA-SEQUENCE:0", "players must not see the sequence shift");
        System.Text.RegularExpressions.Regex.Matches(playlist, "#EXT-X-DISCONTINUITY").Count.Should().Be(1);
        var segs = playlist.Split('\n').Where(l => l.StartsWith("seg_")).ToList();
        segs.Should().HaveCountGreaterThan(listedBefore);
        segs.Select(l => int.Parse(l[4..9])).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        playlist.IndexOf("#EXT-X-DISCONTINUITY", StringComparison.Ordinal).Should().BeGreaterThan(playlist.IndexOf(segs[listedBefore - 1], StringComparison.Ordinal),
            "the discontinuity sits exactly where the stream restarted");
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
        Directory.GetFiles(paths.EventMasterDir(ev.Id), "*.finalising.mp4").Should().BeEmpty();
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
        await runner.StopAsync(endPlaylist: false); // what App.OnExit does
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

    private static int GetPid(LivePipelineRunner runner)
    {
        var field = typeof(LivePipelineRunner).GetField("_process", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((FfmpegProcess)field.GetValue(runner)!).ProcessId!.Value;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(200, ct);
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

    internal sealed class FakeStore : ILiveEventStore
    {
        public Dictionary<Guid, LiveEvent> Events { get; } = [];
        public List<Incident> Incidents { get; } = [];
        public List<Recording> Recordings { get; } = [];

        public LiveEvent Add(LiveEvent e) { Events[e.Id] = e; return e; }
        public Task<LiveEvent?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Events.GetValueOrDefault(id));
        public Task<LiveEvent?> GetOnAirAsync(CancellationToken ct = default) =>
            Task.FromResult(Events.Values.FirstOrDefault(e => EventStateMachine.IsOnAir(e.State)));
        public Task<LiveEvent> SetStateAsync(Guid id, EventState state, string actor, CancellationToken ct = default)
        {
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
            Task.FromResult<IReadOnlyList<Recording>>(Recordings.Where(r => r.EventId == id).ToList());
    }
}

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
