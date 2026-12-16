using EventStudio.Core.Settings;
using EventStudio.Network;
using EventStudio.Network.Acme;

namespace EventStudio.App.Services;

/// <summary>
/// Where guest links point: <c>https://{domain}</c> once a domain is set and a certificate exists (FR-NET-08/09),
/// otherwise this PC on the LAN (<c>http://{lan-ip}:8080</c>).
/// </summary>
public sealed class LinkService(AppSettings settings, CertificateService certificates, EventStudio.Core.Security.ISecretStore secrets)
{
    public bool HasInternetAddress =>
        !string.IsNullOrWhiteSpace(settings.Domain) && certificates.Current is not null;

    public string BaseUrl
    {
        get
        {
            if (HasInternetAddress)
            {
                var port = settings.PublicHttpsPort == 443 ? "" : ":" + settings.PublicHttpsPort;
                return $"https://{settings.Domain!.Trim().ToLowerInvariant()}{port}";
            }
            return LanBaseUrl;
        }
    }

    public string LanBaseUrl
    {
        get
        {
            var ip = LocalNetwork.GetLanAddresses().FirstOrDefault();
            return ip is null ? $"http://localhost:{settings.HttpPort}" : $"http://{ip}:{settings.HttpPort}";
        }
    }

    /// <summary>D-117: where guests' event links point: the guest site when it is set up, else <see cref="BaseUrl"/>.</summary>
    public string GuestBaseUrl =>
        App.GuestSite(settings, secrets) is { } site ? site.Origin : BaseUrl;

    /// <summary>This PC's public address for the guest site's video fallback; null while links only work on this Wi-Fi.</summary>
    public string? PublicOrigin => HasInternetAddress ? BaseUrl : null;

    /// <summary>True while links only work on this Wi-Fi (no domain/certificate yet).</summary>
    public bool IsLanOnly => !HasInternetAddress;
}
