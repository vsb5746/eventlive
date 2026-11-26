using System.Globalization;
using System.Net;
using System.Text;
using EventStudio.Core.Events;

namespace EventStudio.Data;

/// <summary>
/// FR-EVT-09 report and FR-MOD-05 chat exports. CSV for spreadsheets; the report also as a printable HTML page
/// (print → "Microsoft Print to PDF" gives the PDF — no PDF library needed, D-030).
/// </summary>
public static class ReportExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Csv(EventReport r, LiveEvent e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Field,Value");
        void Row(string k, string v) => sb.Append(Q(k)).Append(',').Append(Q(v)).Append("\r\n");
        Row("Event", r.Title);
        Row("Scheduled start", EventText.FormatWhen(e));
        Row("Went live (UTC)", r.FirstLiveUtc?.ToString("u", Inv) ?? "");
        Row("Ended (UTC)", r.LastEndUtc?.ToString("u", Inv) ?? "");
        Row("Live duration (h:mm:ss)", Dur(r.LiveDuration));
        Row("Stream sessions", r.Sessions.ToString(Inv));
        Row("Peak viewers", r.PeakViewers.ToString(Inv));
        Row("Total viewers", r.TotalViewers.ToString(Inv));
        Row("Total watch time (h:mm:ss)", Dur(r.TotalWatchTime));
        Row("Chat messages", r.ChatMessages.ToString(Inv));
        Row("Incidents", r.Incidents.ToString(Inv));
        foreach (var i in r.IncidentList) Row($"Incident {i.AtUtc.ToString("u", Inv)}", $"{i.Type}: {i.Detail}");
        return sb.ToString();
    }

    public static string Html(EventReport r, LiveEvent e, string? businessName)
    {
        string H(string s) => WebUtility.HtmlEncode(s);
        var rows = new (string, string)[]
        {
            ("Scheduled start", EventText.FormatWhen(e)),
            ("Live duration", Dur(r.LiveDuration)),
            ("Peak viewers (at once)", r.PeakViewers.ToString(CultureInfo.CurrentCulture)),
            ("Total viewers", r.TotalViewers.ToString(CultureInfo.CurrentCulture)),
            ("Total watch time", Dur(r.TotalWatchTime)),
            ("Chat messages", r.ChatMessages.ToString(CultureInfo.CurrentCulture)),
            ("Stream interruptions", r.Incidents.ToString(CultureInfo.CurrentCulture)),
        };
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(H(r.Title)).Append(" – event report</title>");
        sb.Append("<style>body{font:15px system-ui,Segoe UI,sans-serif;margin:40px;color:#222}h1{margin:0 0 4px}table{border-collapse:collapse;margin-top:16px}");
        sb.Append("td{padding:6px 14px;border-bottom:1px solid #ddd}td:first-child{color:#555}.foot{margin-top:28px;color:#777;font-size:12px}</style></head><body>");
        sb.Append("<h1>").Append(H(r.Title)).Append("</h1><div>Live stream report</div><table>");
        foreach (var (k, v) in rows) sb.Append("<tr><td>").Append(H(k)).Append("</td><td><b>").Append(H(v)).Append("</b></td></tr>");
        sb.Append("</table>");
        if (r.IncidentList.Count > 0)
        {
            sb.Append("<h3>Interruptions</h3><ul>");
            foreach (var i in r.IncidentList) sb.Append("<li>").Append(H($"{i.AtUtc.ToLocalTime():g} – {i.Type}")).Append("</li>");
            sb.Append("</ul>");
        }
        sb.Append("<div class=\"foot\">").Append(H(string.IsNullOrWhiteSpace(businessName) ? "EventStudio" : "Streamed by " + businessName))
          .Append(" · generated ").Append(H(DateTime.Now.ToString("g", CultureInfo.CurrentCulture))).Append("</div></body></html>");
        return sb.ToString();
    }

    public static string ChatTxt(IEnumerable<ChatMessage> messages, LiveEvent e)
    {
        var sb = new StringBuilder();
        sb.Append("Chat – ").Append(e.Title).Append("\r\n\r\n");
        foreach (var m in messages)
        {
            var local = EventText.ToLocal(m.SentAtUtc, e.TimeZoneId);
            sb.Append('[').Append(local.ToString("HH:mm", Inv)).Append("] ").Append(m.AuthorName).Append(m.IsHost ? " (Host)" : "")
              .Append(": ").Append(m.Text.Replace("\n", " ")).Append("\r\n");
        }
        return sb.ToString();
    }

    public static string ChatCsv(IEnumerable<ChatMessage> messages, LiveEvent e)
    {
        var sb = new StringBuilder("Time,Name,Host,Message\r\n");
        foreach (var m in messages)
        {
            var local = EventText.ToLocal(m.SentAtUtc, e.TimeZoneId);
            sb.Append(Q(local.ToString("yyyy-MM-dd HH:mm:ss", Inv))).Append(',').Append(Q(m.AuthorName)).Append(',')
              .Append(m.IsHost ? "yes" : "no").Append(',').Append(Q(m.Text)).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string Dur(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    /// <summary>CSV quoting; also neutralises spreadsheet formulas from guest text (=, +, -, @).</summary>
    internal static string Q(string s)
    {
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
