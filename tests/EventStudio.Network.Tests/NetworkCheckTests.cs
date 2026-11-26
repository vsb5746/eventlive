using System.Net;
using EventStudio.Network.Upnp;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Network.Tests;

public sealed class NetworkCheckTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.20");

    private static NetworkCheckService Service(FakeRouter? router, Func<string, IPAddress[]>? dns = null) => new(
        new UpnpClient(router?.Client ?? new HttpClient(), NullLogger.Instance),
        NullLogger<NetworkCheckService>.Instance,
        discover: _ => Task.FromResult<IReadOnlyList<Uri>>(router is null ? [] : [router.Location]),
        resolve: (host, _) => Task.FromResult(dns?.Invoke(host) ?? []),
        lanAddresses: () => [Lan]);

    [Fact]
    public void Parses_ssdp_responses()
    {
        const string ok = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n" +
                          "LOCATION: http://192.168.1.1:5000/rootDesc.xml\r\nSERVER: Linux UPnP/1.1\r\n\r\n";
        UpnpClient.ParseSsdpLocation(ok).Should().Be(new Uri("http://192.168.1.1:5000/rootDesc.xml"));
        UpnpClient.ParseSsdpLocation(ok.Replace("InternetGatewayDevice:1", "MediaRenderer:1")).Should().BeNull("not a router");
        UpnpClient.ParseSsdpLocation("NOTIFY * HTTP/1.1\r\n").Should().BeNull();
    }

    [Fact]
    public async Task Happy_path_maps_ports_and_confirms_domain()
    {
        await using var router = new FakeRouter();
        var report = await Service(router, _ => [IPAddress.Parse("203.0.113.7")])
            .RunAsync("events.pureheart.test", [80, 443], mapPorts: true, CancellationToken.None);

        report.ReadyForInternet.Should().BeTrue(string.Join("\n", report.Checks));
        report.RouterName.Should().Be("NBN Home Router");
        report.WanIp.Should().Be(IPAddress.Parse("203.0.113.7"));
        report.PortsMapped.Should().BeTrue();
        router.Actions.Should().Equal("GetExternalIPAddress", "AddPortMapping", "AddPortMapping");
        router.Bodies[1].Should().Contain("<NewExternalPort>80</NewExternalPort>").And.Contain("<NewInternalClient>192.168.1.20</NewInternalClient>")
            .And.Contain("<NewProtocol>TCP</NewProtocol>").And.Contain("<NewPortMappingDescription>EventStudio</NewPortMappingDescription>");
    }

    [Theory]
    [InlineData("100.70.1.2")]   // carrier-grade NAT range
    [InlineData("10.20.30.40")]  // private address handed out by the ISP
    public async Task Cgnat_is_detected_and_ports_are_not_mapped(string wan)
    {
        await using var router = new FakeRouter { ExternalIp = wan };
        var report = await Service(router).RunAsync(null, [80, 443], mapPorts: true, CancellationToken.None);

        report.Cgnat.Should().BeTrue();
        report.ReadyForInternet.Should().BeFalse();
        var c = report.Checks.Single(x => x.Title == "Internet address");
        c.Level.Should().Be(CheckLevel.Problem);
        c.Detail.Should().Contain("Your internet provider shares your IP (CGNAT)");   // FR-NET-04 wording
        c.WhatToDo.Should().Contain("public (static) IPv4");
        router.Actions.Should().NotContain("AddPortMapping");
    }

    [Fact]
    public async Task No_upnp_gives_manual_instructions()
    {
        var report = await Service(null).RunAsync(null, [80, 443], mapPorts: true, CancellationToken.None);
        report.UpnpAvailable.Should().BeFalse();
        report.Checks.Single(c => c.Title == "Router").Level.Should().Be(CheckLevel.Warning);
        report.ManualInstructions.Should().Contain("TCP 80 → 192.168.1.20 port 80").And.Contain("TCP 443 → 192.168.1.20 port 443");
    }

    [Fact]
    public async Task Router_refusal_is_explained()
    {
        await using var router = new FakeRouter { FailWithCode = 718 };
        var report = await Service(router).RunAsync(null, [80], mapPorts: true, CancellationToken.None);
        var c = report.Checks.Single(x => x.Title == "Port forwarding");
        c.Level.Should().Be(CheckLevel.Warning);
        c.Detail.Should().Contain("already forwards this port to another device");
    }

    [Fact]
    public async Task Domain_pointing_elsewhere_or_nowhere_is_a_problem()
    {
        await using var router = new FakeRouter();
        var wrong = await Service(router, _ => [IPAddress.Parse("198.51.100.9")]).RunAsync("events.pureheart.test", [80], false, CancellationToken.None);
        var c = wrong.Checks.Single(x => x.Title == "Domain name");
        c.Level.Should().Be(CheckLevel.Problem);
        c.WhatToDo.Should().Contain("Change the A record").And.Contain("203.0.113.7");

        var none = await Service(router).RunAsync("events.pureheart.test", [80], false, CancellationToken.None);
        none.Checks.Single(x => x.Title == "Domain name").Detail.Should().Contain("does not point anywhere");
    }
}
