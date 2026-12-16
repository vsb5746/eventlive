using EventStudio.Core.Media;
using EventStudio.Core.Phone;
using EventStudio.Web.Engagement;
using Microsoft.AspNetCore.SignalR;

namespace EventStudio.Web.Camera;

/// <summary>What the phone page shows when it (re)connects.</summary>
public sealed record CameraSnapshot(
    string Title,
    string State,
    int Viewers,
    IReadOnlyList<ChatDto> Chat,
    ChatDto? Pinned,
    PhoneFeeds? Feeds,
    string? BusinessName,
    PhoneLimits? Limits = null);

/// <summary>
/// FR-PHONE-04 control channel (<c>/hubs/camera</c>). Only a paired phone (camera cookie) may connect, and every
/// method acts on that phone's own event only. No event creation, settings or other events (SEC-01).
/// </summary>
public sealed class CameraHub(
    CameraAccessService cameras,
    ChatService chat,
    ViewerTracker viewers,
    IPhoneCameraController controller,
    IServiceProvider services,
    WebServerOptions options,
    GuestPlaybackTracker playback,
    PhonePublisher publisher) : Hub
{
    public static string Group(Guid eventId) => "cam:" + eventId.ToString("N");

    public override async Task OnConnectedAsync()
    {
        var ticket = await AuthenticateAsync();
        if (ticket is null)
        {
            Context.Abort();
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(ticket.EventId));
        await base.OnConnectedAsync();
    }

    public async Task<CameraSnapshot?> Snapshot()
    {
        var t = await RequireAsync();
        var recent = await chat.RecentAsync(t.EventId, Context.ConnectionAborted);
        var pinned = await chat.PinnedAsync(t.EventId, Context.ConnectionAborted);
        return new CameraSnapshot(t.Event.Title, t.Event.State.ToString().ToLowerInvariant(), viewers.Count(t.EventId),
            [.. recent.Select(ChatDto.From)], pinned is null ? null : ChatDto.From(pinned),
            services.GetService<IPhoneRelay>()?.Feeds, options.BusinessName, services.GetService<IPhoneRelay>()?.Limits);
    }

    /// <summary>
    /// D-086: the health light for this phone's event — video reaching the PC, the live stream and cloud uploads, and
    /// how the guests' players are doing. The phone asks every few seconds while its page is open.
    /// </summary>
    public async Task<HealthLight?> Health()
    {
        // No light (not an error) for a phone that lost access: an ask still on its way when the event ends is normal.
        if (await AuthenticateAsync() is not { } t) return null;
        var feed = services.GetService<IPhoneRelay>()?.Status;
        var sending = feed is not null && publisher.IsFor(t.EventId) && feed.IsSendingVideo(DateTimeOffset.UtcNow);
        var pc = services.GetService<IStreamHealthSource>()?.Read(t.EventId);
        var light = StreamHealth.Compute(t.Event.State, sending, pc, playback.Summary(t.EventId));
        // D-123: while guests watch, how far behind live they are.
        return light.Level != StreamHealth.Red && playback.BehindLive(t.EventId) is { } behind
            ? light with { Text = light.Text + $" · about {behind:0} s behind live" } : light;
    }

    public async Task<string?> GoLive() => await controller.GoLiveAsync((await RequireAsync()).EventId, Context.ConnectionAborted);

    public async Task<string?> SetPaused(bool paused) =>
        await controller.SetPausedAsync((await RequireAsync()).EventId, paused, Context.ConnectionAborted);

    public async Task<string?> End() => await controller.EndAsync((await RequireAsync()).EventId, Context.ConnectionAborted);

    public async Task DeleteChat(long messageId) => await chat.DeleteAsync((await RequireAsync()).EventId, messageId, Context.ConnectionAborted);

    public async Task PinChat(long? messageId) => await chat.PinAsync((await RequireAsync()).EventId, messageId, Context.ConnectionAborted);

    public async Task<string?> SendAsHost(string text)
    {
        var t = await RequireAsync();
        var r = await chat.PostHostAsync(t.EventId, string.IsNullOrWhiteSpace(options.BusinessName) ? "Host" : options.BusinessName, text,
            Context.ConnectionAborted);
        return r.Ok ? null : r.Error;
    }

    private async Task<CameraTicket?> AuthenticateAsync()
    {
        var http = Context.GetHttpContext();
        if (http is null || !CameraEndpoints.IsSameOrigin(http)) return null;
        return await cameras.AuthenticateAsync(http, Context.ConnectionAborted);
    }

    /// <summary>Re-checked on every call: a disconnected phone or an ended event loses access at once (FR-PHONE-06).</summary>
    private async Task<CameraTicket> RequireAsync() =>
        await AuthenticateAsync() ?? throw new HubException("This phone is no longer connected to the event. Scan the QR code in EventStudio again.");
}

/// <summary>Pushes event state, viewers, chat and phone-feed status to the paired phone page.</summary>
public sealed class CameraNotifier
{
    public CameraNotifier(IHubContext<CameraHub> hub, CameraAccessService cameras, ChatService chat, ViewerTracker viewers,
        EventStudio.Data.EventService events, IServiceProvider services)
    {
        Task G(Guid eventId, string method, object? arg) => hub.Clients.Group(CameraHub.Group(eventId)).SendAsync(method, arg);
        chat.MessagePosted += m => _ = G(m.EventId, "Chat", ChatDto.From(m));
        chat.MessageDeleted += (e, id) => _ = G(e, "ChatDeleted", id);
        chat.PinnedChanged += (e, m) => _ = G(e, "Pinned", m is null ? null : ChatDto.From(m));
        viewers.CountChanged += (e, n) => _ = G(e, "Viewers", n);
        var relay = services.GetService<IPhoneRelay>();
        var publisher = services.GetService<PhonePublisher>();
        cameras.Disconnected += e =>
        {
            _ = G(e, "Unpaired", null);
            if (relay is not null && publisher?.IsFor(e) == true) _ = relay.DisconnectAsync(); // FR-PHONE-06: video stops at once
        };
        events.EventChanged += e => _ = Task.Run(async () =>
        {
            try
            {
                var ev = await events.GetAsync(e);
                if (ev is not null) await G(e, "State", ev.State.ToString().ToLowerInvariant());
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // The web server is shutting down; nothing to tell.
            }
        });
        if (relay is not null)
        {
            relay.StatusChanged += () => _ = hub.Clients.All.SendAsync("Feeds", relay.Feeds);
            // D-121: only the phone in that role restarts its camera.
            relay.CameraRestartRequested += role => _ = hub.Clients.All.SendAsync("RestartCamera", role);
            relay.LimitsChanged += () => _ = hub.Clients.All.SendAsync("Limits", relay.Limits);
        }
    }
}
