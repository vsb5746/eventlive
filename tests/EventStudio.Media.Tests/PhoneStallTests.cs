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

    [Theory]
    [InlineData(32.0)]   // only sound: the iPhone stopped its camera (D-056)
    [InlineData(0.0)]
    [InlineData(null)]   // rate unknown
    public void No_video_arriving_restarts_the_camera(double? kbps) =>
        PhoneRelay.RestartCamera(kbps, null, T0).Should().BeTrue();
}
