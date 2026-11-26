using EventStudio.Core.Settings;
using EventStudio.Network;

namespace EventStudio.App.Services;

/// <summary>Where guest links point: the configured public address (M1b) or this PC on the LAN.</summary>
public sealed class LinkService(AppSettings settings)
{
    public string BaseUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(settings.PublicBaseUrl)) return settings.PublicBaseUrl.TrimEnd('/');
            var ip = LocalNetwork.GetLanAddresses().FirstOrDefault();
            return ip is null ? $"http://localhost:{settings.HttpPort}" : $"http://{ip}:{settings.HttpPort}";
        }
    }

    /// <summary>True while links only work on this Wi-Fi (no domain/HTTPS yet).</summary>
    public bool IsLanOnly => string.IsNullOrWhiteSpace(settings.PublicBaseUrl);
}
