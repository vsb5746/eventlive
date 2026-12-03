using System.Net;
using EventStudio.Media.Phone;

namespace EventStudio.Media.Tests;

/// <summary>D-060: the 443 fallback address is added to every media section, ranked last, and nothing else changes.</summary>
public class SdpCandidatesTests
{
    private const string Answer =
        "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=mid:0\r\n" +
        "a=candidate:1 1 udp 2130706431 172.16.0.4 8189 typ host\r\na=candidate:2 1 tcp 1671430143 172.16.0.4 8189 typ host tcptype passive\r\n" +
        "a=end-of-candidates\r\na=recvonly\r\n" +
        "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\nc=IN IP4 0.0.0.0\r\na=mid:1\r\n" +
        "a=candidate:1 1 udp 2130706431 172.16.0.4 8189 typ host\r\na=recvonly\r\n";

    [Fact]
    public void Adds_a_passive_tcp_candidate_to_each_section_ranked_last()
    {
        var sdp = SdpCandidates.AddTcpFallback(Answer, [IPAddress.Parse("203.0.113.7")], 443);
        var lines = sdp.Split("\r\n");
        var added = lines.Where(l => l.Contains(" 203.0.113.7 443 ")).ToList();
        added.Should().HaveCount(2).And.OnlyContain(l => l.EndsWith("typ host tcptype passive") && l.Contains(" tcp 1000 "));
        // Video: right before end-of-candidates. Audio: right after its last candidate.
        Array.IndexOf(lines, "a=end-of-candidates").Should().Be(Array.IndexOf(lines, added[0]) + 1);
        lines[Array.IndexOf(lines, added[1]) - 1].Should().StartWith("a=candidate:1 1 udp");
        sdp.Should().EndWith("a=recvonly\r\n", "the SDP still ends with CRLF");
        sdp.Replace(added[0] + "\r\n", "").Replace(added[1] + "\r\n", "").Should().Be(Answer, "nothing else changed");
        lines.Where(l => l.StartsWith("a=candidate:")).Select(l => l.Split(' ')[3]).Select(uint.Parse)
            .Where(p => p != SdpCandidates.FallbackPriority).Should().OnlyContain(p => p > SdpCandidates.FallbackPriority);
    }

    [Fact]
    public void Leaves_the_answer_alone_without_a_usable_address() =>
        SdpCandidates.AddTcpFallback(Answer, [IPAddress.Parse("2001:db8::1")], 443).Should().Be(Answer);
}
