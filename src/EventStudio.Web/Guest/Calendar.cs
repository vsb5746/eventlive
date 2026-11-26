using System.Globalization;
using System.Text;
using EventStudio.Core.Events;

namespace EventStudio.Web.Guest;

/// <summary>Minimal RFC 5545 VEVENT for "Add to calendar" (FR-WEB-02, US-2). Times in UTC.</summary>
public static class Calendar
{
    public static string Build(LiveEvent e, string url, string? organiser, DateTime nowUtc)
    {
        static string T(DateTime d) => d.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        static string Esc(string s) => s.Replace(@"\", @"\\").Replace(";", @"\;").Replace(",", @"\,").Replace("\r", "").Replace("\n", @"\n");

        var desc = "Watch live: " + url + (string.IsNullOrWhiteSpace(e.HostMessage) ? "" : "\n\n" + e.HostMessage);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//EventStudio//EN", "CALSCALE:GREGORIAN", "METHOD:PUBLISH",
            "BEGIN:VEVENT",
            $"UID:{e.Id:N}@eventstudio",
            $"DTSTAMP:{T(nowUtc)}",
            $"DTSTART:{T(e.StartsAtUtc)}",
            $"DTEND:{T(e.StartsAtUtc.AddMinutes(e.DurationMin))}",
            $"SUMMARY:{Esc(e.Title + " (live stream)")}",
            $"DESCRIPTION:{Esc(desc)}",
            $"URL:{url}",
        };
        if (!string.IsNullOrWhiteSpace(organiser)) lines.Add($"ORGANIZER;CN={Esc(organiser)}:mailto:noreply@invalid");
        lines.AddRange(["BEGIN:VALARM", "TRIGGER:-PT15M", "ACTION:DISPLAY", "DESCRIPTION:Starting soon", "END:VALARM", "END:VEVENT", "END:VCALENDAR"]);

        // RFC 5545 §3.1: CRLF line ends, fold lines longer than 75 octets.
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            if (bytes.Length <= 75) { sb.Append(line).Append("\r\n"); continue; }
            var current = new StringBuilder();
            var len = 0;
            foreach (var ch in line)
            {
                var n = Encoding.UTF8.GetByteCount([ch]);
                if (len + n > 74) { sb.Append(current).Append("\r\n "); current.Clear(); len = 1; }
                current.Append(ch);
                len += n;
            }
            sb.Append(current).Append("\r\n");
        }
        return sb.ToString();
    }
}
