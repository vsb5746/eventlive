using EventStudio.Media.Pipeline;
using EventStudio.Media.Process;

namespace EventStudio.Media.Tests;

public class StreamParsingTests
{
    [Fact]
    public void Stderr_parser_separates_progress_levels_and_log()
    {
        var parser = new FfmpegStderrParser();
        var progress = new List<FfmpegProgress>();
        var levels = new List<AudioLevels>();
        var log = new List<string>();
        parser.Progress += progress.Add;
        parser.Levels += levels.Add;
        parser.LogLine += log.Add;

        string[] lines =
        [
            "frame=313", "fps=25.63", "stream_0_0_q=23.0", "bitrate=N/A", "total_size=N/A",
            "out_time_us=12400000", "dup_frames=2", "drop_frames=1", "speed=1.02x",
            "frame:12   pts:57600   pts_time:1.2",
            "lavfi.astats.1.Peak_level=-21.074220",
            "lavfi.astats.2.Peak_level=-inf",
            "[dshow @ 0000] real-time buffer [USB Video] too full or near too full",
            "progress=continue",
            "progress=end",
        ];
        foreach (var l in lines) parser.Feed(l);

        progress.Should().HaveCount(2);
        progress[0].Frame.Should().Be(313);
        progress[0].Fps.Should().BeApproximately(25.63, 0.001);
        progress[0].OutTime.Should().Be(TimeSpan.FromSeconds(12.4));
        progress[0].DupFrames.Should().Be(2);
        progress[0].DropFrames.Should().Be(1);
        progress[0].Speed.Should().BeApproximately(1.02, 0.001);
        progress[0].Ended.Should().BeFalse();
        progress[1].Ended.Should().BeTrue();

        levels.Should().ContainSingle().Which.Should().Be(new AudioLevels(-21.07422, AudioLevels.Silence));
        log.Should().ContainSingle().Which.Should().Contain("real-time buffer");
    }

    [Fact]
    public void Mjpeg_reader_splits_frames_across_chunk_boundaries()
    {
        byte[] f1 = [0xFF, 0xD8, 1, 2, 0xFF, 0x00, 3, 0xFF, 0xD9];
        byte[] f2 = [0xFF, 0xD8, 9, 9, 0xFF, 0xD9];
        var stream = new byte[] { 0x00, 0x11 }.Concat(f1).Concat(f2).ToArray();

        var frames = new List<byte[]>();
        var reader = new MjpegFrameReader();
        foreach (var chunk in stream.Chunk(4)) reader.Feed(chunk, frames.Add);

        frames.Should().HaveCount(2);
        frames[0].Should().Equal(f1);
        frames[1].Should().Equal(f2);
    }

    [Fact]
    public async Task Playlist_helpers()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("es-hls").FullName;
        var playlist = Path.Combine(dir, "index.m3u8");
        await File.WriteAllTextAsync(playlist, "#EXTM3U\n#EXTINF:2.0,\nseg_00000.ts\n", ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, "seg_00000.ts"), new byte[100], ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, "seg_00007.ts"), new byte[50], ct);

        await HlsPlaylist.EnsureEndedAsync(playlist, ct);
        await HlsPlaylist.EnsureEndedAsync(playlist, ct); // idempotent
        (await File.ReadAllTextAsync(playlist, ct)).Split(HlsPlaylist.EndTag).Length.Should().Be(2);

        HlsPlaylist.NextSegmentNumber(dir).Should().Be(8);
        HlsPlaylist.TotalSegmentBytes(dir).Should().Be(150);
    }
}

public class FfmpegIntegrityTests
{
    [Fact]
    public void Verifies_pinned_hash()
    {
        var dir = Directory.CreateTempSubdirectory("es-int").FullName;
        var exe = Path.Combine(dir, "ffmpeg.exe");
        File.WriteAllText(exe, "pretend binary");
        FfmpegIntegrity.Verify(exe).Should().Be(IntegrityResult.NoPinnedHash);

        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(exe)));
        File.WriteAllLines(Path.Combine(dir, "SHA256"), ["archive 0000", $"ffmpeg.exe {hash}"]);
        FfmpegIntegrity.Verify(exe).Should().Be(IntegrityResult.Verified);

        File.AppendAllText(exe, "tampered");
        FfmpegIntegrity.Verify(exe).Should().Be(IntegrityResult.Mismatch);
        FfmpegIntegrity.Verify(Path.Combine(dir, "nope.exe")).Should().Be(IntegrityResult.Missing);
    }

    [Fact]
    public void Shipped_pin_file_pins_ffmpeg_exe()
    {
        // D-113: from 0.18.5 to 0.18.8 the committed SHA256 pinned only the archive, so the check said "NoPinnedHash".
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "EventStudio.sln"))) root = root.Parent!;
        var tools = Path.Combine(root.FullName, "tools", "ffmpeg");
        var lines = File.ReadAllLines(Path.Combine(tools, "SHA256"));
        lines.Should().Contain(l => System.Text.RegularExpressions.Regex.IsMatch(l, "^archive [0-9a-f]{64}$"));
        lines.Should().Contain(l => System.Text.RegularExpressions.Regex.IsMatch(l, "^ffmpeg\\.exe [0-9a-f]{64}$"));

        var exe = Path.Combine(tools, "ffmpeg.exe"); // present on Windows CI (get-ffmpeg.ps1), which then checks the real file
        if (File.Exists(exe)) FfmpegIntegrity.Verify(exe).Should().Be(IntegrityResult.Verified);
    }
}
