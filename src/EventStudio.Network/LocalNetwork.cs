using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace EventStudio.Network;

/// <summary>LAN address discovery (M0: show a URL to open on a phone; M1: router setup helper FR-NET-03).</summary>
public static class LocalNetwork
{
    /// <summary>IPv4 addresses of active, non-loopback, non-virtual adapters — best guess first.</summary>
    public static IReadOnlyList<IPAddress> GetLanAddresses()
    {
        var list = new List<(IPAddress Ip, int Rank)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
            var isVirtual = desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                            desc.Contains("vethernet") || desc.Contains("docker") || desc.Contains("wsl");
            var hasGateway = nic.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any));

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                if (ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) continue; // APIPA
                var rank = (isVirtual ? 10 : 0) + (hasGateway ? 0 : 5) +
                           (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1);
                list.Add((ua.Address, rank));
            }
        }
        return list.OrderBy(x => x.Rank).Select(x => x.Ip).Distinct().ToList();
    }

    /// <summary>FR-NET-04: is this a private / CGNAT address (i.e. not reachable from the internet)?</summary>
    public static bool IsPrivateOrCgnat(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127); // 100.64.0.0/10 CGNAT
    }
}
