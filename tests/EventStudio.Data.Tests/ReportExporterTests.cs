using EventStudio.Core.Events;

namespace EventStudio.Data.Tests;

public class ReportExporterTests
{
    private static readonly LiveEvent Event = new()
    {
        Title = "Nana's \"90th\"",
        StartsAtUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
        TimeZoneId = "Australia/Sydney",
    };

    private static readonly EventReport Report = new(Event.Id, Event.Title, DateTime.UtcNow, DateTime.UtcNow, TimeSpan.FromMinutes(185),
        1, 23, 41, TimeSpan.FromHours(37.5), 128, 1,
        [new Incident { AtUtc = DateTime.UtcNow, Type = IncidentType.FfmpegCrash, Detail = "camera unplugged" }]);

    [Fact]
    public void Report_csv_and_html()
    {
        var csv = ReportExporter.Csv(Report, Event);
        csv.Should().Contain("\"Peak viewers\",\"23\"").And.Contain("\"Live duration (h:mm:ss)\",\"3:05:00\"")
            .And.Contain("\"Total watch time (h:mm:ss)\",\"37:30:00\"").And.Contain("\"Event\",\"Nana's \"\"90th\"\"\"");

        var html = ReportExporter.Html(Report, Event, "Pure Heart Events");
        html.Should().Contain("Nana&#39;s &quot;90th&quot;").And.Contain("Streamed by Pure Heart Events").And.Contain(">23<");
    }

    [Fact]
    public void Chat_exports_neutralise_formulas_and_show_local_time()
    {
        var msgs = new[]
        {
            new ChatMessage { AuthorName = "Ana", Text = "=HYPERLINK(\"http://x\")", SentAtUtc = new DateTime(2026, 12, 12, 8, 5, 0, DateTimeKind.Utc) },
            new ChatMessage { AuthorName = "Pure Heart Events", Text = "Welcome!", IsHost = true, SentAtUtc = new DateTime(2026, 12, 12, 8, 6, 0, DateTimeKind.Utc) },
        };
        var csv = ReportExporter.ChatCsv(msgs, Event);
        csv.Should().Contain("\"'=HYPERLINK(\"\"http://x\"\")\"", "CSV injection guard");
        csv.Should().Contain("\"2026-12-12 19:05:00\"", "event time zone (NFR-11)");
        ReportExporter.ChatTxt(msgs, Event).Should().Contain("[19:06] Pure Heart Events (Host): Welcome!");
    }
}
