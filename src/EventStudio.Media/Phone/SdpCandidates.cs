using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace EventStudio.Media.Phone;

/// <summary>
/// Adds the phone video fallback address to the relay's WebRTC answer (D-060): a passive ICE-TCP candidate on the
/// PC's public address and HTTPS port, ranked below every candidate MediaMTX lists, so a phone uses it only when UDP and
/// TCP on the media port don't get through. Pure function → unit-tested.
/// </summary>
public static class SdpCandidates
{
    /// <summary>Lowest sensible ICE priority (type preference 0): always tried last.</summary>
    public const uint FallbackPriority = 1000;

    public static string AddTcpFallback(string answerSdp, IEnumerable<IPAddress> addresses, int port)
    {
        var ips = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct().ToList();
        if (ips.Count == 0 || port is <= 0 or > 65535) return answerSdp;
        var newline = answerSdp.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = answerSdp.Split(newline).ToList();
        var trailingEmpty = lines.Count > 0 && lines[^1].Length == 0;
        var last = trailingEmpty ? lines.Count - 1 : lines.Count; // exclusive end of real lines

        // Media sections: from each "m=" line to the next one (or the end).
        var starts = Enumerable.Range(0, last).Where(i => lines[i].StartsWith("m=", StringComparison.Ordinal)).ToList();
        var foundation = 900;
        // Insert from the last section backwards so earlier indexes stay valid.
        for (var s = starts.Count - 1; s >= 0; s--)
        {
            var start = starts[s];
            var end = s + 1 < starts.Count ? starts[s + 1] : last;
            var at = end; // default: end of the section
            var endMarker = FindIndex(lines, start, end, "a=end-of-candidates");
            if (endMarker >= 0) at = endMarker;
            else
            {
                var lastCandidate = FindLastIndex(lines, start, end, "a=candidate:");
                if (lastCandidate >= 0) at = lastCandidate + 1;
            }
            var added = ips.Select(ip => string.Create(CultureInfo.InvariantCulture,
                $"a=candidate:{foundation + s * 10 + ips.IndexOf(ip)} 1 tcp {FallbackPriority} {ip} {port} typ host tcptype passive"));
            lines.InsertRange(at, added);
        }
        return string.Join(newline, lines);
    }

    private static int FindIndex(List<string> lines, int start, int end, string prefix)
    {
        for (var i = start; i < end; i++) if (lines[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
        return -1;
    }

    private static int FindLastIndex(List<string> lines, int start, int end, string prefix)
    {
        for (var i = end - 1; i >= start; i--) if (lines[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
        return -1;
    }
}
