using EventStudio.Core.Media;
using EventStudio.Media.Devices;

namespace EventStudio.Media.Tests;

public class CapabilitySelectorTests
{
    // Typical cheap UVC HDMI dongle: 1080p raw only at 5 fps, MJPEG up to 60.
    private static readonly VideoCapability[] Dongle =
    [
        new(null, "mjpeg", 1920, 1080, 5, 60),
        new(null, "mjpeg", 1280, 720, 5, 60),
        new("yuyv422", null, 1920, 1080, 5, 5),
        new("yuyv422", null, 1280, 720, 5, 10),
        new("nv12", null, 640, 480, 5, 30),
    ];

    [Fact]
    public void Picks_mjpeg_when_raw_cannot_do_the_frame_rate() =>
        CapabilitySelector.Select(Dongle, 1920, 1080, 25).Should().Be(Dongle[0]);

    [Fact]
    public void Prefers_raw_when_it_supports_the_request()
    {
        VideoCapability[] usb3 = [new(null, "mjpeg", 1920, 1080, 5, 60), new("nv12", null, 1920, 1080, 5, 60)];
        CapabilitySelector.Select(usb3, 1920, 1080, 25)!.PixelFormat.Should().Be("nv12");
    }

    [Fact]
    public void Falls_back_to_closest_size()
    {
        VideoCapability[] webcam = [new("yuyv422", null, 640, 480, 5, 30), new(null, "mjpeg", 1280, 720, 5, 30)];
        var pick = CapabilitySelector.Select(webcam, 1920, 1080, 25)!;
        (pick.Width, pick.Height).Should().Be((1280, 720));
    }

    [Fact]
    public void Clamps_fps_into_supported_range() =>
        CapabilitySelector.EffectiveFps(new VideoCapability("nv12", null, 1920, 1080, 5, 30), 50).Should().Be(30);

    [Fact]
    public void Empty_list_returns_null() => CapabilitySelector.Select([], 1920, 1080, 25).Should().BeNull();
}
