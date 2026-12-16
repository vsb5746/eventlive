using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Web.Engagement;

namespace EventStudio.App.ViewModels;

/// <summary>One chat line in the desktop panel.</summary>
public sealed partial class ChatItem : ObservableObject
{
    public required long Id { get; init; }
    public required string Author { get; init; }
    public required string Text { get; init; }
    public required string Time { get; init; }
    public required bool IsHost { get; init; }
    public string? ViewerId { get; init; }
    [ObservableProperty] public partial bool IsPinned { get; set; }
    [ObservableProperty] public partial bool IsMuted { get; set; }
    public bool CanMute => ViewerId is not null;
}

/// <summary>
/// Studio chat &amp; moderation panel (FR-MOD-01…05): mirror of guests' chat, delete, mute, chat on/off, slow mode,
/// post as Host, pin, export. Plus the live viewer count (FR-LIVE-05).
/// </summary>
public sealed partial class ModerationViewModel : ObservableObject
{
    private readonly ChatService _chat;
    private readonly ViewerTracker _viewers;
    private readonly GuestPlaybackTracker _playback;
    private readonly DispatcherTimer _bufferingTimer;
    private int _buffering;
    private readonly EventService _events;
    private readonly EngagementStore _store;
    private readonly AppSettings _settings;
    private readonly AppPaths _paths;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;

    public ModerationViewModel(ChatService chat, ViewerTracker viewers, GuestPlaybackTracker playback, EventService events, EngagementStore store, AppSettings settings, AppPaths paths)
    {
        _chat = chat;
        _viewers = viewers;
        _playback = playback;
        // D-088: "2 buffering" next to the viewer count, from the guests' players (D-085/D-086); a cheap in-memory count.
        _bufferingTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => UpdateBuffering(), _ui);
        _events = events;
        _store = store;
        _settings = settings;
        _paths = paths;
        chat.MessagePosted += m => _ui.BeginInvoke(() => { if (m.EventId == EventId) Add(m); });
        chat.MessageDeleted += (ev, id) => _ui.BeginInvoke(() =>
        {
            if (ev != EventId) return;
            var item = Messages.FirstOrDefault(x => x.Id == id);
            if (item is not null) Messages.Remove(item);
        });
        chat.PinnedChanged += (ev, m) => _ui.BeginInvoke(() =>
        {
            if (ev != EventId) return;
            foreach (var i in Messages) i.IsPinned = m is not null && i.Id == m.Id;
        });
        viewers.CountChanged += (ev, n) => _ui.BeginInvoke(() => { if (ev == EventId) ViewerCount = n; });
    }

    public ObservableCollection<ChatItem> Messages { get; } = [];
    public IReadOnlyList<KeyValuePair<int, string>> SlowModes { get; } =
    [
        new(0, "Off"), new(5, "5 seconds"), new(10, "10 seconds"), new(30, "30 seconds"), new(60, "1 minute"),
    ];

    [ObservableProperty] public partial Guid? EventId { get; set; }
    [ObservableProperty] public partial int ViewerCount { get; set; }
    [ObservableProperty] public partial string ViewerText { get; set; } = "";
    [ObservableProperty] public partial bool ChatEnabled { get; set; }
    [ObservableProperty] public partial int SlowModeSec { get; set; }
    [ObservableProperty] public partial string HostText { get; set; } = "";
    [ObservableProperty] public partial string? Error { get; set; }
    private bool _loading;
    private int? _cap;

    partial void OnViewerCountChanged(int value) => UpdateViewerText();

    private void UpdateViewerText() =>
        ViewerText = $"👀 {ViewerCount} watching" + (_buffering > 0 ? $", {_buffering} buffering" : "") +
                     (_behind is { } b ? $" · about {b:0} s behind live" : "") + (_cap is { } c ? $" (limit {c})" : "");

    private double? _behind; // D-123

    private void UpdateBuffering()
    {
        var n = EventId is { } id ? _playback.Summary(id).Buffering : 0;
        var behind = EventId is { } e ? _playback.BehindLive(e) is { } d ? Math.Round(d) : (double?)null : null;
        if (n == _buffering && behind == _behind) return;
        _buffering = n;
        _behind = behind;
        UpdateViewerText();
    }

    /// <summary>Switches the panel to an event (selected or live).</summary>
    public async Task ShowAsync(Guid? eventId)
    {
        EventId = eventId;
        Messages.Clear();
        Error = null;
        if (eventId is not { } id) { ViewerCount = 0; return; }
        var e = await _events.GetAsync(id);
        _loading = true;
        ChatEnabled = e?.ChatEnabled ?? false;
        SlowModeSec = e?.SlowModeSec ?? 0;
        _cap = e?.ViewerCap;
        _loading = false;
        foreach (var m in await _chat.RecentAsync(id)) Add(m);
        var pinned = await _chat.PinnedAsync(id);
        foreach (var i in Messages) i.IsPinned = pinned is not null && i.Id == pinned.Id;
        ViewerCount = _viewers.Count(id);
        UpdateViewerText();
    }

    private void Add(ChatMessage m)
    {
        if (Messages.Any(x => x.Id == m.Id)) return;
        var tz = TimeZoneInfo.Local;
        Messages.Add(new ChatItem
        {
            Id = m.Id, Author = m.AuthorName, Text = m.Text, IsHost = m.IsHost, ViewerId = m.ViewerId,
            Time = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(m.SentAtUtc, DateTimeKind.Utc), tz).ToString("HH:mm"),
            IsPinned = m.IsPinned,
        });
        while (Messages.Count > 300) Messages.RemoveAt(0);
    }

    partial void OnChatEnabledChanged(bool value) { if (!_loading) _ = SaveChatSettingsAsync(); }
    partial void OnSlowModeSecChanged(int value) { if (!_loading) _ = SaveChatSettingsAsync(); }

    private async Task SaveChatSettingsAsync()
    {
        if (EventId is not { } id || await _events.GetAsync(id) is not { } e) return;
        e.ChatEnabled = ChatEnabled;
        e.SlowModeSec = SlowModeSec;
        await _events.UpdateAsync(e); // pushes ChatSettings to guests (ChatService listens to EventChanged)
    }

    [RelayCommand]
    private async Task PostHostAsync()
    {
        if (EventId is not { } id) return;
        var r = await _chat.PostHostAsync(id, _settings.BusinessName ?? "Host", HostText);
        if (r.Ok) { HostText = ""; Error = null; } else { Error = r.Error; }
    }

    [RelayCommand]
    private async Task DeleteAsync(ChatItem item)
    {
        if (EventId is { } id) await _chat.DeleteAsync(id, item.Id);
    }

    [RelayCommand]
    private async Task PinAsync(ChatItem item)
    {
        if (EventId is { } id) await _chat.PinAsync(id, item.IsPinned ? null : item.Id);
    }

    [RelayCommand]
    private async Task MuteAsync(ChatItem item)
    {
        if (EventId is not { } id || item.ViewerId is null) return;
        var mute = !item.IsMuted;
        await _chat.MuteAsync(id, item.ViewerId, mute);
        foreach (var i in Messages.Where(x => x.ViewerId == item.ViewerId)) i.IsMuted = mute;
    }

    public Task FlushWatchTimeAsync(Guid eventId) => _viewers.FlushWatchTimeAsync(eventId);

    /// <summary>FR-MOD-05: TXT + CSV for the client keepsake; opens the folder.</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        if (EventId is not { } id || await _events.GetAsync(id) is not { } e) return;
        var dir = await ExportChatAsync(_store, _paths, e);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    public static async Task<string> ExportChatAsync(EngagementStore store, AppPaths paths, LiveEvent e)
    {
        var dir = paths.EventExportsDir(AppPaths.Folder(e.Id));
        Directory.CreateDirectory(dir);
        var msgs = await store.AllAsync(e.Id, includeDeleted: false);
        await File.WriteAllTextAsync(Path.Combine(dir, "chat.txt"), ReportExporter.ChatTxt(msgs, e), System.Text.Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(dir, "chat.csv"), ReportExporter.ChatCsv(msgs, e), new System.Text.UTF8Encoding(true));
        return dir;
    }
}
