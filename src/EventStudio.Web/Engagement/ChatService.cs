using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using EventStudio.Core.Events;
using EventStudio.Data;

namespace EventStudio.Web.Engagement;

public sealed record ChatResult(bool Ok, string? Error = null, ChatDto? Message = null);

/// <summary>
/// Guest chat and operator moderation (FR-WEB-05, FR-MOD-01…05, SEC-06/07). Shared by the guest hub and the
/// desktop moderation panel (same process), so both see every change immediately.
/// </summary>
public sealed partial class ChatService
{
    public const int MaxLength = 300;          // FR-WEB-05
    public const int MaxNameLength = 40;
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(2); // SEC-06 default: 1 msg / 2 s

    private readonly EngagementStore _store;
    private readonly EventService _events;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<(Guid, string), DateTimeOffset> _lastPost = new();

    public ChatService(EngagementStore store, EventService events, TimeProvider time)
    {
        _store = store;
        _events = events;
        _time = time;
        // Chat on/off and slow mode are event fields: push changes to open pages (FR-MOD-02).
        _events.EventChanged += id => _ = PushSettingsAsync(id);
    }

    public IGuestBroadcaster Broadcaster { get; set; } = NullBroadcaster.Instance;

    /// <summary>D-117: the guest site's rooms, when it is set up.</summary>
    public IChatRoom? Room { get; set; }

    /// <summary>FR-MOD-03 editable word list (from Settings).</summary>
    public Func<IReadOnlyList<string>> WordFilter { get; set; } = () => [];

    /// <summary>For the desktop panel: every stored/deleted/pinned change.</summary>
    public event Action<ChatMessage>? MessagePosted;
    public event Action<Guid, long>? MessageDeleted;
    public event Action<Guid, ChatMessage?>? PinnedChanged;

    public async Task<ChatResult> PostGuestAsync(Guid eventId, string viewerId, string? displayName, string? text, CancellationToken ct = default)
    {
        var e = await _events.GetAsync(eventId, ct);
        if (e is null || e.State is EventState.Deleted) return new(false, "This event is no longer available.");
        if (!e.ChatEnabled) return new(false, "Chat is turned off by the host.");
        if (e.State is EventState.Ended or EventState.Archived) return new(false, "Chat is closed — the event has ended.");

        var name = CleanName(displayName);
        if (name is null) return new(false, "Please enter your name first.");
        var body = CleanText(text);
        if (body is null) return new(false, "Type a message first.");
        if (body.Length > MaxLength) return new(false, $"Messages can be up to {MaxLength} characters.");

        var viewer = await _store.GetViewerAsync(eventId, viewerId, ct);
        if (viewer?.Muted == true) return new(false, "You can't post messages in this chat.");

        // Slow mode: the stricter of the SEC-06 default and the event's setting.
        var interval = TimeSpan.FromSeconds(Math.Max(MinInterval.TotalSeconds, e.SlowModeSec));
        var now = _time.GetUtcNow();
        var key = (eventId, viewerId);
        if (_lastPost.TryGetValue(key, out var last) && now - last < interval)
        {
            var wait = (int)Math.Ceiling((interval - (now - last)).TotalSeconds);
            return new(false, $"Slow mode — you can send another message in {wait} s.");
        }
        _lastPost[key] = now;

        var stored = await _store.AddMessageAsync(new ChatMessage
        {
            EventId = eventId, ViewerId = viewerId, AuthorName = name, Text = Mask(body, WordFilter()),
        }, ct);
        await PublishAsync(stored);
        return new(true, Message: ChatDto.From(stored));
    }

    /// <summary>FR-MOD-04: post as "Host" (highlighted for guests).</summary>
    public async Task<ChatResult> PostHostAsync(Guid eventId, string hostName, string? text, CancellationToken ct = default)
    {
        var body = CleanText(text);
        if (body is null) return new(false, "Type a message first.");
        if (body.Length > MaxLength) return new(false, $"Messages can be up to {MaxLength} characters.");
        var stored = await _store.AddMessageAsync(new ChatMessage
        {
            EventId = eventId, AuthorName = CleanName(hostName) ?? "Host", Text = body, IsHost = true,
        }, ct);
        if (Room?.Handles(eventId) == true) Room.HostPosted(eventId, stored.Id);
        await PublishAsync(stored);
        return new(true, Message: ChatDto.From(stored));
    }

    /// <summary>FR-MOD-02: removed for everyone (AT-M2 #2: within 1 s).</summary>
    public async Task DeleteAsync(Guid eventId, long messageId, CancellationToken ct = default)
    {
        var m = await _store.DeleteMessageAsync(messageId, ct);
        if (m is null || m.EventId != eventId) return;
        if (Room?.Handles(eventId) == true) Room.Deleted(eventId, messageId); // unpins there too
        await Broadcaster.ChatDeletedAsync(eventId, messageId);
        MessageDeleted?.Invoke(eventId, messageId);
        if (m.IsPinned) await PinAsync(eventId, null, ct);
    }

    public async Task PinAsync(Guid eventId, long? messageId, CancellationToken ct = default)
    {
        var pinned = await _store.PinAsync(eventId, messageId, ct);
        if (Room?.Handles(eventId) == true) Room.Pinned(eventId, pinned?.Id);
        await Broadcaster.PinnedAsync(eventId, pinned is null ? null : ChatDto.From(pinned));
        PinnedChanged?.Invoke(eventId, pinned);
    }

    /// <summary>FR-MOD-02: mute a guest by session (they keep watching).</summary>
    public async Task MuteAsync(Guid eventId, string viewerId, bool muted, CancellationToken ct = default)
    {
        await _store.SetMutedAsync(eventId, viewerId, muted, ct);
        if (Room?.Handles(eventId) == true) Room.Muted(eventId, viewerId, muted);
    }

    /// <summary>
    /// D-117: a message from the event's room on the guest site, where the chat rules were already applied. Kept once
    /// (by its number there) and shown in the Studio.
    /// </summary>
    public async Task ImportAsync(ChatMessage fromRoom, CancellationToken ct = default)
    {
        var (stored, isNew) = await _store.ImportMessageAsync(fromRoom, ct);
        if (isNew && stored.DeletedAtUtc is null) MessagePosted?.Invoke(stored);
    }

    public Task<IReadOnlyList<ChatMessage>> RecentAsync(Guid eventId, CancellationToken ct = default) => _store.RecentAsync(eventId, ct: ct);
    public Task<ChatMessage?> PinnedAsync(Guid eventId, CancellationToken ct = default) => _store.GetPinnedAsync(eventId, ct);

    private async Task PublishAsync(ChatMessage m)
    {
        await Broadcaster.ChatAsync(m.EventId, ChatDto.From(m));
        MessagePosted?.Invoke(m);
    }

    private async Task PushSettingsAsync(Guid eventId)
    {
        try
        {
            var e = await _events.GetAsync(eventId);
            if (e is not null) await Broadcaster.ChatSettingsAsync(eventId, new ChatSettingsDto(e.ChatEnabled, e.SlowModeSec));
        }
        catch (Exception) { /* best effort; pages also re-read settings on reconnect */ }
    }

    // ---- text rules ----
    // D-128: "space" is JavaScript's set (String.trim, \s), so the guest site's Worker, which has the same rules, gives the
    // same answers (shared cases: tests/shared/guest-rules.json). .NET's differs: it leaves U+FEFF (an invisible mark
    // some phones put first) and counts U+0085.
    private static readonly char[] Spaces =
        ['\t', '\n', '\v', '\f', '\r', ' ', '\u00a0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006',
         '\u2007', '\u2008', '\u2009', '\u200a', '\u2028', '\u2029', '\u202f', '\u205f', '\u3000', '\ufeff'];

    [GeneratedRegex(@"[\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]+")]
    private static partial Regex SpaceRun();

    private static bool IsBlank(string? s) => s is null || s.AsSpan().Trim(Spaces).IsEmpty;

    public static string? CleanName(string? name)
    {
        if (IsBlank(name)) return null;
        var n = SpaceRun().Replace(name!.Trim(Spaces), " ");
        n = new string(n.Where(c => !char.IsControl(c)).ToArray());
        if (n.Length > MaxNameLength) n = n[..MaxNameLength];
        return n.Length == 0 ? null : n;
    }

    public static string? CleanText(string? text)
    {
        if (IsBlank(text)) return null;
        var t = new string(text!.Trim(Spaces).Where(c => !char.IsControl(c) || c == '\n').ToArray());
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Length == 0 ? null : t;
    }

    /// <summary>FR-MOD-03: whole-word, case-insensitive; each letter becomes '*'.</summary>
    public static string Mask(string text, IReadOnlyList<string> words)
    {
        foreach (var w in words.Select(x => x.Trim()).Where(x => x.Length > 0))
        {
            text = Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(w) + @"(?![\p{L}\p{N}])",
                m => new string('*', m.Length), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        return text;
    }
}
