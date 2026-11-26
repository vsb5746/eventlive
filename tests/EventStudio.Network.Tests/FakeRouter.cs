using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace EventStudio.Network.Tests;

/// <summary>Fake UPnP Internet Gateway Device (description XML + WANIPConnection SOAP control).</summary>
public sealed class FakeRouter : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string ExternalIp { get; set; } = "203.0.113.7";
    public List<string> Actions { get; } = [];
    public List<string> Bodies { get; } = [];
    public int? FailWithCode { get; set; }

    public FakeRouter()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseTestServer();
        _app = b.Build();
        _app.MapGet("/rootDesc.xml", () => Results.Content("""
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>
                <friendlyName>NBN Home Router</friendlyName>
                <deviceList><device><deviceList><device>
                  <serviceList>
                    <service>
                      <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>
                      <controlURL>/ctl/IPConn</controlURL>
                    </service>
                  </serviceList>
                </device></deviceList></device></deviceList>
              </device>
            </root>
            """, "text/xml"));
        _app.MapPost("/ctl/IPConn", async (HttpContext ctx) =>
        {
            var action = ctx.Request.Headers["SOAPAction"].ToString().Trim('"').Split('#')[1];
            Actions.Add(action);
            Bodies.Add(await new StreamReader(ctx.Request.Body).ReadToEndAsync());
            if (FailWithCode is { } code && action == "AddPortMapping")
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.WriteAsync($"""
                    <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><detail>
                    <UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>{code}</errorCode><errorDescription>ConflictInMappingEntry</errorDescription></UPnPError>
                    </detail></s:Fault></s:Body></s:Envelope>
                    """);
                return;
            }
            var inner = action == "GetExternalIPAddress" ? $"<NewExternalIPAddress>{ExternalIp}</NewExternalIPAddress>" : "";
            ctx.Response.ContentType = "text/xml";
            await ctx.Response.WriteAsync($"""
                <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
                <u:{action}Response xmlns:u="urn:schemas-upnp-org:service:WANIPConnection:1">{inner}</u:{action}Response>
                </s:Body></s:Envelope>
                """);
        });
        _app.StartAsync().GetAwaiter().GetResult();
        Client = _app.GetTestClient();
    }

    public HttpClient Client { get; }
    public Uri Location => new("http://192.168.1.1:5000/rootDesc.xml");

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
