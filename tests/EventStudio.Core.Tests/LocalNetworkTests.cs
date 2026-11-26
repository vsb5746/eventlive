using System.Net;
using EventStudio.Network;

namespace EventStudio.Core.Tests;

public class LocalNetworkTests
{
    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.10", true)]
    [InlineData("100.64.0.1", true)]   // CGNAT
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("203.0.113.7", false)]
    public void Detects_private_and_cgnat_ranges(string ip, bool expected) =>
        LocalNetwork.IsPrivateOrCgnat(IPAddress.Parse(ip)).Should().Be(expected);
}
