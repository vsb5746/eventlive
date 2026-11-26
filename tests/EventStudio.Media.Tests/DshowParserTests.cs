using EventStudio.Core.Media;
using EventStudio.Media.Devices;

namespace EventStudio.Media.Tests;

public class DshowParserTests
{
    // FFmpeg ≥ 5 format (incl. a capture card exposing both video and audio, and duplicate names).
    private const string ModernListing = """
        [dshow @ 000001c3a0a0] "Integrated Camera" (video)
        [dshow @ 000001c3a0a0]   Alternative name "@device_pnp_\\?\usb#vid_04f2&pid_b6d9&mi_00#6&1"
        [dshow @ 000001c3a0a0] "USB Video" (video)
        [dshow @ 000001c3a0a0]   Alternative name "@device_pnp_\\?\usb#vid_534d&pid_2109&mi_00#7&a"
        [dshow @ 000001c3a0a0] "USB Video" (video)
        [dshow @ 000001c3a0a0]   Alternative name "@device_pnp_\\?\usb#vid_534d&pid_2109&mi_00#7&b"
        [dshow @ 000001c3a0a0] "Elgato Cam Link 4K" (video, audio)
        [dshow @ 000001c3a0a0]   Alternative name "@device_pnp_\\?\usb#vid_0fd9&pid_0066"
        [dshow @ 000001c3a0a0] "OBS Virtual Camera" (none)
        [dshow @ 000001c3a0a0]   Alternative name "@device_sw_{860BB310}"
        [dshow @ 000001c3a0a0] "Microphone (USB Audio)" (audio)
        [dshow @ 000001c3a0a0]   Alternative name "@device_cm_{33D9A762-90C8-11D0-BD43-00A0C911CE86}\wave_{1}"
        dummy: Immediate exit requested
        """;

    private const string LegacyListing = """
        [dshow @ 0000000000a1] DirectShow video devices (some may be both video and audio devices)
        [dshow @ 0000000000a1]  "HD Pro Webcam C920"
        [dshow @ 0000000000a1]     Alternative name "@device_pnp_\\?\usb#vid_046d&pid_082d"
        [dshow @ 0000000000a1] DirectShow audio devices
        [dshow @ 0000000000a1]  "Microphone (HD Pro Webcam C920)"
        [dshow @ 0000000000a1]     Alternative name "@device_cm_{33D9A762}\wave_{2}"
        """;

    [Fact]
    public void Parses_modern_listing()
    {
        var devices = DshowParser.ParseDevices(ModernListing);

        devices.Should().HaveCount(5, "the (none) device cannot be captured");
        devices[0].Should().Be(new CaptureDevice("Integrated Camera", @"@device_pnp_\\?\usb#vid_04f2&pid_b6d9&mi_00#6&1", DeviceKind.Video));
        devices.Count(d => d.Name == "USB Video").Should().Be(2);
        devices.Single(d => d.Name.StartsWith("Elgato")).Kind.Should().Be(DeviceKind.Video | DeviceKind.Audio);
        devices.Last().Kind.Should().Be(DeviceKind.Audio);
    }

    [Fact]
    public void Parses_legacy_listing_with_section_headers()
    {
        var devices = DshowParser.ParseDevices(LegacyListing);
        devices.Should().HaveCount(2);
        devices[0].Kind.Should().Be(DeviceKind.Video);
        devices[1].Kind.Should().Be(DeviceKind.Audio);
        devices[1].AlternativeName.Should().StartWith("@device_cm_");
    }

    [Fact]
    public void Ambiguous_names_use_the_alternative_name()
    {
        var d = new CaptureDevice("USB Video", "@device_pnp_x", DeviceKind.Video);
        d.FfmpegId(nameIsAmbiguous: true).Should().Be("@device_pnp_x");
        d.FfmpegId(nameIsAmbiguous: false).Should().Be("USB Video");
    }

    [Fact]
    public void Parses_video_options()
    {
        const string options = """
            [dshow @ 0000020b] DirectShow video device options (from video devices)
            [dshow @ 0000020b]  Pin "Capture" (alternative pin name "0")
            [dshow @ 0000020b]   vcodec=mjpeg  min s=1920x1080 fps=5 max s=1920x1080 fps=60
            [dshow @ 0000020b]   vcodec=mjpeg  min s=1280x720 fps=5 max s=1280x720 fps=60 (tv, bt709)
            [dshow @ 0000020b]   pixel_format=yuyv422  min s=1920x1080 fps=5 max s=1920x1080 fps=5
            [dshow @ 0000020b]   pixel_format=nv12  min s=1920x1080 fps=29.97 max s=1920x1080 fps=30
            video=USB Video: Immediate exit requested
            """;

        var caps = DshowParser.ParseVideoOptions(options);

        caps.Should().HaveCount(4);
        caps[0].Should().Be(new VideoCapability(null, "mjpeg", 1920, 1080, 5, 60));
        caps[2].PixelFormat.Should().Be("yuyv422");
        caps[3].MinFps.Should().BeApproximately(29.97, 0.001);
    }
}
