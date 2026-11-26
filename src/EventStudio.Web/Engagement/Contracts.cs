using EventStudio.Core.Events;

namespace EventStudio.Web.Engagement;

/// <summary>A chat message as guests see it (no viewer ids — those stay server/operator side).</summary>
public sealed record ChatDto(long Id, string Author, string Text, DateTime SentAtUtc, bool IsHost)
{
    public static ChatDto From(ChatMessage m) => new(m.Id, m.AuthorName, m.Text, m.SentAtUtc, m.IsHost);
}

public sealed record ChatSettingsDto(bool Enabled, int SlowModeSec);

/// <summary>Real-time pushes to guest pages (§12.2 server → client). Implemented over SignalR.</summary>
public interface IGuestBroadcaster
{
    Task ChatAsync(Guid eventId, ChatDto message);
    Task ChatDeletedAsync(Guid eventId, long messageId);
    Task PinnedAsync(Guid eventId, ChatDto? message);
    Task ReactionAsync(Guid eventId, string kind);
    Task ViewerCountAsync(Guid eventId, int count);
    Task ChatSettingsAsync(Guid eventId, ChatSettingsDto settings);
}

/// <summary>Used before the web server is up (and in unit tests).</summary>
public sealed class NullBroadcaster : IGuestBroadcaster
{
    public static readonly NullBroadcaster Instance = new();
    public Task ChatAsync(Guid eventId, ChatDto message) => Task.CompletedTask;
    public Task ChatDeletedAsync(Guid eventId, long messageId) => Task.CompletedTask;
    public Task PinnedAsync(Guid eventId, ChatDto? message) => Task.CompletedTask;
    public Task ReactionAsync(Guid eventId, string kind) => Task.CompletedTask;
    public Task ViewerCountAsync(Guid eventId, int count) => Task.CompletedTask;
    public Task ChatSettingsAsync(Guid eventId, ChatSettingsDto settings) => Task.CompletedTask;
}
