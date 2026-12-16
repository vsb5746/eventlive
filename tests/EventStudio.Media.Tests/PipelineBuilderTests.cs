using EventStudio.Core.Media;
using EventStudio.Media.Pipeline;

namespace EventStudio.Media.Tests;

public class PipelineBuilderTests
{
    private static readonly LiveOutputs Out = new()
    {
        HlsDir = Path.Combine("data", "events", "e1", "live"),
        MasterDir = Path.Combine("data", "events", "e1", "master"),
        StartedAt = new DateTimeOffset(2026, 11, 26, 9, 30, 0, TimeSpan.Zero),
    };

    private static StreamProfile Dshow(Action<SourceSpec>? _ = null) => new()
    {
        Source = new SourceSpec
        {
            Kind = SourceKind.DirectShow,
            VideoDevice = "USB Video",
            AudioDevice = "Microphone (USB Audio)",
            Capability = new VideoCapability(null, "mjpeg", 1920, 1080, 5, 60),
        },
    };

    private static string ValueAfter(IReadOnlyList<string> args, string flag, int occurrence = 0)
    {
        var idx = args.Select((a, i) => (a, i)).Where(x => x.a == flag).Select(x => x.i).ElementAt(occurrence);
        return args[idx + 1];
    }

    private static string Graph(FfmpegCommand c) => ValueAfter(c.Arguments, "-filter_complex");

    [Fact]
    public void Dshow_input_uses_selected_mode_and_both_devices()
    {
        var c = PipelineBuilder.BuildLive(Dshow(), Out);
        var a = c.Arguments;

        ValueAfter(a, "-f").Should().Be("dshow");
        ValueAfter(a, "-video_size").Should().Be("1920x1080");
        ValueAfter(a, "-framerate").Should().Be("25");
        ValueAfter(a, "-vcodec").Should().Be("mjpeg");
        ValueAfter(a, "-i").Should().Be("video=USB Video:audio=Microphone (USB Audio)");
        a.Should().NotContain("anullsrc=channel_layout=stereo:sample_rate=48000");
    }

    [Fact]
    public void Normal_preset_produces_720p_2500k_hls_with_2s_keyframes()
    {
        var c = PipelineBuilder.BuildLive(Dshow(), Out);
        var a = c.Arguments;

        Graph(c).Should().Contain("scale=1280:720");
        ValueAfter(a, "-b:v").Should().Be("2500k");
        ValueAfter(a, "-maxrate").Should().Be("2500k");
        ValueAfter(a, "-bufsize").Should().Be("5000k");
        ValueAfter(a, "-g").Should().Be("50");
        ValueAfter(a, "-force_key_frames").Should().Be("expr:gte(t,n_forced*2)");
        ValueAfter(a, "-b:a").Should().Be("128k");
        ValueAfter(a, "-hls_time").Should().Be("2");
        ValueAfter(a, "-hls_list_size").Should().Be("0");
        ValueAfter(a, "-hls_playlist_type").Should().Be("event");
        ValueAfter(a, "-hls_flags").Should().Be("independent_segments+program_date_time+omit_endlist");
        c.HlsPlaylistPath.Should().Be(Path.Combine(Out.HlsDir!, "index.m3u8"));
        ValueAfter(a, "-hls_segment_filename").Should().EndWith("seg_%05d.ts");
    }

    [Fact]
    public void Master_is_fragmented_mp4_at_8mbps()
    {
        var c = PipelineBuilder.BuildLive(Dshow(), Out);
        c.MasterPath.Should().EndWith("master_20261126_093000.mp4");
        ValueAfter(c.Arguments, "-b:v", 1).Should().Be("8000k");
        ValueAfter(c.Arguments, "-movflags").Should().Be("+frag_keyframe+empty_moov+default_base_moof");
        Graph(c).Should().Contain("split=3[vlive0][vmaster][vprev0]");
    }

    [Fact]
    public void No_master_and_no_preview_removes_those_outputs()
    {
        var p = Dshow() with { RecordMaster = false, EmitPreview = false };
        var c = PipelineBuilder.BuildLive(p, Out);
        c.MasterPath.Should().BeNull();
        c.PreviewOnStdout.Should().BeFalse();
        c.Arguments.Should().NotContain("pipe:1");
        Graph(c).Should().Contain("null[vlive0]").And.NotContain(",split=");
    }

    [Theory]
    [InlineData(EncoderKind.Nvenc, "h264_nvenc")]
    [InlineData(EncoderKind.Qsv, "h264_qsv")]
    [InlineData(EncoderKind.Amf, "h264_amf")]
    [InlineData(EncoderKind.X264, "libx264")]
    public void Uses_requested_encoder_for_live_and_master(EncoderKind enc, string name)
    {
        var c = PipelineBuilder.BuildLive(Dshow() with { Encoder = enc }, Out);
        c.Arguments.Count(a => a == name).Should().Be(2);
    }

    [Fact]
    public void Missing_microphone_feeds_silence()
    {
        var p = Dshow() with { Source = Dshow().Source with { AudioDevice = null } };
        var c = PipelineBuilder.BuildLive(p, Out);
        ValueAfter(c.Arguments, "-i").Should().Be("video=USB Video");
        c.Arguments.Should().Contain("anullsrc=channel_layout=stereo:sample_rate=48000");
        Graph(c).Should().Contain("[1:a]aresample");
    }

    [Fact]
    public void Positive_offset_delays_audio_negative_delays_video()
    {
        Graph(PipelineBuilder.BuildLive(Dshow() with { AudioDelayMs = 200 }, Out)).Should().Contain("adelay=delays=200:all=1");
        var neg = Graph(PipelineBuilder.BuildLive(Dshow() with { AudioDelayMs = -150 }, Out));
        neg.Should().Contain("setpts=PTS+0.15/TB").And.NotContain("adelay");
    }

    [Theory]
    [InlineData(DeinterlaceMode.Auto, "yadif=mode=0:deint=interlaced")]
    [InlineData(DeinterlaceMode.On, "yadif=mode=0:deint=all")]
    public void Deinterlace_modes(DeinterlaceMode mode, string expected) =>
        Graph(PipelineBuilder.BuildLive(Dshow() with { Deinterlace = mode }, Out)).Should().Contain(expected);

    [Fact]
    public void Deinterlace_off_and_rotation_mirror()
    {
        var g = Graph(PipelineBuilder.BuildLive(Dshow() with { Deinterlace = DeinterlaceMode.Off, RotationDegrees = 90, Mirror = true }, Out));
        g.Should().NotContain("yadif").And.Contain("transpose=1,hflip");
    }

    [Fact]
    public void Rtsp_uses_tcp_transport()
    {
        var p = new StreamProfile { Source = new SourceSpec { Kind = SourceKind.Network, Url = "rtsp://cam.local/stream1" } };
        var a = PipelineBuilder.BuildLive(p, Out).Arguments;
        ValueAfter(a, "-rtsp_transport").Should().Be("tcp");
        ValueAfter(a, "-i").Should().Be("rtsp://cam.local/stream1");
    }

    [Fact]
    public void Rejects_unknown_url_schemes()
    {
        var p = new StreamProfile { Source = new SourceSpec { Kind = SourceKind.Network, Url = "file:///etc/passwd" } };
        FluentActions.Invoking(() => PipelineBuilder.BuildLive(p, Out)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Restart_continues_playlist_with_discontinuity()
    {
        var c = PipelineBuilder.BuildLive(Dshow(), Out with { AppendToPlaylist = true });
        ValueAfter(c.Arguments, "-hls_flags").Should().Be("independent_segments+program_date_time+omit_endlist+append_list");
        c.Arguments.Should().NotContain("-start_number", "D-019: it shifts EXT-X-MEDIA-SEQUENCE");
    }

    [Theory]
    [InlineData(600, 0)]
    [InlineData(0, 45)]
    public void Validates_ranges(int delay, int rotation) =>
        FluentActions.Invoking(() => PipelineBuilder.BuildLive(Dshow() with { AudioDelayMs = delay, RotationDegrees = rotation }, Out))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    public void Arguments_never_contain_shell_quoting()
    {
        // ProcessStartInfo.ArgumentList does the quoting; literal quotes would reach FFmpeg verbatim.
        PipelineBuilder.BuildLive(Dshow(), Out).Arguments.Should().NotContain(a => a.StartsWith('"'));
    }

    private const string PhoneUrl = "srt://127.0.0.1:18890?streamid=read:phone&latency=50000";

    [Theory]
    [InlineData(true, "[0:a]")]
    [InlineData(false, "[1:a]")]
    public void Phone_source_reads_the_local_webrtc_relay_and_adds_silence_only_without_a_microphone(bool hasAudio, string audioLabel)
    {
        var p = Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = hasAudio } };
        var c = PipelineBuilder.BuildLive(p, Out);
        c.Arguments.Should().ContainInOrder("-analyzeduration", "3000000", "-i", PhoneUrl); // D-050, D-110: SRT, 3-s probe
        c.Arguments.Should().NotContain("-rtsp_transport");
        c.Arguments.Should().NotContain("-re").And.NotContain("pipe:0");
        c.Arguments.Count(a => a == "anullsrc=channel_layout=stereo:sample_rate=48000").Should().Be(hasAudio ? 0 : 1);
        Graph(c).Should().Contain(audioLabel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("rtsp://192.168.1.5:8554/phone")]
    public void Phone_source_only_reads_the_relay_on_this_pc(string? url) =>
        FluentActions.Invoking(() => PipelineBuilder.BuildLive(Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = url } }, Out))
            .Should().Throw<ArgumentException>();

    [Fact]
    public void Phone_master_is_a_copy_of_the_phones_video_not_a_second_encode()
    {
        var c = PipelineBuilder.BuildLive(Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = true } }, Out);
        c.MasterPath.Should().NotBeNull();
        c.Arguments.Should().ContainInOrder("-map", "0:v", "-map", "0:a", "-c", "copy", "-f", "mp4");
        c.Arguments.Count(a => a == "-c:v").Should().Be(2, "live H.264 + preview MJPEG only (D-047/D-050)");
        Graph(c).Should().NotContain("vmaster").And.Contain("asplit=2[alive][ameter]");
    }

    [Fact]
    public void Phone_pass_through_copies_the_video_converts_only_the_audio()
    {
        // D-061: no video re-encode for guests; audio → AAC; a small preview decode; the master is the same copy.
        var p = Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = true, PassThrough = true }, AudioDelayMs = 120 };
        var c = PipelineBuilder.BuildLive(p, Out);
        c.Arguments.Should().ContainInOrder("-analyzeduration", "3000000", "-i", PhoneUrl);
        c.Arguments.Should().ContainInOrder("-map", "0:v", "-c:v", "copy", "-map", "[alive]", "-c:a", "aac");
        c.Arguments.Should().NotContain("libx264").And.NotContain("-force_key_frames").And.NotContain("-fps_mode");
        c.Arguments.Count(a => a == "-c:v").Should().Be(2, "copy for guests + MJPEG preview");
        Graph(c).Should().Contain("[0:v]fps=10,scale=640:-2,format=yuvj420p[vprev]").And.Contain("adelay=delays=120:all=1")
            .And.NotContain("yadif").And.NotContain("pad=");
        c.MasterPath.Should().NotBeNull();
        c.Arguments.Should().ContainInOrder("-c", "copy", "-f", "mp4");
        c.Arguments.Should().ContainInOrder("-f", "hls", "-hls_time", "2");
    }

    [Fact]
    public void Pass_through_with_lower_copies_makes_them_from_one_decode_with_the_phones_keyframes()
    {
        // D-097: 1080p phone → 720p and 480p copies for guests, each in its own folder, keyframes where the phone's are.
        var p = Dshow() with
        {
            Preset = QualityPreset.Strong,
            Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = true, PassThrough = true, GuestRenditions = true },
        };
        var c = PipelineBuilder.BuildLive(p, Out);
        c.LowerCopies.Select(r => r.Name).Should().Equal("720p", "480p");
        Graph(c).Should().Contain("[0:v]split=2[vr0][vprev0]")
            .And.Contain("[vr0]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p,split=2[vr0out][vr0next]")
            .And.Contain("[vr0next]scale=854:480:", "480p is scaled from the 720p frame, not from the phone's picture again")
            .And.Contain("format=yuv420p[vr1out]")
            .And.Contain("[vprev0]fps=10,scale=640:-2")
            .And.Contain("asplit=4[alive][ameter][ar0][ar1]");
        c.Arguments.Should().ContainInOrder("-map", "0:v", "-c:v", "copy", "-map", "[alive]");
        c.Arguments.Should().ContainInOrder("-map", "[vr0out]", "-c:v", "libx264", "-preset", "veryfast", "-sc_threshold", "0",
            "-b:v", "2500k", "-maxrate", "2500k", "-bufsize", "5000k", "-g", "600", "-force_key_frames", "source", "-map", "[ar0]", "-c:a", "aac", "-b:a", "128k");
        c.Arguments.Should().ContainInOrder("-map", "[vr1out]", "-c:v", "libx264").And.ContainInOrder("-b:v", "1200k");
        // The phone's own timing, like the copied top quality: said explicitly (D-110), never a fixed rate.
        c.Arguments.Should().ContainInOrder("-fps_mode", "vfr").And.NotContain("cfr");
        c.Arguments.Should().Contain(Path.Combine(Out.HlsDir!, "720p", "seg_%05d.ts")).And.Contain(Path.Combine(Out.HlsDir!, "720p", "index.m3u8"))
            .And.Contain(Path.Combine(Out.HlsDir!, "480p", "index.m3u8")).And.Contain(Path.Combine(Out.HlsDir!, "index.m3u8"));
        c.Arguments.Count(a => a == "-f" ).Should().Be(5, "3 HLS outputs, the recording and the preview");
        c.Arguments.Should().ContainInOrder("-c", "copy", "-f", "mp4");

        // Without the option, or at 480p (nothing smaller), the command is the plain pass-through.
        var off = PipelineBuilder.BuildLive(p with { Source = p.Source with { GuestRenditions = false } }, Out);
        off.LowerCopies.Should().BeEmpty();
        off.Arguments.Should().NotContain("libx264");
        Graph(off).Should().StartWith("[0:v]fps=10");
        PipelineBuilder.BuildLive(p with { Preset = QualityPreset.Weak }, Out).LowerCopies.Should().BeEmpty();
        // Without the preview, the one copy reads the input directly.
        var one = PipelineBuilder.BuildLive(p with { Preset = QualityPreset.Normal, EmitPreview = false }, Out);
        Graph(one).Should().StartWith("[0:v]scale=854:480:").And.NotContain("[0:v]split");
    }

    [Fact]
    public void Starting_with_copies_writes_the_master_and_their_folders_and_without_removes_an_old_master()
    {
        var live = Directory.CreateTempSubdirectory("es-master").FullName;
        var outputs = Out with { HlsDir = live };
        var p = Dshow() with
        {
            Preset = QualityPreset.Strong,
            Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = true, PassThrough = true, GuestRenditions = true },
        };
        LivePipelineRunner.WriteGuestMaster(live, p, PipelineBuilder.BuildLive(p, outputs));
        GuestRenditions.Uris(File.ReadAllText(Path.Combine(live, "master.m3u8"))).Should().Equal("720p/index.m3u8", "index.m3u8", "480p/index.m3u8");
        Directory.Exists(Path.Combine(live, "720p")).Should().BeTrue("FFmpeg doesn't create the folders");
        Directory.Exists(Path.Combine(live, "480p")).Should().BeTrue();

        var off = p with { Source = p.Source with { GuestRenditions = false } };
        LivePipelineRunner.WriteGuestMaster(live, off, PipelineBuilder.BuildLive(off, outputs));
        File.Exists(Path.Combine(live, "master.m3u8")).Should().BeFalse("guests aren't sent to copies that no longer grow");
        Directory.Delete(live, true);
    }

    [Theory]
    [InlineData(EncoderKind.Nvenc, "-forced-idr")]
    [InlineData(EncoderKind.Qsv, "h264_qsv")]
    [InlineData(EncoderKind.Amf, "h264_amf")]
    public void Lower_copies_use_the_PCs_encoder(EncoderKind encoder, string expected) =>
        PipelineBuilder.RenditionEncoderArgs(encoder, 1200).Should().Contain(expected).And.ContainInOrder("-force_key_frames", "source").And.ContainInOrder("-fps_mode", "vfr") // D-110
            .And.NotContain("-level:v", "the hardware encoders weren't measured with a fixed level (D-112)");

    [Fact]
    public void Lower_copies_with_x264_state_a_fixed_level() =>
        PipelineBuilder.RenditionEncoderArgs(EncoderKind.X264, 1200).Should().ContainInOrder("-level:v", "4.0"); // D-112

    [Fact]
    public void Phone_without_pass_through_is_re_encoded_exactly_as_before()
    {
        var reencode = PipelineBuilder.BuildLive(Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl, NetworkHasAudio = true } }, Out);
        reencode.Arguments.Should().Contain("libx264");
        Graph(reencode).Should().Contain("pad=1280:720");
        // Other sources ignore the flag.
        var cam = PipelineBuilder.BuildLive(Dshow() with { Source = Dshow().Source with { PassThrough = true } }, Out);
        cam.Arguments.Should().Contain("libx264").And.NotContain("copy");
    }

    [Fact]
    public void Phone_preview_is_a_small_picture_from_the_relay_on_this_pc()
    {
        var c = PipelineBuilder.BuildPhonePreview(PhoneUrl);
        c.PreviewOnStdout.Should().BeTrue();
        c.MasterPath.Should().BeNull();
        c.HlsPlaylistPath.Should().BeNull();
        c.Arguments.Should().ContainInOrder("-analyzeduration", "3000000", "-i", PhoneUrl, "-an", "-vf", "fps=5,scale=640:-2,format=yuvj420p", "-c:v", "mjpeg");
        FluentActions.Invoking(() => PipelineBuilder.BuildPhonePreview("srt://10.0.0.5:18890?streamid=read:phone")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Phone_without_microphone_records_video_only() =>
        PipelineBuilder.BuildLive(Dshow() with { Source = new SourceSpec { Kind = SourceKind.Phone, Url = PhoneUrl } }, Out)
            .Arguments.Should().ContainInOrder("-map", "0:v", "-c", "copy").And.NotContain("1:a");

    [Fact]
    public void Phone_recordings_are_repackaged_without_re_encoding()
    {
        PipelineBuilder.BuildRemuxPhoneMaster("a.phone.webm", "a.phone.mp4").Arguments
            .Should().ContainInOrder("-c", "copy", "-movflags", "+faststart", "a.phone.mp4");
        PipelineBuilder.BuildRemuxPhoneMaster("a.phone.webm", "a.finalising.webm").Arguments
            .Should().ContainInOrder("-c", "copy", "a.finalising.webm").And.NotContain("-movflags");
    }

    [Theory]
    [InlineData(SourceKind.Network, true)]
    [InlineData(SourceKind.DirectShow, false)]
    public void Master_keeps_a_fixed_frame_for_sources_that_can_change_size(SourceKind kind, bool fitted)
    {
        var p = Dshow() with
        {
            Source = new SourceSpec { Kind = kind, VideoDevice = "cam", Url = "rtsp://x/y" },
            CaptureWidth = 1280, CaptureHeight = 720,
        };
        var graph = Graph(PipelineBuilder.BuildLive(p, Out));
        graph.Contains("[vmaster0]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1[vmaster]")
            .Should().Be(fitted, "a rotated phone must not be stretched in the recording");
    }
}
