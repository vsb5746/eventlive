using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace EventStudio.Network.Upnp;

/// <summary>A router (Internet Gateway Device) WAN connection service we can talk to.</summary>
public sealed record UpnpGateway(Uri ControlUrl, string ServiceType, string? FriendlyName);

public sealed class UpnpException(string message) : Exception(message);

/// <summary>
/// Minimal UPnP IGD client (FR-NET-03/04): SSDP discovery, GetExternalIPAddress, AddPortMapping, DeletePortMapping.
/// Written in-house because Open.NAT (2016) and Mono.Nat (2022) are unmaintained (D-025). Transport is plain
/// HttpClient + UDP so the SOAP part is unit-tested against a fake router.
/// </summary>
public sealed class UpnpClient(HttpClient http, ILogger logger)
{
    private static readonly string[] WanServices =
    [
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
    ];

    /// <summary>Sends SSDP M-SEARCH and returns the LOCATION URLs of answering gateways.</summary>
    public static async Task<IReadOnlyList<Uri>> DiscoverAsync(TimeSpan wait, CancellationToken ct)
    {
        var found = new HashSet<Uri>();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        foreach (var st in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2" })
        {
            var msg = Encoding.ASCII.GetBytes(
                $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n");
            await udp.SendAsync(msg, target, ct);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        try
        {
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                if (ParseSsdpLocation(Encoding.ASCII.GetString(r.Buffer)) is { } loc) found.Add(loc);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return found.ToList();
    }

    /// <summary>Extracts LOCATION from an SSDP response, only for gateway device/service types.</summary>
    public static Uri? ParseSsdpLocation(string response)
    {
        if (!response.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase)) return null;
        string? location = null, st = null;
        foreach (var line in response.Split("\r\n"))
        {
            var i = line.IndexOf(':');
            if (i <= 0) continue;
            var name = line[..i].Trim();
            var value = line[(i + 1)..].Trim();
            if (name.Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) location = value;
            else if (name.Equals("ST", StringComparison.OrdinalIgnoreCase)) st = value;
        }
        if (st is not null && !st.Contains("InternetGatewayDevice", StringComparison.OrdinalIgnoreCase) &&
            !st.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase) && !st.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return Uri.TryCreate(location, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp ? u : null;
    }

    /// <summary>Reads the device description and finds the WAN connection service.</summary>
    public async Task<UpnpGateway?> GetGatewayAsync(Uri location, CancellationToken ct)
    {
        var xml = XDocument.Parse(await http.GetStringAsync(location, ct));
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        var friendly = xml.Descendants(ns + "friendlyName").FirstOrDefault()?.Value;
        var baseUrl = xml.Root?.Element(ns + "URLBase")?.Value is { Length: > 0 } b ? new Uri(b) : location;
        foreach (var type in WanServices)
        {
            var svc = xml.Descendants(ns + "service").FirstOrDefault(s => s.Element(ns + "serviceType")?.Value == type);
            if (svc?.Element(ns + "controlURL")?.Value is { Length: > 0 } control)
            {
                return new UpnpGateway(new Uri(baseUrl, control), type, friendly);
            }
        }
        logger.LogInformation("Device at {Location} has no WAN connection service", location);
        return null;
    }

    public async Task<IPAddress?> GetExternalIpAsync(UpnpGateway gw, CancellationToken ct)
    {
        var r = await SoapAsync(gw, "GetExternalIPAddress", [], ct);
        return IPAddress.TryParse(r.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value, out var ip) ? ip : null;
    }

    /// <summary>Maps <paramref name="externalPort"/> on the router to this PC (lease 0 = permanent).</summary>
    public Task AddPortMappingAsync(UpnpGateway gw, int externalPort, int internalPort, IPAddress internalClient, string protocol, string description, CancellationToken ct) =>
        SoapAsync(gw, "AddPortMapping",
        [
            ("NewRemoteHost", ""), ("NewExternalPort", externalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("NewProtocol", protocol), ("NewInternalPort", internalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("NewInternalClient", internalClient.ToString()), ("NewEnabled", "1"),
            ("NewPortMappingDescription", description), ("NewLeaseDuration", "0"),
        ], ct);

    public Task DeletePortMappingAsync(UpnpGateway gw, int externalPort, string protocol, CancellationToken ct) =>
        SoapAsync(gw, "DeletePortMapping",
            [("NewRemoteHost", ""), ("NewExternalPort", externalPort.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("NewProtocol", protocol)], ct);

    private async Task<XDocument> SoapAsync(UpnpGateway gw, string action, (string Name, string Value)[] args, CancellationToken ct)
    {
        var argXml = string.Concat(args.Select(a => $"<{a.Name}>{System.Security.SecurityElement.Escape(a.Value)}</{a.Name}>"));
        var body = "<?xml version=\"1.0\"?>" +
                   "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                   $"<s:Body><u:{action} xmlns:u=\"{gw.ServiceType}\">{argXml}</u:{action}></s:Body></s:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, gw.ControlUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{gw.ServiceType}#{action}\"");
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var doc = TryParse(text);
            var code = doc?.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value;
            var desc = doc?.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorDescription")?.Value;
            throw new UpnpException(code switch
            {
                "718" => "The router already forwards this port to another device.",
                "606" or "401" => "The router refused: UPnP control is not allowed.",
                "725" => "The router only accepts temporary port mappings.",
                _ => $"The router refused {action}: {desc ?? code ?? resp.StatusCode.ToString()}",
            });
        }
        return TryParse(text) ?? new XDocument();
    }

    private static XDocument? TryParse(string s)
    {
        try { return XDocument.Parse(s); }
        catch (System.Xml.XmlException) { return null; }
    }
}
