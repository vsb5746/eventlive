using EventStudio.Core.Phone;
using EventStudio.Media.Phone;

namespace EventStudio.Media.Tests;

/// <summary>
/// D-121: which phone goes on air. The main phone unless it sends no video and the backup does; the backup stays on air
/// until it stops, or the main phone has sent video (not only sound) steadily for a while — each switch costs guests a
/// few seconds, so a main phone that keeps dropping out doesn't take the picture back at every return.
/// </summary>
public sealed class BackupCameraTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Return = TimeSpan.FromSeconds(30);

    /// <summary>A phone connected <paramref name="connectedFor"/> ago, its last data <paramref name="quietFor"/> ago.</summary>
    private static PhoneFeedStatus Phone(double connectedFor, double quietFor = 0) =>
        new(true, "H264 + Opus", T0.AddSeconds(-connectedFor), T0.AddSeconds(-quietFor), 1_000_000, false);

    private static readonly PhoneFeedStatus Gone = PhoneFeedStatus.None;

    private static CameraRole Choose(CameraRole active, PhoneFeedStatus main, PhoneFeedStatus backup, double? mainKbps = 3000,
        DateTimeOffset? trouble = null) => PhoneRelay.Choose(active, main, backup, mainKbps, trouble, T0, Return);

    [Fact]
    public void The_main_phone_stays_on_air_while_it_sends()
    {
        Choose(CameraRole.Main, Phone(60), Phone(60)).Should().Be(CameraRole.Main);
        Choose(CameraRole.Main, Phone(60), Gone).Should().Be(CameraRole.Main);
        Choose(CameraRole.Main, Gone, Gone).Should().Be(CameraRole.Main, "nothing to switch to");
    }

    [Fact]
    public void The_backup_goes_on_air_when_the_main_phone_stops_sending()
    {
        Choose(CameraRole.Main, Gone, Phone(60)).Should().Be(CameraRole.Backup, "the main phone left");
        Choose(CameraRole.Main, Phone(60, quietFor: 5), Phone(60)).Should().Be(CameraRole.Backup, "connected but nothing for 5 s");
        Choose(CameraRole.Main, Gone, Phone(60, quietFor: 5)).Should().Be(CameraRole.Main, "the backup isn't sending either");
    }

    [Fact]
    public void A_backup_alone_is_on_air()
    {
        // Only a phone set as "backup" connected: it streams, as a single phone would.
        Choose(CameraRole.Main, Gone, Phone(5)).Should().Be(CameraRole.Backup);
    }

    [Fact]
    public void The_main_phone_returns_only_after_sending_steadily()
    {
        Choose(CameraRole.Backup, Phone(10), Phone(60)).Should().Be(CameraRole.Backup, "back 10 s ago: not yet");
        Choose(CameraRole.Backup, Phone(31), Phone(60)).Should().Be(CameraRole.Main, "30 s of video");
        Choose(CameraRole.Backup, Phone(31), Phone(60), mainKbps: 40).Should().Be(CameraRole.Backup, "sound only: its camera is still stopped");
        Choose(CameraRole.Backup, Phone(31), Phone(60), mainKbps: null).Should().Be(CameraRole.Backup, "not measured yet");
    }

    [Fact]
    public void A_main_phone_whose_camera_stalled_on_air_must_prove_itself_again()
    {
        // Its connection stayed up (sound kept coming), so "connected for" alone would bring it back at once.
        Choose(CameraRole.Backup, Phone(300), Phone(60), trouble: T0.AddSeconds(-10)).Should().Be(CameraRole.Backup);
        Choose(CameraRole.Backup, Phone(300), Phone(60), trouble: T0.AddSeconds(-31)).Should().Be(CameraRole.Main);
        // A reconnection after the stall counts from the reconnection.
        Choose(CameraRole.Backup, Phone(5), Phone(60), trouble: T0.AddSeconds(-60)).Should().Be(CameraRole.Backup);
    }

    [Fact]
    public void The_main_phone_returns_at_once_when_the_backup_stops()
    {
        Choose(CameraRole.Backup, Phone(2), Gone).Should().Be(CameraRole.Main);
        Choose(CameraRole.Backup, Gone, Gone).Should().Be(CameraRole.Backup, "nothing to switch to");
    }

    [Fact]
    public void The_studio_says_which_phone_is_on_air()
    {
        var sending = new PhoneFeedStatus(true, "H264 + Opus", T0, T0, 25_000_000, true);
        StudioText.Phones(new PhoneFeeds(sending, Gone, CameraRole.Main), null, live: true)
            .Should().Be("📱 Phone sending video (H264 + Opus), 25 MB received — on air");
        StudioText.Phones(new PhoneFeeds(sending, sending, CameraRole.Main), null, live: true)
            .Should().EndWith("— on air · backup phone ready");
        StudioText.Phones(new PhoneFeeds(Gone, sending, CameraRole.Backup), null, live: true)
            .Should().Be("📱 Backup phone sending video (H264 + Opus), 25 MB received — on air · main phone not connected");
        StudioText.Phones(new PhoneFeeds(sending, sending, CameraRole.Backup), null, live: true)
            .Should().EndWith(" · main phone back, returns when it has sent steadily");
        StudioText.Phones(new PhoneFeeds(Gone, Gone, CameraRole.Main), "Port 8189 is in use", live: false).Should().Be("⚠ Port 8189 is in use");
    }
}
