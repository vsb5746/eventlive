using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web;

/// <summary>
/// Phone video fallback on the HTTPS port (D-060). Venue Wi-Fi often blocks the WebRTC media port (8189) but never 443.
/// This connection middleware sits in front of TLS on the 443 listener and looks at the first bytes of each connection:
/// a WebRTC ICE-TCP connectivity check (RFC 4571 framing + a STUN message) is passed through, inside the PC, to the
/// phone relay's TCP media port; <b>everything else continues to HTTPS untouched</b> — including anything unrecognised,
/// so the guest site on 443 behaves exactly as before.
/// </summary>
internal static class PhoneTcpFallback
{
    public enum Kind { NeedMore, Tls, Stun, Other }

    /// <summary>How long to wait for the first bytes before handing the connection to HTTPS as before.</summary>
    public static readonly TimeSpan FirstBytesTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Classifies a connection by its first bytes. TLS: a handshake record (0x16). STUN over RFC 4571: 2-byte length,
    /// then a STUN header whose first two bits are 0 and whose magic cookie (bytes 4–7 of the message) is 0x2112A442.
    /// </summary>
    public static Kind Classify(ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length == 0) return Kind.NeedMore;
        Span<byte> head = stackalloc byte[10];
        var n = (int)Math.Min(buffer.Length, head.Length);
        buffer.Slice(0, n).CopyTo(head);
        if (head[0] == 0x16) return Kind.Tls;
        // An RFC 4571 frame of a STUN message is short: its length's high byte is small.
        if (head[0] > 0x05) return Kind.Other;
        if (n < 10) return Kind.NeedMore;
        var stunLength = BinaryPrimitives.ReadUInt16BigEndian(head);
        var looksStun = (head[2] & 0xC0) == 0 && BinaryPrimitives.ReadUInt32BigEndian(head[6..]) == 0x2112A442 && stunLength >= 20;
        return looksStun ? Kind.Stun : Kind.Other;
    }

    /// <param name="target">Local TCP port of the phone relay's ICE-TCP listener, or null while the fallback is off.</param>
    public static void Use(ListenOptions listen, Func<int?> target, ILogger logger) => listen.Use(Middleware(target, logger));

    internal static Func<ConnectionDelegate, ConnectionDelegate> Middleware(Func<int?> target, ILogger logger) => next => async ctx =>
    {
        if (target() is not { } port) { await next(ctx); return; }
        var input = ctx.Transport.Input;
        Kind kind;
        ReadOnlySequence<byte> buffer;
        using (var timeout = new CancellationTokenSource(FirstBytesTimeout))
        {
            try
            {
                while (true)
                {
                    var r = await input.ReadAsync(timeout.Token);
                    buffer = r.Buffer;
                    kind = Classify(buffer);
                    if (kind != Kind.NeedMore || r.IsCompleted) break;
                    input.AdvanceTo(buffer.Start, buffer.End); // examined, not consumed: wait for more
                }
            }
            catch (OperationCanceledException)
            {
                // Silent client: HTTPS handles it exactly as before (its own handshake timeout applies).
                await next(ctx);
                return;
            }
            catch (IOException)
            {
                // The client left before sending anything (scanners, dropped mobile connections, abandoned preconnects).
                // Nothing to serve and nothing wrong: without this the web server logs it as an unhandled error.
                return;
            }
        }

        if (kind != Kind.Stun)
        {
            input.AdvanceTo(buffer.Start); // nothing consumed: TLS reads the same bytes
            await next(ctx);
            return;
        }

        logger.LogInformation("Phone video connection over TCP {Port} (fallback for networks that block the media port) from {Remote}",
            ctx.LocalEndPoint is System.Net.IPEndPoint l ? l.Port : 443, ctx.RemoteEndPoint);
        using var relay = new TcpClient { NoDelay = true };
        try
        {
            await relay.ConnectAsync(System.Net.IPAddress.Loopback, port, ctx.ConnectionClosed);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            logger.LogWarning("Phone video fallback: the relay's media port {Port} isn't answering ({Reason})", port, ex.Message);
            input.AdvanceTo(buffer.End);
            ctx.Abort();
            return;
        }
        var stream = relay.GetStream();
        foreach (var segment in buffer) await stream.WriteAsync(segment, ctx.ConnectionClosed);
        input.AdvanceTo(buffer.End);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.ConnectionClosed);
        var up = PumpAsync(input, stream, stop.Token);
        var down = stream.CopyToAsync(ctx.Transport.Output.AsStream(leaveOpen: true), stop.Token);
        await Task.WhenAny(up, down);
        await stop.CancelAsync();
        try { await Task.WhenAll(up, down); } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        ctx.Abort();
    };

    private static async Task PumpAsync(PipeReader input, NetworkStream to, CancellationToken ct)
    {
        while (true)
        {
            var r = await input.ReadAsync(ct);
            foreach (var segment in r.Buffer) await to.WriteAsync(segment, ct);
            input.AdvanceTo(r.Buffer.End);
            if (r.IsCompleted) return;
        }
    }
}
