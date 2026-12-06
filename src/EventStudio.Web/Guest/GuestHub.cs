using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Data;
using EventStudio.Web.Engagement;
using Microsoft.AspNetCore.SignalR;

namespace EventStudio.Web.Guest;

public sealed record GuestStateMessage(string State);

/// <summary>What a guest gets on joining (§12.2 Join).</summary>
public sealed record JoinResult(
    string State,
    bool Full,
    bool ShowViewerCount,
    int ViewerCount,
    ChatSettingsDto Chat,
    IReadOnlyList<ChatDto> Messages,
    ChatDto? Pinned,
    bool Muted);

public sealed record SendResult(bool Ok, string? Error);

/// <summary>
/// §12.2 guest hub: Join, SendChat, SendReaction, SetName. Requires the event's access cookie (and PIN);
/// the viewer is identified by the <c>esv_</c> cookie set with the page.
/// </summary>
public sealed class GuestHub(GuestAccessService access, ChatService chat, ViewerTracker viewers, EngagementStore store,
    EventService events, TimeProvider time, GuestPlaybackTracker playback) : Hub
{
    public static readonly string[] ReactionKinds = ["heart", "party", "clap"]; // ❤️ 🎉 👏
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastReaction = new();

    public static string Group(Guid eventId) => "ev:" + eventId.ToString("N");
    public static string ViewerCookie(Guid eventId) => "esv_" + eventId.ToString("N");

    private Guid? EventId => Context.Items.TryGetValue("event", out var v) ? (Guid)v! : null;
    private string? ViewerId => Context.Items.TryGetValue("viewer", out var v) ? (string)v! : null;
    private string? Name
    {
        get => Context.Items.TryGetValue("name", out var v) ? (string?)v : null;
        set => Context.Items["name"] = value;
    }

    public async Task<JoinResult> Join(string eventSlug, string? displayName = null)
    {
        var ctx = Context.GetHttpContext() ?? throw new HubException("Not allowed.");
        var r = await access.CheckBySlugAsync(ctx, eventSlug, Context.ConnectionAborted);
        if (r.Decision != AccessDecision.Granted || r.Event is not { } e) throw new HubException("Not allowed.");

        var viewerId = ctx.Request.Cookies[ViewerCookie(e.Id)] is { Length: >= 16 and <= 32 } v ? v : Tokens.Base64Url(RandomNumberGenerator.GetBytes(12));
        Context.Items["event"] = e.Id;
        Context.Items["viewer"] = viewerId;
        Name = ChatService.CleanName(displayName);

        var state = GuestAccessService.GuestState(e, time.GetUtcNow().UtcDateTime);
        var outcome = await viewers.JoinAsync(Context.ConnectionId, e.Id, viewerId, Context.ConnectionAborted);
        if (outcome == JoinOutcome.Full)
        {
            // FR-WEB-08: no group membership, no chat; the page retries every 30 s.
            return new JoinResult(state, true, false, 0, new ChatSettingsDto(false, 0), [], null, false);
        }

        var viewer = await store.TouchViewerAsync(e.Id, viewerId, Name, IpHash(ctx), UaFamily(ctx.Request.Headers.UserAgent.ToString()), Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(e.Id), Context.ConnectionAborted);
        var recent = await chat.RecentAsync(e.Id, Context.ConnectionAborted);
        var pinned = await chat.PinnedAsync(e.Id, Context.ConnectionAborted);
        return new JoinResult(state, false, e.ShowViewerCount, viewers.Count(e.Id), new ChatSettingsDto(e.ChatEnabled, e.SlowModeSec),
            recent.Select(ChatDto.From).ToList(), pinned is null ? null : ChatDto.From(pinned), viewer.Muted);
    }

    public async Task<SendResult> SetName(string name)
    {
        if (EventId is not { } id || ViewerId is not { } vid) return new(false, "Not joined.");
        var clean = ChatService.CleanName(name);
        if (clean is null) return new(false, "Please enter a name.");
        Name = clean;
        await store.TouchViewerAsync(id, vid, clean, null, null, Context.ConnectionAborted);
        return new(true, null);
    }

    public async Task<SendResult> SendChat(string text)
    {
        if (EventId is not { } id || ViewerId is not { } vid) return new(false, "Not joined.");
        var r = await chat.PostGuestAsync(id, vid, Name, text, Context.ConnectionAborted);
        return new(r.Ok, r.Error);
    }

    public async Task SendReaction(string kind)
    {
        if (EventId is not { } id || !ReactionKinds.Contains(kind)) return;
        var now = time.GetUtcNow();
        if (LastReaction.TryGetValue(Context.ConnectionId, out var last) && now - last < TimeSpan.FromMilliseconds(700)) return; // SEC-06
        LastReaction[Context.ConnectionId] = now;
        await Clients.Group(Group(id)).SendAsync("Reaction", kind);
    }

    /// <summary>D-086: this guest's player state (D-085), for the phone's health light. Ignored before Join.</summary>
    public void PlayerState(string state)
    {
        if (EventId is { } id) playback.Set(Context.ConnectionId, id, state);
    }

    /// <summary>D-088: what this guest's page measured so far (every 30 s and when it closes). Ignored before Join.</summary>
    public void PlayerStats(PlaybackBeacon beacon)
    {
        if (EventId is { } id) playback.Measure(id, beacon);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        LastReaction.TryRemove(Context.ConnectionId, out _);
        playback.Remove(Context.ConnectionId);
        await viewers.LeaveAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>PRIV-01: keyed hash, so the raw IP never reaches the database.</summary>
    private string? IpHash(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString();
        return ip is null ? null : Convert.ToHexStringLower(HMACSHA256.HashData(events.CookieKey, Encoding.UTF8.GetBytes("ip:" + ip)))[..32];
    }

    internal static string UaFamily(string ua) =>
        ua.Contains("SamsungBrowser") ? "Samsung Internet"
        : ua.Contains("Edg/") ? "Edge"
        : ua.Contains("Firefox/") ? "Firefox"
        : ua.Contains("Chrome/") || ua.Contains("CriOS/") ? "Chrome"
        : ua.Contains("Safari/") ? "Safari"
        : "Other";
}

/// <summary>Pushes state, chat, reactions and counts to open guest pages (FR-WEB-02, §12.2).</summary>
public sealed class SignalRGuestNotifier(IHubContext<GuestHub> hub, GuestAccessService access, TimeProvider time) : IGuestNotifier, IGuestBroadcaster
{
    private IClientProxy G(Guid eventId) => hub.Clients.Group(GuestHub.Group(eventId));

    public async Task EventStateChangedAsync(Guid eventId, EventState state, CancellationToken ct = default)
    {
        var e = await access.GetEventAsync(eventId, ct);
        var guestState = e is null ? "gone" : GuestAccessService.GuestState(e, time.GetUtcNow().UtcDateTime);
        await G(eventId).SendAsync("State", new GuestStateMessage(guestState), ct);
    }

    public Task ChatAsync(Guid eventId, ChatDto message) => G(eventId).SendAsync("Chat", message);
    public Task ChatDeletedAsync(Guid eventId, long messageId) => G(eventId).SendAsync("ChatDeleted", messageId);
    public Task PinnedAsync(Guid eventId, ChatDto? message) => G(eventId).SendAsync("Pinned", message);
    public Task ReactionAsync(Guid eventId, string kind) => G(eventId).SendAsync("Reaction", kind);
    public Task ViewerCountAsync(Guid eventId, int count) => G(eventId).SendAsync("ViewerCount", count);
    public Task ChatSettingsAsync(Guid eventId, ChatSettingsDto settings) => G(eventId).SendAsync("ChatSettings", settings);
}
