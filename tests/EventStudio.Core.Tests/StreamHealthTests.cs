using EventStudio.Core.Events;
using EventStudio.Core.Media;

namespace EventStudio.Core.Tests;

/// <summary>D-086: the phone's health light.</summary>
public class StreamHealthTests
{
    private static readonly PcStreamHealth Flowing = new(VideoArriving: true, Restarting: false, CloudUploading: true);

    private static HealthLight Light(EventState state = EventState.Live, bool phone = true, PcStreamHealth? pc = null, int watching = 4, int buffering = 0) =>
        StreamHealth.Compute(state, phone, pc ?? Flowing, new GuestPlayback(watching, buffering));

    [Fact]
    public void Before_going_live_the_light_shows_whether_video_reaches_the_PC()
    {
        StreamHealth.Compute(EventState.Scheduled, true, null, GuestPlayback.None).Should().Be(new HealthLight("green", "Video reaches the PC — ready to go live"));
        StreamHealth.Compute(EventState.Scheduled, false, null, GuestPlayback.None).Level.Should().Be("red");
        StreamHealth.Compute(EventState.Live, true, null, GuestPlayback.None).Level.Should().Be("green", "not live on this PC (yet)");
    }

    [Fact]
    public void Green_while_video_flows_and_guests_watch_smoothly()
    {
        Light().Should().Be(new HealthLight("green", "Live — 4 guests watching smoothly"));
        Light(watching: 1).Text.Should().Be("Live — 1 guest watching smoothly");
        Light(watching: 0).Text.Should().Be("Live — video is flowing");
        Light(watching: 4, buffering: 1).Level.Should().Be("green", "one guest of four on a weak signal");
        Light(watching: 1, buffering: 1).Should().Be(new HealthLight("amber", "The only guest watching is buffering"));
        Light(pc: Flowing with { CloudUploading = null }).Level.Should().Be("green", "cloud delivery off");
    }

    [Fact]
    public void Amber_when_a_lower_copy_falls_behind_in_the_cloud() =>
        // D-102: the phone's own quality still reaches guests from the cloud, but one choice is gone.
        Light(pc: Flowing with { CloudCopiesBehind = "720p" })
            .Should().Be(new HealthLight("amber", "Cloud upload of 720p behind — guests get the other qualities"));

    [Theory]
    [InlineData(EventState.Paused, true, true, false, true, 4, 0, "Paused — guests see “We'll be right back”")]
    [InlineData(EventState.Live, true, true, true, true, 4, 0, "The stream is restarting")]
    [InlineData(EventState.Live, true, true, false, false, 4, 0, "Cloud upload behind — guests watch from the PC")]
    [InlineData(EventState.Live, true, true, false, true, 6, 2, "2 of 6 guests buffering")]
    public void Amber_when_something_needs_an_eye(EventState state, bool phone, bool video, bool restarting, bool cloud, int watching, int buffering, string text) =>
        Light(state, phone, new PcStreamHealth(video, restarting, cloud), watching, buffering).Should().Be(new HealthLight("amber", text));

    [Theory]
    [InlineData(false, true, false, 4, 0, "Guests get no new video")]
    [InlineData(true, false, false, 4, 0, "Guests get no new video")]
    [InlineData(true, false, true, 4, 0, "No video — the stream is restarting")]
    [InlineData(true, true, false, 3, 3, "All 3 guests are stuck buffering")]
    public void Red_when_guests_get_no_video(bool phone, bool video, bool restarting, int watching, int buffering, string text) =>
        Light(EventState.Live, phone, new PcStreamHealth(video, restarting, true), watching, buffering).Should().Be(new HealthLight("red", text));

    [Fact]
    public void Amber_not_red_while_the_stream_starts()
    {
        // Just after Go Live FFmpeg waits for its first frame: not a fault yet.
        var starting = new PcStreamHealth(VideoArriving: false, Restarting: false, CloudUploading: null, Starting: true);
        Light(pc: starting).Should().Be(new HealthLight("amber", "Starting the stream…"));
        Light(phone: false, pc: starting).Level.Should().Be("red", "the phone sends nothing: it won't start");
    }
}
