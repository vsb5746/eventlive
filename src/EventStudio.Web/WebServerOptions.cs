namespace EventStudio.Web;

public sealed class WebServerOptions
{
    /// <summary>
    /// M1a: plain HTTP (default 8080). HTTPS on 443 + HTTP→HTTPS redirect on 80 arrive in M1b (FR-NET-01, SEC-02).
    /// </summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>Static guest assets; defaults to <c>wwwroot</c> next to the app.</summary>
    public string WebRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>"Streamed by …" footer (FR-WEB-11).</summary>
    public string? BusinessName { get; set; }
}
