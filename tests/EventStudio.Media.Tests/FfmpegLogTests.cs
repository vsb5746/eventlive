using EventStudio.Media.Process;

namespace EventStudio.Media.Tests;

/// <summary>D-059: decoder messages from joining a live stream mid-way stay out of the app log.</summary>
public class FfmpegLogTests
{
    [Theory]
    [InlineData("[h264 @ 000001c638998000] non-existing PPS 0 referenced", true)]
    [InlineData("[h264 @ 000001c638998000] no frame!", true)]
    [InlineData("[in#0/rtsp @ 000002a2b0c10a40] Failed reading RTSP data: End of file", false)]
    [InlineData("[h264 @ 0000017d2388a440] error while decoding MB 15 41", false)]
    [InlineData("Error opening input files: Server returned 404 Not Found", false)]
    public void Only_mid_stream_join_messages_are_noise(string line, bool noise) =>
        FfmpegProcess.IsJoinNoise(line).Should().Be(noise);
}
