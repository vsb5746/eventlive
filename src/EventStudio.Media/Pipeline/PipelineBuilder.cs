using System.Globalization;
using EventStudio.Core.Media;

namespace EventStudio.Media.Pipeline;

/// <summary>
/// Builds FFmpeg argument lists from a <see cref="StreamProfile"/> (§9.3). Pure function → unit-tested.
/// One FFmpeg process opens the device and produces every output (§9.2 single-process rule).
/// Argument choices were validated against FFmpeg 6.1 (Linux, libx264) — hardware encoder flags must be
/// re-validated on Windows with the shipped build (see docs/DECISIONS.md D-006).
/// </summary>
public static class PipelineBuilder
{
    public const string PlaylistName = "index.m3u8";
    public const string SegmentPattern = "seg_%05d.ts";

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string I(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static FfmpegCommand BuildLive(StreamProfile profile, LiveOutputs outputs)
    {
        Validate(profile);
        if (outputs.HlsDir is null) throw new ArgumentException("HlsDir is required for a live pipeline.", nameof(outputs));
        if (profile.Source.Kind == SourceKind.Phone && profile.Source.PassThrough) return BuildPhonePassThrough(profile, outputs);

        var preset = QualityPresets.Get(profile.Preset);
        var recordMaster = profile.RecordMaster && outputs.MasterDir is not null;
        // Phone: the master is the phone's own video, copied without re-encoding — best quality, no second encode,
        // keeps the phone's orientation changes (D-047, D-050).
        var copyMaster = recordMaster && profile.Source.Kind == SourceKind.Phone;
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning",
            "-stats_period", "1", "-progress", "pipe:2",
        };

        var (videoIn, audioIn) = AddInputs(args, profile);

        // ---- filter graph -------------------------------------------------------------
        var videoBranches = new List<string> { "vlive0" };
        // Network cameras can change picture size mid-stream: the master then gets a fixed frame with the picture fitted
        // inside — FFmpeg would otherwise stretch new frames to the first size (D-045).
        var fitMaster = recordMaster && profile.Source.Kind == SourceKind.Network;
        if (recordMaster && !copyMaster) videoBranches.Add(fitMaster ? "vmaster0" : "vmaster");
        if (profile.EmitPreview) videoBranches.Add("vprev0");

        var vchain = new List<string>();
        switch (profile.Deinterlace)
        {
            case DeinterlaceMode.Auto: vchain.Add("yadif=mode=0:deint=interlaced"); break;
            case DeinterlaceMode.On: vchain.Add("yadif=mode=0:deint=all"); break;
        }
        switch (profile.RotationDegrees)
        {
            case 90: vchain.Add("transpose=1"); break;
            case 180: vchain.Add("hflip,vflip"); break;
            case 270: vchain.Add("transpose=2"); break;
        }
        if (profile.Mirror) vchain.Add("hflip");
        if (profile.AudioDelayMs < 0)
        {
            vchain.Add($"setpts=PTS+{I(-profile.AudioDelayMs / 1000.0)}/TB");
        }
        vchain.Add("format=yuv420p");
        vchain.Add(videoBranches.Count == 1
            ? $"null[{videoBranches[0]}]"
            : $"split={videoBranches.Count}{string.Concat(videoBranches.Select(b => $"[{b}]"))}");

        var graph = new List<string>
        {
            $"[{videoIn}]{string.Join(',', vchain)}",
            $"[vlive0]scale={I(preset.Width)}:{I(preset.Height)}:force_original_aspect_ratio=decrease," +
            $"pad={I(preset.Width)}:{I(preset.Height)}:(ow-iw)/2:(oh-ih)/2,setsar=1[vlive]",
        };
        if (fitMaster)
        {
            graph.Add($"[vmaster0]scale={I(profile.CaptureWidth)}:{I(profile.CaptureHeight)}:force_original_aspect_ratio=decrease," +
                      $"pad={I(profile.CaptureWidth)}:{I(profile.CaptureHeight)}:(ow-iw)/2:(oh-ih)/2,setsar=1[vmaster]");
        }
        if (profile.EmitPreview)
        {
            // yuvj420p: the MJPEG encoder wants full-range input.
            graph.Add($"[vprev0]scale={I(profile.PreviewWidth)}:-2,fps={I(profile.PreviewFps)},format=yuvj420p[vprev]");
        }

        var audioBranches = new List<string> { "alive" };
        if (recordMaster && !copyMaster) audioBranches.Add("amaster");
        audioBranches.Add("ameter");
        var achain = new List<string>
        {
            "aresample=async=1", // keeps A/V locked over long events (AT-M3 drift ≤100 ms)
            "aformat=sample_rates=48000:channel_layouts=stereo",
        };
        if (profile.AudioDelayMs > 0) achain.Add($"adelay=delays={I(profile.AudioDelayMs)}:all=1");
        achain.Add($"asplit={audioBranches.Count}{string.Concat(audioBranches.Select(b => $"[{b}]"))}");
        graph.Add($"[{audioIn}]{string.Join(',', achain)}");

        // FR-SRC-08 audio meters: 100 ms windows, per-channel peak printed to stderr.
        graph.Add("[ameter]asetnsamples=n=4800,astats=metadata=1:reset=1:measure_perchannel=Peak_level:measure_overall=none," +
                  "ametadata=mode=print:file='pipe\\:2',anullsink");

        args.Add("-filter_complex");
        args.Add(string.Join(';', graph));

        // ---- output 1: live HLS ---------------------------------------------------------
        args.AddRange(["-map", "[vlive]", "-map", "[alive]"]);
        AddVideoEncoder(args, profile.Encoder, preset.VideoKbps, profile.Fps, live: true);
        args.AddRange(["-c:a", "aac", "-b:a", $"{I(preset.AudioKbps)}k", "-ar", "48000", "-ac", "2"]);
        AddHls(args, profile, outputs);

        // ---- output 2: master MP4 (fragmented → survives crash/power loss) -------------
        string? masterPath = null;
        if (copyMaster)
        {
            masterPath = Path.Combine(outputs.MasterDir!, MasterFileName(outputs.StartedAt));
            args.AddRange(["-map", videoIn]);
            if (audioIn == "0:a") args.AddRange(["-map", audioIn]); // generated silence isn't copied into a recording
            args.AddRange(["-c", "copy"]);
            args.AddRange(["-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", masterPath]);
        }
        else if (recordMaster)
        {
            masterPath = Path.Combine(outputs.MasterDir!, MasterFileName(outputs.StartedAt));
            args.AddRange(["-map", "[vmaster]", "-map", "[amaster]"]);
            AddVideoEncoder(args, profile.Encoder, profile.MasterVideoKbps, profile.Fps, live: false);
            args.AddRange(["-c:a", "aac", "-b:a", $"{I(profile.MasterAudioKbps)}k", "-ar", "48000", "-ac", "2"]);
            args.AddRange(["-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", masterPath]);
        }

        // ---- output 3: preview frames on stdout ----------------------------------------
        if (profile.EmitPreview)
        {
            args.AddRange(["-map", "[vprev]", "-c:v", "mjpeg", "-q:v", "6", "-f", "mjpeg", "pipe:1"]);
        }

        return new FfmpegCommand(args, Path.Combine(outputs.HlsDir, PlaylistName), masterPath, profile.EmitPreview);
    }

    /// <summary>
    /// Phone pass-through (D-061): the phone's H.264 is copied into the guest stream — no decode/re-encode for guests
    /// (the heavy part: ~1–1.5 cores at 720p on a PC without a graphics chip). Segments start at the phone's keyframes,
    /// which the relay requests every 2 s. Audio is still converted (Opus → AAC, which players need) and metered; the
    /// Studio preview decodes a small low-rate picture. The master is the same copy as with re-encoding. Not possible
    /// here: delaying the picture (negative sound/picture sync) — the audio delay (positive) still works.
    /// </summary>
    private static FfmpegCommand BuildPhonePassThrough(StreamProfile profile, LiveOutputs outputs)
    {
        var preset = QualityPresets.Get(profile.Preset);
        var recordMaster = profile.RecordMaster && outputs.MasterDir is not null;
        var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-stats_period", "1", "-progress", "pipe:2" };
        var (videoIn, audioIn) = AddInputs(args, profile);

        // D-097: lower copies for guests with slow internet, each in a fixed 16:9 frame (the phone may turn; an encoder
        // can't change its picture size mid-stream), from ONE decode of the phone's video.
        var renditions = profile.Source.GuestRenditions ? GuestRenditions.Below(profile.Preset) : [];
        // Review of 0.18.4: each smaller copy is scaled from the one above it (480p from 720p, already 16:9), not from the
        // phone's full picture again: less scaling work, the same framing.
        var graph = new List<string>();
        var decoded = new List<string>();
        if (renditions.Count > 0) decoded.Add("vr0");
        if (profile.EmitPreview) decoded.Add("vprev0");
        if (decoded.Count > 1) graph.Add($"[{videoIn}]split={decoded.Count}{string.Concat(decoded.Select(b => $"[{b}]"))}");
        string From(string branch) => decoded.Count > 1 ? branch : videoIn; // one user: straight from the input
        for (var k = 0; k < renditions.Count; k++)
        {
            var r = renditions[k];
            var source = k == 0 ? From("vr0") : $"vr{k - 1}next";
            var next = k + 1 < renditions.Count ? $",split=2[vr{k}out][vr{k}next]" : $"[vr{k}out]";
            graph.Add($"[{source}]scale={I(r.Width)}:{I(r.Height)}:force_original_aspect_ratio=decrease," +
                      $"pad={I(r.Width)}:{I(r.Height)}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p{next}");
        }
        if (profile.EmitPreview)
        {
            graph.Add($"[{From("vprev0")}]fps={I(profile.PreviewFps)},scale={I(profile.PreviewWidth)}:-2,format=yuvj420p[vprev]");
        }
        var achain = new List<string> { "aresample=async=1", "aformat=sample_rates=48000:channel_layouts=stereo" };
        if (profile.AudioDelayMs > 0) achain.Add($"adelay=delays={I(profile.AudioDelayMs)}:all=1");
        var audioOut = new List<string> { "alive", "ameter" };
        audioOut.AddRange(renditions.Select((_, k) => $"ar{k}"));
        achain.Add($"asplit={audioOut.Count}{string.Concat(audioOut.Select(b => $"[{b}]"))}");
        graph.Add($"[{audioIn}]{string.Join(',', achain)}");
        graph.Add("[ameter]asetnsamples=n=4800,astats=metadata=1:reset=1:measure_perchannel=Peak_level:measure_overall=none," +
                  "ametadata=mode=print:file='pipe\\:2',anullsink");
        args.Add("-filter_complex");
        args.Add(string.Join(';', graph));

        // ---- output 1: live HLS, the phone's video as is -------------------------------
        args.AddRange(["-map", videoIn, "-c:v", "copy", "-map", "[alive]"]);
        args.AddRange(["-c:a", "aac", "-b:a", $"{I(preset.AudioKbps)}k", "-ar", "48000", "-ac", "2"]);
        AddHls(args, profile, outputs);

        // ---- outputs 1b: the lower copies for guests (D-097), each in its own folder -----
        for (var k = 0; k < renditions.Count; k++)
        {
            var r = renditions[k];
            args.AddRange(["-map", $"[vr{k}out]"]);
            args.AddRange(RenditionEncoderArgs(profile.Encoder, r.VideoKbps));
            args.AddRange(["-map", $"[ar{k}]", "-c:a", "aac", "-b:a", $"{I(r.AudioKbps)}k", "-ar", "48000", "-ac", "2"]);
            AddHls(args, profile, outputs, Path.Combine(outputs.HlsDir!, r.Name));
        }

        // ---- output 2: master (copy, as with re-encoding) ------------------------------
        string? masterPath = null;
        if (recordMaster)
        {
            masterPath = Path.Combine(outputs.MasterDir!, MasterFileName(outputs.StartedAt));
            args.AddRange(["-map", videoIn]);
            if (audioIn == "0:a") args.AddRange(["-map", audioIn]);
            args.AddRange(["-c", "copy", "-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", masterPath]);
        }

        // ---- output 3: preview frames on stdout ----------------------------------------
        if (profile.EmitPreview) args.AddRange(["-map", "[vprev]", "-c:v", "mjpeg", "-q:v", "6", "-f", "mjpeg", "pipe:1"]);

        return new FfmpegCommand(args, Path.Combine(outputs.HlsDir!, PlaylistName), masterPath, profile.EmitPreview, renditions);
    }

    /// <summary>
    /// Repackages a phone recording saved by versions 0.7.x (D-047) without re-encoding: to MP4 (+faststart) when the
    /// codecs allow it (H.264 + Opus/AAC); a WebM target (VP8 phones) just gets a seekable index (cues + duration).
    /// </summary>
    public static FfmpegCommand BuildRemuxPhoneMaster(string source, string target) => new(
        target.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            ? ["-hide_banner", "-loglevel", "warning", "-y", "-i", source, "-map", "0", "-c", "copy", "-movflags", "+faststart", target]
            : ["-hide_banner", "-loglevel", "warning", "-y", "-i", source, "-map", "0", "-c", "copy", target],
        null, target, false);

    private static bool IsRelayUrl(string url) => url.StartsWith("srt://127.0.0.1:", StringComparison.Ordinal);

    /// <summary>
    /// D-110: reading the phone from the local relay. Over SRT the stream is MPEG-TS, which FFmpeg probes for 5 s by
    /// default before its first frame; 3 s still covers one 2-s keyframe interval (a 1-s probe missed the picture size 7
    /// times in 10, 2.5 s never did in 10), so the first frame comes ~3 s after start (RTSP: 1.4–2.8 s, measured).
    /// </summary>
    private static string[] RelayInput(string url) => ["-analyzeduration", "3000000", "-i", url];

    /// <summary>
    /// Studio preview of the phone before going live (FR-PHONE-04, D-051): a small, low-rate MJPEG picture on stdout,
    /// read from the local WebRTC relay. No audio, no files; stopped at Go Live (the live pipeline previews then).
    /// </summary>
    public static FfmpegCommand BuildPhonePreview(string relayUrl, int width = 640, int fps = 5)
    {
        if (!IsRelayUrl(relayUrl)) throw new ArgumentException("The phone preview reads the relay on this PC only.");
        return new FfmpegCommand(
            ["-hide_banner", "-loglevel", "warning", .. RelayInput(relayUrl), "-an",
             "-vf", $"fps={I(fps)},scale={I(width)}:-2,format=yuvj420p", "-c:v", "mjpeg", "-q:v", "6", "-f", "mjpeg", "pipe:1"],
            null, null, PreviewOnStdout: true);
    }

    /// <summary>One master file per pipeline start; names sort in time order (finalising joins them in that order).</summary>
    public static string MasterFileName(DateTimeOffset startedAt) =>
        $"master_{startedAt.UtcDateTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.mp4";

    /// <summary>Command that finalises a fragmented master into a normal MP4 (FR-REC-02).</summary>
    public static FfmpegCommand BuildFinaliseMaster(string fragmentedPath, string finalPath) => new(
        ["-hide_banner", "-loglevel", "warning", "-y", "-i", fragmentedPath, "-map", "0", "-c", "copy", "-movflags", "+faststart", finalPath],
        null, finalPath, false);

    private static void Validate(StreamProfile p)
    {
        if (p.AudioDelayMs is < -500 or > 500) throw new ArgumentOutOfRangeException(nameof(p), "AudioDelayMs must be within ±500 ms (FR-SRC-06).");
        if (p.RotationDegrees is not (0 or 90 or 180 or 270)) throw new ArgumentOutOfRangeException(nameof(p), "Rotation must be 0/90/180/270.");
        if (p.Fps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(p), "Fps must be 1–60.");
        if (p.SegmentSeconds is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(p), "SegmentSeconds must be 1–10.");
    }

    /// <returns>Filter-graph labels of the video and audio inputs.</returns>
    private static (string Video, string Audio) AddInputs(List<string> args, StreamProfile profile)
    {
        var src = profile.Source;
        switch (src.Kind)
        {
            case SourceKind.DirectShow:
            {
                if (string.IsNullOrWhiteSpace(src.VideoDevice)) throw new ArgumentException("A video device is required.");
                args.AddRange(["-f", "dshow", "-rtbufsize", "512M"]);
                if (src.Capability is { } cap)
                {
                    args.AddRange(["-video_size", $"{I(cap.Width)}x{I(cap.Height)}"]);
                    args.AddRange(["-framerate", I(Math.Clamp(profile.Fps, cap.MinFps, cap.MaxFps))]);
                    if (cap.PixelFormat is not null) args.AddRange(["-pixel_format", cap.PixelFormat]);
                    else if (cap.Codec is not null) args.AddRange(["-vcodec", cap.Codec]);
                }
                var spec = $"video={src.VideoDevice}";
                if (!string.IsNullOrWhiteSpace(src.AudioDevice)) spec += $":audio={src.AudioDevice}";
                args.AddRange(["-i", spec]);
                if (!string.IsNullOrWhiteSpace(src.AudioDevice)) return ("0:v", "0:a");
                AddSilence(args);
                return ("0:v", "1:a");
            }
            case SourceKind.Network:
            {
                if (string.IsNullOrWhiteSpace(src.Url)) throw new ArgumentException("A camera URL is required.");
                var url = src.Url.Trim();
                if (url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase))
                {
                    args.AddRange(["-rtsp_transport", "tcp"]); // FR-SRC-05 default
                }
                else if (!url.StartsWith("srt://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("Camera URL must start with rtsp://, srt:// or rtmp://.");
                }
                args.AddRange(["-i", url]);
                if (src.NetworkHasAudio) return ("0:v", "0:a");
                AddSilence(args);
                return ("0:v", "1:a");
            }
            case SourceKind.Phone:
            {
                // FR-PHONE-03 / D-050: the phone publishes over WebRTC to the bundled MediaMTX; FFmpeg reads it locally
                // (H.264 + Opus) over SRT since D-110. MediaMTX asks the phone for a keyframe every 2 s, so FFmpeg can
                // join at any time.
                if (string.IsNullOrWhiteSpace(src.Url) || !IsRelayUrl(src.Url))
                    throw new ArgumentException("The phone camera relay address is missing.");
                args.AddRange(RelayInput(src.Url));
                if (src.NetworkHasAudio) return ("0:v", "0:a");
                AddSilence(args);
                return ("0:v", "1:a");
            }
            case SourceKind.TestPattern:
                args.AddRange(["-re", "-f", "lavfi", "-i", $"testsrc2=size={I(profile.CaptureWidth)}x{I(profile.CaptureHeight)}:rate={I(profile.Fps)}"]);
                args.AddRange(["-re", "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000"]);
                return ("0:v", "1:a");
            default:
                throw new ArgumentOutOfRangeException(nameof(profile));
        }
    }

    /// <summary>HLS needs an audio track; when the source has none, feed silence.</summary>
    private static void AddSilence(List<string> args) =>
        args.AddRange(["-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000"]);

    private static void AddVideoEncoder(List<string> args, EncoderKind encoder, int kbps, int fps, bool live) =>
        args.AddRange(VideoEncoderArgs(encoder, kbps, fps, live));

    /// <summary>Encoder-specific video arguments (FR-LIVE-04). Public so tests can check them against a real FFmpeg.</summary>
    public static IReadOnlyList<string> VideoEncoderArgs(EncoderKind encoder, int kbps, int fps, bool live)
    {
        var args = EncoderArgs(encoder, kbps, live);
        // Keyframe every 2 s regardless of encoder so HLS segments cut cleanly.
        args.AddRange(["-g", I(fps * 2), "-force_key_frames", "expr:gte(t,n_forced*2)"]);
        args.AddRange(["-fps_mode", "cfr", "-r", I(fps)]);
        return args;
    }

    /// <summary>
    /// A lower copy of the phone's video for guests (D-097). Keyframes exactly where the phone's are ("source"), and no
    /// others: every quality's chunks then start at the same moments, so a player can switch between them at any chunk.
    /// The phone's timing is kept (no fixed frame rate), as in the copied top quality. D-110: said explicitly
    /// (<c>-fps_mode vfr</c>): left to FFmpeg, the HLS output gets a fixed rate guessed from the input, and from the relay's
    /// MPEG-TS that guess is 90000 fps, so FFmpeg made duplicate frames without end.
    /// </summary>
    public static IReadOnlyList<string> RenditionEncoderArgs(EncoderKind encoder, int kbps)
    {
        var args = EncoderArgs(encoder, kbps, live: true);
        args.AddRange(["-g", "600", "-force_key_frames", "source", "-fps_mode", "vfr"]);
        // D-112: x264 picks the H.264 level from the frame rate, and after a restart FFmpeg guesses 90000 fps from the
        // SRT/MPEG-TS input, so the copies declared level 6.2 (some players refuse that). 4.0 covers 720p60 and below.
        if (encoder == EncoderKind.X264) args.AddRange(["-level:v", "4.0"]);
        return args;
    }

    private static List<string> EncoderArgs(EncoderKind encoder, int kbps, bool live)
    {
        var args = new List<string> { "-c:v", encoder.FfmpegName() };
        switch (encoder)
        {
            case EncoderKind.Nvenc:
                args.AddRange(["-preset", live ? "p4" : "p5", "-rc", live ? "cbr" : "vbr", "-forced-idr", "1"]);
                break;
            case EncoderKind.Qsv:
                args.AddRange(["-preset", live ? "medium" : "slow"]);
                break;
            case EncoderKind.Amf:
                args.AddRange(["-quality", live ? "balanced" : "quality", "-rc", live ? "cbr" : "vbr_peak"]);
                break;
            case EncoderKind.X264:
                // Master too uses veryfast: measured -27% CPU vs "faster" at 8 Mbps with no visible difference
                // (PSNR 48.6 vs 49.6 dB, both visually lossless) — the second encode was 60-70% of all CPU (D-047).
                args.AddRange(["-preset", "veryfast", "-sc_threshold", "0"]);
                break;
        }
        args.AddRange(["-profile:v", "high", "-pix_fmt", "yuv420p"]);
        args.AddRange(["-b:v", $"{I(kbps)}k", "-maxrate", $"{I(kbps)}k", "-bufsize", $"{I(kbps * 2)}k"]);
        return args;
    }

    private static void AddHls(List<string> args, StreamProfile profile, LiveOutputs outputs, string? dir = null)
    {
        dir ??= outputs.HlsDir!;
        // omit_endlist: only an explicit End marks the playlist finished (HlsPlaylist.EnsureEndedAsync), so stopping
        // FFmpeg for any other reason (app closed, crash, restart) never turns a live event into a "replay" for guests.
        var flags = "independent_segments+program_date_time+omit_endlist";
        if (outputs.AppendToPlaylist) flags += "+append_list";

        args.AddRange(["-f", "hls", "-hls_time", I(profile.SegmentSeconds), "-hls_list_size", "0",
            "-hls_playlist_type", "event", "-hls_flags", flags]);
        args.AddRange(["-hls_segment_filename", Path.Combine(dir, SegmentPattern), Path.Combine(dir, PlaylistName)]);
    }
}
