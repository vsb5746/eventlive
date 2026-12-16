using EventStudio.Media.Phone;

namespace EventStudio.Media.Tests;

/// <summary>D-050: the bundled MediaMTX is locked down — only the WebRTC media port is reachable from outside the PC.</summary>
public class MediaMtxConfigTests
{
    private static string Build(params string[] hosts) => MediaMtxConfig.Build(new MediaMtxOptions(), "abc123", hosts);

    [Fact]
    public void Only_the_media_port_listens_beyond_this_pc()
    {
        var yaml = Build();
        yaml.Should().Contain("apiAddress: 127.0.0.1:19997")
            .And.Contain("rtspAddress: 127.0.0.1:18554")
            .And.Contain("srt: true").And.Contain("srtAddress: 127.0.0.1:18890") // D-110: FFmpeg reads here
            .And.Contain("webrtcAddress: 127.0.0.1:18889")
            .And.Contain("webrtcLocalUDPAddress: :8189")
            .And.Contain("webrtcLocalTCPAddress: :8189");
        foreach (var off in new[] { "rtmp: false", "hls: false", "moq: false", "metrics: false", "pprof: false", "playback: false" })
            yaml.Should().Contain(off);
        yaml.Should().Contain("webrtcICEServers2: []", "no outside STUN/TURN servers (NFR-08)");
    }

    [Fact]
    public void Only_the_relay_may_publish_and_only_this_pc_may_read()
    {
        var yaml = Build();
        yaml.Should().Contain("""
              - user: phone
                pass: abc123
                ips: []
                permissions:
                  - action: publish
                    path: phone
                  - action: publish
                    path: backup
            """.Replace("\r\n", "\n"));
        yaml.Should().Contain("ips: [\"127.0.0.1\", \"::1\"]");
        yaml.Should().NotContain("action: playback");
    }

    [Fact]
    public void Main_and_backup_phones_have_their_own_paths()
    {
        // D-121: a backup phone publishes beside the main one instead of replacing it.
        var yaml = Build();
        yaml.Should().Contain("paths:\n  phone: {}\n  backup: {}\n");
        yaml.Should().Contain("""
                  - action: read
                    path: phone
                  - action: read
                    path: backup
            """.Replace("\r\n", "\n"));
        MediaMtxConfig.PathFor(EventStudio.Core.Phone.CameraRole.Backup).Should().Be("backup");
        MediaMtxConfig.PathFor(EventStudio.Core.Phone.CameraRole.Main).Should().Be("phone");
    }

    [Fact]
    public void Public_hosts_become_webrtc_candidates_and_odd_values_are_dropped()
    {
        Build("Live.Example.com", "203.0.113.7", "bad host\nrtmp: true", "")
            .Should().Contain("webrtcAdditionalHosts: [\"live.example.com\", \"203.0.113.7\"]")
            .And.NotContain("rtmp: true");
        Build().Should().Contain("webrtcAdditionalHosts: []");
    }

    [Fact]
    public void Password_must_be_plain() =>
        FluentActions.Invoking(() => MediaMtxConfig.Build(new MediaMtxOptions(), "a\nb", [])).Should().Throw<ArgumentException>();
}
