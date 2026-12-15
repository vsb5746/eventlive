using EventStudio.Core.Media;
using EventStudio.Core.Phone;
using EventStudio.Media.Cloud;
using EventStudio.Media.Process;

namespace EventStudio.Media.Tests;

/// <summary>D-111: the Studio screen's status lines (moved out of the WPF code so they are tested).</summary>
public class StudioTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_cloud_line_says_where_guests_watch_from_and_what_is_wrong()
    {
        StudioText.Cloud(CloudMirrorStatus.Off, Now).Should().Be(((string?)null, false));
        StudioText.Cloud(CloudMirrorStatus.Off with { OffReason = new CloudOffReason("cloud delivery is off in Settings", false) }, Now)
            .Should().Be(("🖥️ Guests watch from this PC — cloud delivery is off in Settings.", false));
        StudioText.Cloud(CloudMirrorStatus.Off with { OffReason = new CloudOffReason("the upload key is missing", true) }, Now).Problem
            .Should().BeTrue();

        var on = new CloudMirrorStatus(true, true, null, 0, 0, null);
        StudioText.Cloud(on, Now).Should().Be(("☁️ Cloud delivery: starting the first upload…", false));
        StudioText.Cloud(on with { Healthy = false, LastError = "HTTP 503" }, Now)
            .Should().Be(("⚠️ Cloud uploads are failing — new guests watch from this PC (limited by your upload). HTTP 503", true));

        var uploading = on with { LastUploadAt = Now.AddSeconds(-3), SegmentsUploaded = 42, BytesUploaded = 12_000_000 };
        var (text, problem) = StudioText.Cloud(uploading, Now);
        problem.Should().BeFalse();
        text.Should().Be("☁️ Guests watch from the cloud   ·   last upload 3s ago   ·   42 chunks, 12 MB uploaded");
        StudioText.Cloud(uploading with { CopiesBehind = "480p", LowerQualitiesMissing = true }, Now).Text.Should()
            .EndWith("⚠️ 480p upload behind — guests get the other qualities   ·   ⚠️ Lower qualities not available yet — guests get the phone's quality");
    }

    [Fact]
    public void The_phone_line_follows_the_connection()
    {
        var none = new PhoneFeedStatus(false, null, null, null, 0, false);
        StudioText.Phone(none, null, live: false).Should().Be(StudioText.NoPhone);
        StudioText.Phone(none, "Port 8189 is in use", live: false).Should().Be("⚠ Port 8189 is in use");
        var connected = none with { Connected = true, MimeType = "H264 + Opus" };
        StudioText.Phone(connected, null, live: false).Should().Be("📱 Phone connected — waiting for video…");
        var sending = connected with { LastDataAt = Now, BytesReceived = 25_000_000, FeedingPipeline = true };
        StudioText.Phone(sending, null, live: false).Should().Be("📱 Phone sending video (H264 + Opus), 25 MB received");
        StudioText.Phone(sending, null, live: true).Should().EndWith(" — on air");
    }

    [Fact]
    public void Stats_and_self_healing_lines()
    {
        StudioText.Stats(null, null).Should().Be("Starting…");
        StudioText.Stats(new FfmpegProgress(100, 25, TimeSpan.FromSeconds(4), 1, 2, 1.0, false), "4.1 Mbps")
            .Should().Be("Encoder FPS 25   ·   Outgoing 4.1 Mbps   ·   Dropped 2   ·   Duplicated 1   ·   Speed 1.00×");
        StudioText.Healing(1, TimeSpan.FromSeconds(2)).Should().Contain("restarting by itself (in 2 s)");
        StudioText.Healing(3, TimeSpan.FromSeconds(10)).Should().StartWith("Still reconnecting (attempt 3).");
    }
}
