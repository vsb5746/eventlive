using EventStudio.Media.Phone;

namespace EventStudio.Media.Tests;

/// <summary>
/// D-067: when the live pipeline stalls with the phone connected, restart the phone's camera only if the phone is not
/// sending video (an iPhone that stopped its camera still sends sound, D-056). A real log had FFmpeg stuck while the
/// phone sent 3.6 Mbps; the camera restart cost 20 of the 33 seconds guests waited.
/// </summary>
public sealed class PhoneStallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 21, 21, 0, TimeSpan.Zero);

    private static List<(DateTimeOffset, long)> Samples(int seconds, long bytesPerSecond) =>
        Enumerable.Range(0, seconds + 1).Select(i => (T0.AddSeconds(i), i * bytesPerSecond)).ToList();

    [Fact]
    public void Measures_what_the_phone_sent_recently()
    {
        var now = T0.AddSeconds(10);
        PhoneRelay.Kbps(Samples(10, 450_000), now, PhoneRelay.RateWindow).Should().BeApproximately(3600, 1, "450 KB/s = 3.6 Mbps");
        PhoneRelay.Kbps(Samples(10, 4_000), now, PhoneRelay.RateWindow).Should().BeApproximately(32, 1, "sound only");
    }

    [Fact]
    public void Too_few_or_old_samples_give_no_rate()
    {
        PhoneRelay.Kbps([], T0, PhoneRelay.RateWindow).Should().BeNull();
        PhoneRelay.Kbps([(T0, 0L)], T0, PhoneRelay.RateWindow).Should().BeNull();
        PhoneRelay.Kbps(Samples(3, 450_000), T0.AddMinutes(1), PhoneRelay.RateWindow).Should().BeNull("nothing recent");
    }

    [Fact]
    public void Video_still_arriving_restarts_only_the_pipeline_the_first_time()
    {
        PhoneRelay.RestartCamera(3600, null, T0).Should().BeFalse();
        PhoneRelay.RestartCamera(3600, T0.AddSeconds(-30), T0).Should().BeTrue("a second stall within a minute: try the camera");
        PhoneRelay.RestartCamera(3600, T0.AddMinutes(-5), T0).Should().BeFalse("an old stall doesn't count");
    }

    [Fact]
    public void A_warm_start_without_a_picture_restarts_the_camera_at_once()
    {
        // D-096: three logged Go lives (the phone turned at that moment) got no picture; the pipeline restart never
        // helped, the camera restart always did.
        PhoneRelay.RestartCamera(3600, null, T0, warmStartFailed: true).Should().BeTrue();
        PhoneRelay.RestartCamera(3600, null, T0, warmStartFailed: false).Should().BeFalse("mid-stream stalls keep D-067");
    }

    [Fact]
    public void Warm_means_sending_video_for_a_while()
    {
        var now = T0.AddSeconds(60);
        var sending = new EventStudio.Core.Phone.PhoneFeedStatus(true, "H264 + Opus", T0, now.AddSeconds(-1), 30_000_000, true);
        PhoneRelay.Warm(sending, now).Should().BeTrue();
        PhoneRelay.Warm(sending with { ConnectedAt = now.AddSeconds(-5) }, now).Should().BeFalse("just connected: D-067's slow first frames");
        PhoneRelay.Warm(sending with { MimeType = "Opus" }, now).Should().BeFalse("sound only");
        PhoneRelay.Warm(sending with { LastDataAt = now.AddSeconds(-10) }, now).Should().BeFalse("nothing arriving");
        PhoneRelay.Warm(sending with { Connected = false }, now).Should().BeFalse();
    }

    [Theory]
    [InlineData(32.0)]   // only sound: the iPhone stopped its camera (D-056)
    [InlineData(0.0)]
    [InlineData(null)]   // rate unknown
    public void No_video_arriving_restarts_the_camera(double? kbps) =>
        PhoneRelay.RestartCamera(kbps, null, T0).Should().BeTrue();

    // D-076 (F-15c): only changes people see go out at once; the data counter alone at most every 5 s.
    private static readonly EventStudio.Core.Phone.PhoneFeedStatus Sending =
        new(true, "H264 + Opus", T0, T0.AddSeconds(9), 4_000_000, true);

    [Fact]
    public void A_growing_data_counter_alone_is_passed_on_every_five_seconds()
    {
        var more = Sending with { LastDataAt = T0.AddSeconds(10), BytesReceived = 4_500_000 };
        PhoneRelay.ShouldNotify(Sending, more, T0.AddSeconds(9), T0.AddSeconds(10)).Should().BeFalse();
        PhoneRelay.ShouldNotify(Sending, more, T0.AddSeconds(5), T0.AddSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public void Visible_changes_are_passed_on_at_once()
    {
        var last = T0.AddSeconds(9); var now = T0.AddSeconds(10);
        PhoneRelay.ShouldNotify(Sending, Sending with { FeedingPipeline = false }, last, now).Should().BeTrue();
        PhoneRelay.ShouldNotify(Sending, new(false, null, null, null, 0, false), last, now).Should().BeTrue();
        PhoneRelay.ShouldNotify(Sending, Sending with { MimeType = "H264" }, last, now).Should().BeTrue();
        PhoneRelay.ShouldNotify(Sending with { LastDataAt = null }, Sending, last, now).Should().BeTrue("video started");
    }

    // D-081 (review 0.13.0 item 2): "ready" for the pipeline means a video track and data in the last 3 s.
    [Fact]
    public void The_phone_counts_as_sending_video_only_with_a_video_track_and_recent_data()
    {
        var now = Sending.LastDataAt!.Value.AddSeconds(1);
        PhoneRelay.SendingVideo(Sending, now).Should().BeTrue();
        PhoneRelay.SendingVideo(Sending, now.AddSeconds(5)).Should().BeFalse("connected but nothing for 6 s");
        PhoneRelay.SendingVideo(Sending with { LastDataAt = null }, now).Should().BeFalse("no data yet");
        PhoneRelay.SendingVideo(Sending with { MimeType = "Opus" }, now).Should().BeFalse("sound only");
        PhoneRelay.SendingVideo(Sending with { MimeType = null }, now).Should().BeFalse();
        PhoneRelay.SendingVideo(Sending with { Connected = false }, now).Should().BeFalse();
        PhoneRelay.SendingVideo(Sending with { MimeType = "Opus + VP8" }, now).Should().BeTrue();
    }
}
