using EventStudio.Core.Events;
using Microsoft.AspNetCore.SignalR;

namespace EventStudio.Web.Guest;

/// <summary>
/// §12.2 guest hub. M1: Join + State pushes (FR-WEB-02). Chat, reactions and viewer counts are added in M2.
/// </summary>
public sealed class GuestHub(GuestAccessService access, TimeProvider time) : Hub
{
    public static string Group(Guid eventId) => "ev:" + eventId.ToString("N");

    /// <summary>Joins the event's group; requires a valid access cookie (and PIN if set).</summary>
    public async Task<GuestStateMessage> Join(string eventSlug)
    {
        var ctx = Context.GetHttpContext() ?? throw new HubException("Not allowed.");
        var r = await access.CheckBySlugAsync(ctx, eventSlug, Context.ConnectionAborted);
        if (r.Decision != AccessDecision.Granted || r.Event is null) throw new HubException("Not allowed.");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(r.Event.Id));
        return new GuestStateMessage(GuestAccessService.GuestState(r.Event, time.GetUtcNow().UtcDateTime));
    }
}

public sealed record GuestStateMessage(string State);

/// <summary>Pushes state changes to open guest pages — no refresh needed (FR-WEB-02, AT-M1 #3).</summary>
public sealed class SignalRGuestNotifier(IHubContext<GuestHub> hub, GuestAccessService access, TimeProvider time) : IGuestNotifier
{
    public async Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default)
    {
        var e = await access.GetEventAsync(eventId, ct);
        var guestState = e is null ? "gone" : GuestAccessService.GuestState(e, time.GetUtcNow().UtcDateTime);
        await hub.Clients.Group(GuestHub.Group(eventId)).SendAsync("State", new GuestStateMessage(guestState), ct);
    }
}
