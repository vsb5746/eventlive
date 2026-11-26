using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using EventStudio.App.Services;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Data;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.ViewModels;

/// <summary>Main window: Events and Studio tabs.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public const int EventsTab = 0;
    public const int StudioTab = 1;

    private readonly EventService _events;
    private readonly LinkService _links;
    private readonly AppPaths _paths;
    private readonly ILogger<ShellViewModel> _logger;

    public ShellViewModel(StudioViewModel studio, EventsViewModel events, EventService eventService, LinkService links,
        AppPaths paths, ILogger<ShellViewModel> logger)
    {
        Studio = studio;
        Events = events;
        _events = eventService;
        _links = links;
        _paths = paths;
        _logger = logger;
        Events.OpenInStudio += id =>
        {
            Studio.Select(id);
            SelectedTab = StudioTab;
        };
    }

    public StudioViewModel Studio { get; }
    public EventsViewModel Events { get; }

    [ObservableProperty] public partial int SelectedTab { get; set; }

    public async Task InitializeAsync()
    {
        await Events.LoadAsync();
        await Studio.InitializeAsync();
        // FR-OPS-04: an event left Live (crash / closed while live) → go straight to Studio with Resume offered.
        if (Studio.InterruptedEvent is not null) SelectedTab = StudioTab;
    }

    /// <summary>
    /// Unattended end-to-end check: creates a test event, goes live, writes <c>selftest.json</c> (guest link) to the
    /// data folder, and optionally ends after <paramref name="endAfterSeconds"/>.
    /// </summary>
    public async Task RunSelfTestAsync(bool useCamera, int? endAfterSeconds)
    {
        var e = await _events.CreateAsync(new LiveEvent
        {
            Title = $"Self-test {DateTime.Now:yyyy-MM-dd HH:mm}",
            Type = EventType.Other,
            StartsAtUtc = DateTime.UtcNow,
            TimeZoneId = EventText.SystemIanaZoneId(),
            HostMessage = "This is an automatic EventStudio self-test.",
        });
        var access = (await _events.GetActiveAccessAsync(e.Id))!;
        var link = _events.LinkUrl(_links.BaseUrl, e, access);
        await Events.LoadAsync();
        await Studio.RefreshEventsAsync();
        Studio.Select(e.Id);
        Studio.UseSelfTestSource(useCamera);
        SelectedTab = StudioTab;

        await Studio.GoLiveCommand.ExecuteAsync(null);
        var localLink = link.Replace(new Uri(link).Authority, $"localhost:{new Uri(link).Port}", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(_paths.DataRoot, "selftest.json"), JsonSerializer.Serialize(new
        {
            eventId = e.Id,
            slug = e.Slug,
            guestUrl = link,
            localGuestUrl = localLink,
            live = Studio.IsLive,
            error = Studio.ErrorMessage,
        }));
        _logger.LogInformation("Self-test live: {Live}; link {Link}", Studio.IsLive, link);

        if (endAfterSeconds is { } secs && Studio.IsLive)
        {
            await Task.Delay(TimeSpan.FromSeconds(secs));
            await Studio.EndCoreAsync(confirm: false);
            Events.Filter = EventFilter.Past;
            await Events.LoadAsync();
            Events.SelectedRow = Events.Rows.FirstOrDefault(r => r.Event.Id == e.Id);
            SelectedTab = EventsTab;
            await File.WriteAllTextAsync(Path.Combine(_paths.DataRoot, "selftest-ended.json"), "{\"ended\":true}");
        }
    }
}
