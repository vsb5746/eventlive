using System.Globalization;
using System.Text;

namespace EventStudio.Media.Phone;

/// <summary>Ports of the bundled MediaMTX (D-050). Only the media port is reachable from outside the PC.</summary>
public sealed record MediaMtxOptions
{
    /// <summary>WebRTC media (ICE), UDP and TCP. The one port to forward on the router for phones on mobile data.</summary>
    public int MediaPort { get; init; } = 8189;
    /// <summary>Local only: RTSP, for test publishers and diagnostics (FFmpeg no longer reads here, D-110).</summary>
    public int RtspPort { get; init; } = 18554;
    /// <summary>
    /// Local only (UDP on 127.0.0.1): FFmpeg reads the phone's stream here, over SRT as MPEG-TS. D-110: MPEG-TS carries
    /// sound and picture on one clock from the first packet; over RTSP FFmpeg re-timed both streams at MediaMTX's first
    /// timing report (~10 s in, and again later), which jumped them by up to half a second.
    /// </summary>
    public int SrtPort { get; init; } = 18890;
    /// <summary>Local only: WHIP signalling; the web server relays the phone's offer/answer after checking pairing.</summary>
    public int WebRtcHttpPort { get; init; } = 18889;
    /// <summary>Local only: status (is the phone sending, is FFmpeg reading).</summary>
    public int ApiPort { get; init; } = 19997;
}

/// <summary>
/// Writes MediaMTX's configuration (pure → unit-tested). Locked down (SEC-01/SEC-03): every listener except the media
/// port is bound to 127.0.0.1; only RTSP (test publishers), SRT (FFmpeg reads), WebRTC (the phone) and the API are on; two paths,
/// "phone" (the main camera) and "backup" (D-121), which only the relay's own user may publish to (random password per
/// start) and only this PC may read.
/// </summary>
public static class MediaMtxConfig
{
    public const string PathName = "phone";
    /// <summary>D-121: the backup phone's path.</summary>
    public const string BackupPathName = "backup";

    public static string PathFor(EventStudio.Core.Phone.CameraRole role) =>
        role == EventStudio.Core.Phone.CameraRole.Backup ? BackupPathName : PathName;
    public const string PublishUser = "phone";

    /// <param name="publicHosts">Domain and/or public IP the phone reaches the PC at over the internet; added to the
    /// WebRTC candidates (MediaMTX resolves names for each session, so a changed IP is picked up).</param>
    public static string Build(MediaMtxOptions o, string publishPassword, IEnumerable<string> publicHosts)
    {
        if (publishPassword.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("Password must be letters and digits.");
        var hosts = publicHosts.Select(h => h.Trim().ToLowerInvariant())
            .Where(h => h.Length > 0 && h.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':'))
            .Distinct().ToList();
        string P(int port) => port.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine("# Written by EventStudio at every start (D-050). Changes here are overwritten.");
        sb.AppendLine("logLevel: info");
        sb.AppendLine("logDestinations: [stdout]");
        sb.AppendLine("api: true");
        sb.AppendLine($"apiAddress: 127.0.0.1:{P(o.ApiPort)}");
        sb.AppendLine("metrics: false");
        sb.AppendLine("pprof: false");
        sb.AppendLine("playback: false");
        sb.AppendLine("rtsp: true");
        sb.AppendLine("rtspTransports: [tcp]");
        sb.AppendLine("rtspEncryption: \"no\"");
        sb.AppendLine($"rtspAddress: 127.0.0.1:{P(o.RtspPort)}");
        sb.AppendLine("rtmp: false");
        sb.AppendLine("hls: false");
        sb.AppendLine("srt: true");
        sb.AppendLine($"srtAddress: 127.0.0.1:{P(o.SrtPort)}");
        sb.AppendLine("moq: false");
        sb.AppendLine("webrtc: true");
        sb.AppendLine($"webrtcAddress: 127.0.0.1:{P(o.WebRtcHttpPort)}");
        sb.AppendLine("webrtcEncryption: false");
        sb.AppendLine("webrtcAllowOrigins: []");
        sb.AppendLine($"webrtcLocalUDPAddress: :{P(o.MediaPort)}");
        sb.AppendLine($"webrtcLocalTCPAddress: :{P(o.MediaPort)}"); // for networks that block UDP
        sb.AppendLine("webrtcIPsFromInterfaces: true");             // phones on the same Wi-Fi
        sb.AppendLine($"webrtcAdditionalHosts: [{string.Join(", ", hosts.Select(h => $"\"{h}\""))}]");
        sb.AppendLine("webrtcICEServers2: []");                     // no outside STUN/TURN servers (NFR-08)
        sb.AppendLine("authMethod: internal");
        sb.AppendLine("authInternalUsers:");
        sb.AppendLine($"  - user: {PublishUser}");
        sb.AppendLine($"    pass: {publishPassword}");
        sb.AppendLine("    ips: []");
        sb.AppendLine("    permissions:");
        sb.AppendLine("      - action: publish");
        sb.AppendLine($"        path: {PathName}");
        sb.AppendLine("      - action: publish");
        sb.AppendLine($"        path: {BackupPathName}");
        sb.AppendLine("  - user: any");
        sb.AppendLine("    pass:");
        sb.AppendLine("    ips: [\"127.0.0.1\", \"::1\"]");
        sb.AppendLine("    permissions:");
        sb.AppendLine("      - action: read");
        sb.AppendLine($"        path: {PathName}");
        sb.AppendLine("      - action: read");
        sb.AppendLine($"        path: {BackupPathName}");
        sb.AppendLine("      - action: api");
        sb.AppendLine("pathDefaults:");
        sb.AppendLine("  overridePublisher: true"); // a reconnecting phone replaces its old session
        sb.AppendLine("paths:");
        sb.AppendLine($"  {PathName}: {{}}");
        sb.AppendLine($"  {BackupPathName}: {{}}");
        return sb.ToString().ReplaceLineEndings("\n"); // the same file on every OS
    }
}
