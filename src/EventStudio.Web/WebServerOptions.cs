using System.Security.Cryptography.X509Certificates;

namespace EventStudio.Web;

public sealed class WebServerOptions
{
    /// <summary>Plain-HTTP port for guests on the same Wi-Fi (always on; many routers can't loop back to the public address).</summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>
    /// Internet mode (FR-NET-01): when a domain is configured, also listen on <see cref="PublicHttpPort"/> (80: ACME
    /// challenges + redirect to HTTPS) and <see cref="PublicHttpsPort"/> (443) using <see cref="Certificate"/>.
    /// </summary>
    public bool InternetMode { get; set; }

    public int PublicHttpPort { get; set; } = 80;
    public int PublicHttpsPort { get; set; } = 443;

    /// <summary>Current certificate, read on every TLS handshake so renewals apply without a restart (FR-NET-09).</summary>
    public Func<X509Certificate2?> Certificate { get; set; } = () => null;

    /// <summary>
    /// D-060: local TCP port of the phone relay's media listener, for phone video arriving on the HTTPS port when a
    /// network blocks the media port; null turns the fallback off. Read per connection (relay restarts, settings).
    /// </summary>
    public Func<int?> PhoneFallbackPort { get; set; } = () => null;

    /// <summary>
    /// D-090: the control page's key (Bearer, from its Worker) for <c>/control/*</c>; null or empty turns those routes off.
    /// Read per request, so a new key from Settings applies at once.
    /// </summary>
    public Func<string?> ControlKey { get; set; } = () => null;

    /// <summary>
    /// D-117: the guest site (pages, links, chat on Cloudflare). When set, guest pages here send guests there, and
    /// this PC's video is also served to guests from there (with its ticket). Read per request.
    /// </summary>
    public Func<GuestSite.GuestSiteTarget?> GuestSite { get; set; } = () => null;

    /// <summary>Static guest assets; defaults to <c>wwwroot</c> next to the app.</summary>
    public string WebRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>"Streamed by …" footer (FR-WEB-11).</summary>
    public string? BusinessName { get; set; }

    /// <summary>Business logo for the page footer (FR-WEB-11); PNG/JPG file or null.</summary>
    public string? LogoPath { get; set; }
}
