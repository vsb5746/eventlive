using EventStudio.Media.Phone;

namespace EventStudio.Media.Tests;

/// <summary>FR-PHONE-03/05: header detection and routing of phone chunks to FFmpeg's stdin.</summary>
public class PhoneFeedTests
{
    private static byte[] Box(string type, int payload) =>
        [.. BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(8 + payload)),
         .. System.Text.Encoding.ASCII.GetBytes(type), .. new byte[payload]];

    [Fact]
    public void Mp4_header_ends_before_first_moof()
    {
        byte[] chunk = [.. Box("ftyp", 8), .. Box("moov", 20), .. Box("moof", 4), .. Box("mdat", 10)];
        PhoneStreamHeader.HeaderLength(chunk).Should().Be(16 + 28);
    }

    [Fact]
    public void Mp4_chunk_without_media_is_all_header()
    {
        byte[] chunk = [.. Box("ftyp", 8), .. Box("moov", 20)];
        PhoneStreamHeader.HeaderLength(chunk).Should().Be(chunk.Length);
    }

    [Fact]
    public void Webm_header_ends_before_first_cluster_with_unknown_segment_size()
    {
        byte[] ebml = [0x1A, 0x45, 0xDF, 0xA3, 0x84, 1, 2, 3, 4];
        byte[] segment = [0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        byte[] info = [0x15, 0x49, 0xA9, 0x66, 0x82, 9, 9];
        byte[] tracks = [0x16, 0x54, 0xAE, 0x6B, 0x83, 7, 7, 7];
        byte[] cluster = [0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xE7, 0x81, 0x00];
        byte[] chunk = [.. ebml, .. segment, .. info, .. tracks, .. cluster];
        PhoneStreamHeader.HeaderLength(chunk).Should().Be(ebml.Length + segment.Length + info.Length + tracks.Length);
    }

    [Fact]
    public void Unknown_container_has_no_header() =>
        PhoneStreamHeader.HeaderLength([1, 2, 3, 4, 5, 6, 7, 8, 9]).Should().Be(0);

    private static byte[] Chunk0 => [.. Box("ftyp", 8), .. Box("moov", 4), .. Box("moof", 0), .. Box("mdat", 2)];
    private static readonly byte[] Header = [.. Box("ftyp", 8), .. Box("moov", 4)];
    private static byte[] Fragment(byte tag) => [.. Box("moof", 0), .. Box("mdat", 1)[..^1], tag];

    [Fact]
    public async Task Attached_before_the_phone_starts_gets_the_stream_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed();
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        var gen = await feed.BeginStreamAsync("video/mp4", ct);
        await feed.WriteAsync(gen, Chunk0, ct);
        await feed.WriteAsync(gen, Fragment(7), ct);
        ffmpeg.ToArray().Should().Equal([.. Chunk0, .. Fragment(7)]);
        feed.Status.Connected.Should().BeTrue();
        feed.Status.BytesReceived.Should().Be(Chunk0.Length + Fragment(7).Length);
    }

    [Fact]
    public async Task Ffmpeg_started_mid_stream_asks_the_phone_for_a_new_recording_and_waits_for_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { FreshStreamWait = TimeSpan.FromMinutes(1) };
        var requests = 0;
        feed.FreshStreamRequested += () => requests++;
        var gen1 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);   // camera on before Go Live: no FFmpeg yet
        for (byte i = 1; i <= 8; i++) await feed.WriteAsync(gen1, Fragment(i), ct); // chunk 0 falls out of the queue

        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);                 // Go Live
        requests.Should().Be(1);
        await feed.WriteAsync(gen1, Fragment(9), ct);
        ffmpeg.Length.Should().Be(0, "browsers put a keyframe only at the start of a recording: don't start FFmpeg mid-stream");
        requests.Should().Be(1, "asked once");

        var gen2 = await feed.BeginStreamAsync("video/webm", ct); // the phone page starts a new recording
        ffmpeg.CanWrite.Should().BeTrue("the waiting FFmpeg has no data yet, so it keeps its input");
        await feed.WriteAsync(gen2, Chunk0, ct);
        await feed.WriteAsync(gen2, Fragment(1), ct);
        ffmpeg.ToArray().Should().Equal([.. Chunk0, .. Fragment(1)]);
    }

    [Fact]
    public async Task Without_a_new_recording_ffmpeg_resumes_from_header_and_latest_fragment()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { FreshStreamWait = TimeSpan.Zero };
        var first = new MemoryStream();
        await feed.Attach(first);
        var gen = await feed.BeginStreamAsync("video/mp4", ct);
        await feed.WriteAsync(gen, Chunk0, ct);
        feed.Detach(first); // FFmpeg crashed

        await feed.WriteAsync(gen, Fragment(1), ct); // kept while no FFmpeg runs
        var second = new MemoryStream();
        await feed.Attach(second); // self-healing restarted FFmpeg
        await feed.WriteAsync(gen, Fragment(2), ct);
        second.ToArray().Should().Equal([.. Header, .. Fragment(1), .. Fragment(2)]);
    }

    [Fact]
    public async Task New_phone_connection_ends_the_input_of_an_ffmpeg_that_has_old_data()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed();
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        var gen1 = await feed.BeginStreamAsync("video/mp4", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);

        var gen2 = await feed.BeginStreamAsync("video/webm", ct);
        ffmpeg.CanWrite.Should().BeFalse("a new container needs a fresh FFmpeg (end-of-input → self-healing restart)");
        await feed.WriteAsync(gen1, Fragment(9), ct); // late write from the old connection is ignored
        feed.Status.FeedingPipeline.Should().BeFalse();
        gen2.Should().BeGreaterThan(gen1);
    }

    [Fact]
    public async Task Phone_disconnect_ends_ffmpeg_input_so_the_last_segment_is_flushed()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { SwitchGrace = TimeSpan.Zero };
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        var gen = await feed.BeginStreamAsync("video/mp4", ct);
        await feed.WriteAsync(gen, Chunk0, ct);
        feed.EndStream(gen);
        ffmpeg.CanWrite.Should().BeFalse();
        feed.Status.Connected.Should().BeFalse();
    }

    [Fact]
    public async Task Only_the_latest_chunks_are_kept_while_no_ffmpeg_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { FreshStreamWait = TimeSpan.Zero };
        var gen = await feed.BeginStreamAsync("video/mp4", ct);
        await feed.WriteAsync(gen, Chunk0, ct);
        for (byte i = 1; i <= 10; i++) await feed.WriteAsync(gen, Fragment(i), ct);
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        byte[] expected = [.. Header];
        for (byte i = 10 - PhoneFeed.MaxPending + 1; i <= 10; i++) expected = [.. expected, .. Fragment(i)];
        ffmpeg.ToArray().Should().Equal(expected);
    }

    [Fact]
    public async Task While_live_the_phones_own_video_is_saved_unchanged_one_file_per_recording()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("es-phonerec").FullName;
        var feed = new PhoneFeed();
        feed.StartRecording(dir);
        var gen1 = await feed.BeginStreamAsync("video/webm;codecs=h264,opus", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);
        await feed.WriteAsync(gen1, Fragment(1), ct);
        var first = feed.RecordingFile!;
        Path.GetFileName(first).Should().MatchRegex(@"^master_\d{8}_\d{6}\.phone\.webm$");

        var gen2 = await feed.BeginStreamAsync("video/mp4", ct); // e.g. Front/Back: a new recording, a new file
        await feed.WriteAsync(gen2, Chunk0, ct);
        feed.RecordingFile.Should().NotBe(first).And.EndWith(".phone.mp4");
        feed.StopRecording();

        (await File.ReadAllBytesAsync(first, ct)).Should().Equal([.. Chunk0, .. Fragment(1)], "saved byte for byte, no re-encode");
        Directory.GetFiles(dir).Should().HaveCount(2);
    }

    [Fact]
    public async Task Recording_starts_at_the_beginning_of_a_phone_recording()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("es-phonerec").FullName;
        var feed = new PhoneFeed();
        var requests = 0;
        feed.FreshStreamRequested += () => requests++;
        var gen1 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);
        await feed.WriteAsync(gen1, Fragment(1), ct);

        feed.StartRecording(dir);            // Go Live while the phone is already recording
        requests.Should().Be(1, "the phone is asked for a new recording (keyframe first)");
        await feed.WriteAsync(gen1, Fragment(2), ct);
        Directory.GetFiles(dir).Should().BeEmpty("nothing is saved from the middle of a recording");

        var gen2 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen2, Chunk0, ct);
        feed.StopRecording();
        (await File.ReadAllBytesAsync(Directory.GetFiles(dir).Single(), ct)).Should().Equal(Chunk0);
    }

    [Fact]
    public async Task Go_live_asks_the_phone_for_one_new_recording_not_two()
    {
        // D-049: the encoder (mid-stream) and the master recording both need a fresh recording at Go Live. Two requests
        // made iPhone start two recordings at once, and neither delivered video.
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { FreshStreamWait = TimeSpan.FromMinutes(1) };
        var requests = 0;
        feed.FreshStreamRequested += () => requests++;
        var gen1 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);
        await feed.WriteAsync(gen1, Fragment(1), ct);

        await feed.Attach(new MemoryStream());
        feed.StartRecording(Directory.CreateTempSubdirectory("es-phonerec").FullName);
        requests.Should().Be(1);

        var gen2 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen2, Chunk0, ct);
        await feed.Attach(new MemoryStream());
        await feed.WriteAsync(gen2, Fragment(1), ct);
        await feed.Attach(new MemoryStream()); // FFmpeg restarts mid-recording: a new recording is asked for again
        await feed.WriteAsync(gen2, Fragment(2), ct);
        requests.Should().Be(2);
        feed.StopRecording();
    }

    [Fact]
    public async Task A_new_recording_right_after_the_old_one_ends_is_a_planned_switch()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { SwitchGrace = TimeSpan.FromMilliseconds(300) };
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        var gen1 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);
        feed.EndStream(gen1);                                   // page closes the old connection first…
        ffmpeg.CanWrite.Should().BeTrue("not ended yet: a new recording may follow");
        await feed.BeginStreamAsync("video/webm", ct);          // …and opens the new one
        ffmpeg.CanWrite.Should().BeFalse("the new recording needs a fresh FFmpeg");
        feed.ConsumeSwitch(ffmpeg).Should().BeTrue("planned switch: restart at once, no failure");
        feed.ConsumeSwitch(ffmpeg).Should().BeFalse("reported once");
    }

    [Fact]
    public async Task A_real_disconnect_ends_ffmpeg_input_after_the_grace_period_and_is_not_a_switch()
    {
        var ct = TestContext.Current.CancellationToken;
        var feed = new PhoneFeed { SwitchGrace = TimeSpan.FromMilliseconds(200) };
        var ffmpeg = new MemoryStream();
        await feed.Attach(ffmpeg);
        var gen = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen, Chunk0, ct);
        feed.EndStream(gen);
        for (var i = 0; i < 50 && ffmpeg.CanWrite; i++) await Task.Delay(20, ct);
        ffmpeg.CanWrite.Should().BeFalse();
        feed.ConsumeSwitch(ffmpeg).Should().BeFalse("a real disconnect is handled by self-healing (be right back)");
    }

    [Fact]
    public async Task The_last_chunk_of_a_replaced_recording_is_still_saved()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("es-phonerec").FullName;
        var feed = new PhoneFeed();
        feed.StartRecording(dir);
        var gen1 = await feed.BeginStreamAsync("video/webm", ct);
        await feed.WriteAsync(gen1, Chunk0, ct);
        var first = feed.RecordingFile!;
        var gen2 = await feed.BeginStreamAsync("video/webm", ct); // Front/Back: the new recording starts first…
        await feed.WriteAsync(gen2, Chunk0, ct);
        await feed.WriteAsync(gen1, Fragment(9), ct);             // …then the old recorder flushes its last chunk
        feed.EndStream(gen1);
        feed.StopRecording();
        (await File.ReadAllBytesAsync(first, ct)).Should().Equal([.. Chunk0, .. Fragment(9)]);
    }

    [Fact]
    public async Task Stopping_the_recording_never_waits_for_a_stalled_ffmpeg()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("es-phonerec").FullName;
        var feed = new PhoneFeed();
        var stalled = new StalledStream();
        await feed.Attach(stalled);
        feed.StartRecording(dir);
        var gen = await feed.BeginStreamAsync("video/webm", ct);
        var write = feed.WriteAsync(gen, Chunk0, ct);  // FFmpeg doesn't read: this write hangs, holding the feed
        await stalled.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var stop = Task.Run(feed.StopRecording, ct);   // End pressed on the PC
        (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(2), ct))).Should().BeSameAs(stop, "End must not hang");
        stalled.Release.SetResult();
        await write;
    }

    private sealed class StalledStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
}
