namespace EventStudio.Web;

public sealed class WebServerOptions
{
    /// <summary>
    /// M0: plain HTTP on the LAN only. HTTPS on 443 + HTTP→HTTPS redirect on 80 arrives in M1 (FR-NET-01, SEC-02).
    /// </summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>Folder holding <c>{eventId}/live/…</c> (AppPaths.EventsDir).</summary>
    public required string EventsDir { get; set; }

    /// <summary>Static guest assets; defaults to <c>wwwroot</c> next to the app.</summary>
    public string WebRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "wwwroot");
}
