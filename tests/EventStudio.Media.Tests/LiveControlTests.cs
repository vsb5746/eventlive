using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Core.Phone;
using EventStudio.Core.Settings;
using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>D-111: Go live, pause and End in one place, for the Studio and the paired phone (FR-LIVE-02/06, FR-PHONE-04).</summary>
[Collection(RealtimeCollection.Name)]
public class LiveControlTests
{
    private static readonly FfmpegLocator Locator = new();

    private static readonly StreamProfile Pattern = new()
    {
        Source = SourceSpec.TestPattern(), CaptureWidth = 320, CaptureHeight = 240, Preset = QualityPreset.Weak,
        EmitPreview = false, RecordMaster = false,
    };

    [Fact]
    public void The_phone_streams_with_the_studios_saved_choices()
    {
        var s = new AppSettings
        {
            Preset = QualityPreset.Weak, PhonePassThrough = true, GuestRenditions = true, DetectedEncoder = EncoderKind.Nvenc,
            Fps = 30, AudioDelayMs = 120, RotationDegrees = 90, Mirror = true,
        };
        var p = LiveControl.ProfileFrom(s, LiveControl.PhoneSource(s, "srt://127.0.0.1:18890?streamid=read:phone"));
        p.Source.Kind.Should().Be(SourceKind.Phone);
        p.Source.Url.Should().StartWith("srt://127.0.0.1:18890");
        p.Source.NetworkHasAudio.Should().BeTrue("the phone page always sends a sound track");
        p.Source.PassThrough.Should().BeTrue();
        p.Source.GuestRenditions.Should().BeTrue();
        (p.Preset, p.Encoder, p.Fps, p.AudioDelayMs, p.RotationDegrees, p.Mirror).Should().Be((QualityPreset.Weak, EncoderKind.Nvenc, 30, 120, 90, true));
        LiveControl.PhoneLimitsFor(s).Should().Be(new PhoneLimits(854, 480, 1200), "pass-through: the phone sends at the preset (D-061)");

        s.PhonePassThrough = false;
        LiveControl.PhoneSource(s, "x").GuestRenditions.Should().BeFalse("copies only come with pass-through (D-097)");
        LiveControl.PhoneLimitsFor(s).Should().BeNull("without pass-through the phone chooses");
        LiveControl.ProfileFrom(new AppSettings(), SourceSpec.TestPattern()).Encoder.Should().Be(EncoderKind.X264, "before the encoder is detected");
    }

    [Fact]
    public async Task The_phone_goes_live_pauses_and_ends_only_its_own_event()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var (control, live, store, phone, runner) = Create("es-control");
        await using var _ = runner;
        var ev = store.Add(new LiveEvent { Title = "Phone", State = EventState.Scheduled });
        var other = store.Add(new LiveEvent { Title = "Other", State = EventState.Scheduled });
        IPhoneCameraController fromPhone = control;
        var ended = new List<Guid>();
        control.Ended += ended.Add;

        (await fromPhone.GoLiveAsync(ev.Id, ct)).Should().Be("Start the camera on this phone first.");
        live.LiveEventId.Should().BeNull();

        phone.Connected = true;
        (await fromPhone.GoLiveAsync(ev.Id, ct)).Should().BeNull();
        store.Events[ev.Id].State.Should().Be(EventState.Live);
        control.Profile!.Source.Kind.Should().Be(SourceKind.Phone, "the Studio shows the phone as the source");
        control.Profile.Source.Url.Should().Be(phone.ReadUrl);
        phone.Limits.Should().Be(new PhoneLimits(1280, 720, 2500), "pass-through at the saved Normal preset");
        (await fromPhone.GoLiveAsync(ev.Id, ct)).Should().BeNull("pressing Go live again is fine");
        (await fromPhone.GoLiveAsync(other.Id, ct)).Should().Be("Another event is live on the PC. End it there first.");

        (await fromPhone.SetPausedAsync(other.Id, true, ct)).Should().Be("This event isn't live.");
        (await fromPhone.SetPausedAsync(ev.Id, true, ct)).Should().BeNull();
        control.IsPaused.Should().BeTrue();
        store.Events[ev.Id].State.Should().Be(EventState.Paused);
        (await fromPhone.SetPausedAsync(ev.Id, true, ct)).Should().BeNull("already paused");
        (await fromPhone.SetPausedAsync(ev.Id, false, ct)).Should().BeNull();
        store.Events[ev.Id].State.Should().Be(EventState.Live);

        (await fromPhone.EndAsync(other.Id, ct)).Should().Be("This event isn't live.");
        live.LiveEventId.Should().Be(ev.Id);
        (await fromPhone.EndAsync(ev.Id, ct)).Should().BeNull();
        store.Events[ev.Id].State.Should().Be(EventState.Ended);
        ended.Should().Equal(ev.Id);
        control.Profile.Should().BeNull();
        control.IsPaused.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_request_while_one_runs_is_told_to_wait_and_failures_are_explained()
    {
        Assert.SkipWhen(Locator.FindFfmpeg() is null, "FFmpeg not installed");
        var ct = TestContext.Current.CancellationToken;
        var (control, _, store, _, runner) = Create("es-busy");
        await using var _r = runner;
        var ev = store.Add(new LiveEvent { Title = "Busy", State = EventState.Scheduled });
        var gone = store.Add(new LiveEvent { Title = "Gone", State = EventState.Ended });
        var changes = 0;
        control.Changed += () => Interlocked.Increment(ref changes);

        (await control.GoLiveAsync(gone.Id, Pattern, ct)).Should().Be("Could not start the stream: This event has ended. Duplicate it to stream again.");
        (await control.EndAsync(ct)).Should().Be("This event isn't live.");

        var hold = new TaskCompletionSource();
        store.Hold = hold.Task;
        var first = control.GoLiveAsync(ev.Id, Pattern, ct);
        control.IsBusy.Should().BeTrue();
        (await control.EndAsync(ct)).Should().Be(LiveControl.Busy);
        (await control.GoLiveAsync(ev.Id, Pattern, ct)).Should().Be(LiveControl.Busy);
        store.Hold = null;
        hold.SetResult();
        (await first).Should().BeNull();
        control.IsBusy.Should().BeFalse();
        changes.Should().BeGreaterThanOrEqualTo(2, "the Studio hears when it is busy and when it is done");

        // The Studio's End ends whatever is live.
        (await control.EndAsync(ct)).Should().BeNull();
        store.Events[ev.Id].State.Should().Be(EventState.Ended);
    }

    private static (LiveControl, LiveSessionService, LiveSessionServiceTests.FakeStore, FakePhone, LivePipelineRunner) Create(string name)
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory(name).FullName);
        var store = new LiveSessionServiceTests.FakeStore();
        var runner = new LivePipelineRunner(Locator, paths, NullLoggerFactory.Instance);
        var live = new LiveSessionService(store, runner, Locator, paths, NullLogger<LiveSessionService>.Instance);
        var phone = new FakePhone();
        // Nothing serves the phone's address here: self-healing waits for "the phone" instead of restarting FFmpeg.
        live.SourceReady = kind => kind != SourceKind.Phone;
        var control = new LiveControl(live, store, new AppSettings(), phone, Locator, NullLogger<LiveControl>.Instance);
        return (control, live, store, phone, runner);
    }

    private sealed class FakePhone : IPhoneRelay
    {
        public bool Connected { get; set; }
        public PhoneFeedStatus Status => new(Connected, "H264 + Opus", null, null, 0, false);
        public string? UnavailableReason => null;
        public PhoneLimits? Limits { get; private set; }
        public void SetLimits(PhoneLimits? limits) => Limits = limits;
        public PhoneFeeds Feeds => new(Status, PhoneFeedStatus.None, CameraRole.Main);
        public string ReadUrl => "srt://127.0.0.1:9?streamid=read:phone";
        public event Action? StatusChanged { add { } remove { } }
        public event Action<CameraRole>? CameraRestartRequested { add { } remove { } }
        public event Action? LimitsChanged { add { } remove { } }
        public Task<WhipResult> PublishAsync(string offerSdp, string? userAgent, CameraRole role, CancellationToken ct = default) => throw new NotSupportedException();
        public Task EndPublishAsync(string sessionId, CameraRole role, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
