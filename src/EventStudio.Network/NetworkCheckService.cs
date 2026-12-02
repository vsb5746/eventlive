using System.Net;
using System.Net.Sockets;
using EventStudio.Network.Upnp;
using Microsoft.Extensions.Logging;

namespace EventStudio.Network;

public enum CheckLevel { Ok, Info, Warning, Problem }

/// <summary>One line of the network checklist, in plain language with a "what to do" (§13 UX rules).</summary>
public sealed record NetworkCheck(string Title, CheckLevel Level, string Detail, string? WhatToDo = null)
{
    public string Icon => Level switch { CheckLevel.Ok => "✅", CheckLevel.Info => "ℹ️", CheckLevel.Warning => "⚠️", _ => "❌" };
}

public sealed record NetworkReport(
    IPAddress? LanIp,
    IPAddress? WanIp,
    string? RouterName,
    bool UpnpAvailable,
    bool Cgnat,
    bool PortsMapped,
    IReadOnlyList<NetworkCheck> Checks,
    string ManualInstructions)
{
    public bool ReadyForInternet => Checks.All(c => c.Level is CheckLevel.Ok or CheckLevel.Info);
}

/// <summary>
/// The "can guests on the internet reach this PC?" checks used by the setup wizard and Settings:
/// LAN address, router UPnP (FR-NET-03), CGNAT (FR-NET-04), port mapping, and domain DNS (FR-NET-08).
/// The final proof is the phone test (FR-NET-05, <see cref="Core.Networking.ReachabilityProbe"/>).
/// </summary>
public sealed class NetworkCheckService(
    UpnpClient upnp,
    ILogger<NetworkCheckService> logger,
    Func<CancellationToken, Task<IReadOnlyList<Uri>>>? discover = null,
    Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
    Func<IReadOnlyList<IPAddress>>? lanAddresses = null)
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<Uri>>> _discover = discover ?? (ct => UpnpClient.DiscoverAsync(TimeSpan.FromSeconds(3), ct));
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve = resolve ?? Dns.GetHostAddressesAsync;
    private readonly Func<IReadOnlyList<IPAddress>> _lan = lanAddresses ?? LocalNetwork.GetLanAddresses;

    public const string MappingDescription = "EventStudio";

    /// <param name="phoneMediaPort">The phone camera's WebRTC media port (D-050): forwarded as UDP and TCP.</param>
    public async Task<NetworkReport> RunAsync(string? domain, IReadOnlyList<int> tcpPorts, bool mapPorts, CancellationToken ct,
        int? phoneMediaPort = null)
    {
        var checks = new List<NetworkCheck>();

        // 1. This PC on the local network.
        var lan = _lan().FirstOrDefault();
        checks.Add(lan is null
            ? new("This PC's network", CheckLevel.Problem, "This PC is not connected to a network.", "Connect the PC to your router (a network cable is best).")
            : new("This PC's network", CheckLevel.Ok, $"Local address {lan}."));

        // 2. Router UPnP.
        UpnpGateway? gw = null;
        try
        {
            foreach (var loc in await _discover(ct))
            {
                gw = await upnp.GetGatewayAsync(loc, ct);
                if (gw is not null) break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or System.Xml.XmlException or TaskCanceledException)
        {
            logger.LogInformation(ex, "UPnP discovery failed");
        }
        checks.Add(gw is null
            ? new("Router", CheckLevel.Warning, "The router does not allow automatic setup (UPnP is off or not supported).",
                "Set up port forwarding by hand — see the steps below — or turn on UPnP in the router settings.")
            : new("Router", CheckLevel.Ok, $"Found {gw.FriendlyName ?? "the router"} (automatic setup available)."));

        // 3. Internet address + CGNAT (FR-NET-04).
        IPAddress? wan = null;
        if (gw is not null)
        {
            try { wan = await upnp.GetExternalIpAsync(gw, ct); }
            catch (Exception ex) when (ex is UpnpException or HttpRequestException) { logger.LogInformation(ex, "GetExternalIPAddress failed"); }
        }
        var cgnat = wan is not null && LocalNetwork.IsPrivateOrCgnat(wan);
        if (wan is null)
        {
            checks.Add(new("Internet address", CheckLevel.Info, "Could not read the internet address from the router.",
                "The phone test below will show whether guests can reach you."));
        }
        else if (cgnat)
        {
            checks.Add(new("Internet address", CheckLevel.Problem,
                $"Your internet provider shares your IP (CGNAT) — the router's internet address is {wan}, which guests can't reach.",
                "Ask your internet provider for a public (static) IPv4 address. Many NBN providers do this for free or a small fee."));
        }
        else
        {
            checks.Add(new("Internet address", CheckLevel.Ok, $"Your internet address is {wan}."));
        }

        // 4. Port forwarding (FR-NET-03).
        var mapped = false;
        if (gw is not null && lan is not null && !cgnat && mapPorts)
        {
            var failed = new List<string>();
            var wanted = tcpPorts.Select(p => (Port: p, Protocol: "TCP")).ToList();
            if (phoneMediaPort is { } media) wanted.AddRange([(media, "UDP"), (media, "TCP")]);
            foreach (var (port, protocol) in wanted)
            {
                try
                {
                    await upnp.AddPortMappingAsync(gw, port, port, lan, protocol, MappingDescription, ct);
                }
                catch (Exception ex) when (ex is UpnpException or HttpRequestException)
                {
                    failed.Add($"{protocol} {port} ({ex.Message})");
                }
            }
            mapped = failed.Count == 0;
            checks.Add(mapped
                ? new("Port forwarding", CheckLevel.Ok, $"The router now forwards TCP {string.Join(", ", tcpPorts)}" +
                    (phoneMediaPort is { } m ? $" and UDP/TCP {m} (phone camera)" : "") + " to this PC.")
                : new("Port forwarding", CheckLevel.Warning, "Automatic port forwarding failed for " + string.Join("; ", failed),
                    "Set up port forwarding by hand — see the steps below."));
        }

        // 5. Domain → this connection (FR-NET-08).
        if (string.IsNullOrWhiteSpace(domain))
        {
            checks.Add(new("Domain name", CheckLevel.Info, "No domain set yet — guest links work on this Wi-Fi only.",
                "Register a domain, add an A record pointing to " + (wan?.ToString() ?? "your internet address") + ", then enter it in Settings."));
        }
        else
        {
            IPAddress[] addrs = [];
            try { addrs = (await _resolve(domain, ct)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray(); }
            catch (SocketException) { }
            if (addrs.Length == 0)
            {
                checks.Add(new("Domain name", CheckLevel.Problem, $"{domain} does not point anywhere yet.",
                    $"At your domain provider, add an A record for {domain} pointing to {wan?.ToString() ?? "your internet address"}. Changes can take up to an hour."));
            }
            else if (wan is null)
            {
                checks.Add(new("Domain name", CheckLevel.Info, $"{domain} points to {string.Join(", ", addrs.Select(a => a.ToString()))}.",
                    "Make sure this is your internet address; the phone test will confirm."));
            }
            else if (addrs.Contains(wan))
            {
                checks.Add(new("Domain name", CheckLevel.Ok, $"{domain} points to this connection ({wan})."));
            }
            else
            {
                checks.Add(new("Domain name", CheckLevel.Problem,
                    $"{domain} points to {string.Join(", ", addrs.Select(a => a.ToString()))}, but your internet address is {wan}.",
                    $"Change the A record for {domain} to {wan}. If your address changes often, ask your provider for a static IP."));
            }
        }

        var manual = ManualInstructions(lan, tcpPorts, phoneMediaPort);
        return new NetworkReport(lan, wan, gw?.FriendlyName, gw is not null, cgnat, mapped, checks, manual);
    }

    /// <summary>FR-NET-03 fallback: step-by-step manual port forwarding.</summary>
    public static string ManualInstructions(IPAddress? lan, IReadOnlyList<int> tcpPorts, int? phoneMediaPort = null) =>
        $"""
        1. Open your router's settings page in a browser (often http://192.168.1.1 or http://10.0.0.138 — it's printed on the router).
        2. Find "Port forwarding" (sometimes "Virtual server" or "NAT").
        3. Add a rule for each port: {string.Join(" and ", tcpPorts.Select(p => $"TCP {p} → {lan?.ToString() ?? "this PC"} port {p}"))}{(phoneMediaPort is { } m ? $", and for the phone camera UDP and TCP {m} → {lan?.ToString() ?? "this PC"} port {m}" : "")}.
        4. Give this PC a fixed local address (often "DHCP reservation") so the rules keep working.
        5. Save, then run the checks again and do the phone test.
        """;
}
