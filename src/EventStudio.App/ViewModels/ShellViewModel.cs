using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows;
using EventStudio.App.Services;
using EventStudio.App.Views;
using EventStudio.Network.Acme;
using Microsoft.Extensions.DependencyInjection;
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
    public const int SettingsTab = 2;
    private readonly IServiceProvider _services;
    private readonly EventStudio.Web.Engagement.ChatService _chat;
    private readonly EngagementStore _engagement;
    private readonly EventStudio.Web.Engagement.ViewerTracker _viewers;

    private readonly EventService _events;
    private readonly LinkService _links;
    private readonly AppPaths _paths;
    private readonly ILogger<ShellViewModel> _logger;

    public ShellViewModel(StudioViewModel studio, EventsViewModel events, SettingsViewModel settings, EventService eventService,
        LinkService links, CertificateService certificates, IServiceProvider services, AppPaths paths,
        EventStudio.Web.Engagement.ChatService chat, EngagementStore engagement, EventStudio.Web.Engagement.ViewerTracker viewers,
        ILogger<ShellViewModel> logger)
    {
        _viewers = viewers;
        _chat = chat;
        _engagement = engagement;
        Studio = studio;
        Events = events;
        Settings = settings;
        _services = services;
        // FR-NET-09: alert the operator if a certificate request/renewal fails.
        certificates.StatusChanged += s =>
        {
            if (s.LastError is { } err)
            {
                Application.Current?.Dispatcher.BeginInvoke(() => Studio.ReportError("HTTPS certificate problem: " + err,
                    "Open Settings → Internet access, run the network checks, then press \"Get certificate now\"."));
            }
        };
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
    public SettingsViewModel Settings { get; }

    [ObservableProperty] public partial int SelectedTab { get; set; }

    /// <summary>Narrow window (small laptop screens): sidebar shows icons only.</summary>
    [ObservableProperty] public partial bool IsCompact { get; set; }

    public async Task InitializeAsync()
    {
        await Events.LoadAsync();
        await Studio.InitializeAsync();
        // FR-OPS-04: an event left Live (crash / closed while live) → go straight to Studio with Resume offered.
        if (Studio.InterruptedEvent is not null) SelectedTab = StudioTab;
    }

    /// <summary>FR-SETUP wizard (first launch, or Settings → "Run setup again").</summary>
    public async Task RunSetupWizardAsync(Window owner, int initialStep = 0)
    {
        var vm = _services.GetRequiredService<SetupWizardViewModel>();
        vm.StepIndex = Math.Clamp(initialStep, 0, vm.Steps.Count - 1);
        var window = new SetupWizardWindow(vm) { Owner = owner };
        window.ShowDialog();
        await Events.LoadAsync();
        await Studio.RefreshEventsAsync();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task RunSetupAgainAsync()
    {
        if (Application.Current?.MainWindow is { } w) await RunSetupWizardAsync(w);
    }

    /// <summary>
    /// Unattended end-to-end check: creates a test event, goes live, writes <c>selftest.json</c> (guest link) to the
    /// data folder, and optionally ends after <paramref name="endAfterSeconds"/>.
    /// </summary>
    /// <summary>
    /// Phone camera self-test (FR-PHONE): a test event, the phone source selected and a pairing link written to
    /// <c>selftest-phone.json</c>. The E2E script opens it in a browser with a fake camera, starts the camera and goes live
    /// from the phone page; the app reacts exactly as it does to a real phone.
    /// </summary>
    public async Task PreparePhoneSelfTestAsync(Services.WebHostController web)
    {
        var e = await _events.CreateAsync(new LiveEvent
        {
            Title = $"Phone self-test {DateTime.Now:yyyy-MM-dd HH:mm}",
            Type = EventType.Other,
            StartsAtUtc = DateTime.UtcNow,
            TimeZoneId = EventText.SystemIanaZoneId(),
            HostMessage = "This is an automatic EventStudio phone camera self-test.",
        });
        var access = (await _events.GetActiveAccessAsync(e.Id))!;
        var link = _events.LinkUrl(_links.BaseUrl, e, access);
        await Events.LoadAsync();
        await Studio.RefreshEventsAsync();
        Studio.Select(e.Id);
        Studio.UsePhoneSource();
        SelectedTab = StudioTab;
        Studio.PairPhoneCommand.Execute(null); // shows the QR like the operator would
        var code = web.Cameras?.CreatePairingCode(e.Id);
        string Local(string url) => url.Replace(new Uri(url).Authority, $"localhost:{new Uri(url).Port}", StringComparison.Ordinal);
        var lan = _links.LanBaseUrl;
        await File.WriteAllTextAsync(Path.Combine(_paths.DataRoot, "selftest-phone.json"), JsonSerializer.Serialize(new
        {
            eventId = e.Id,
            localPairUrl = code is null ? null : Local($"{lan}/camera/pair/{code}"),
            localGuestUrl = Local(link),
            error = code is null ? "web server not running" : null,
        }));
        _logger.LogInformation("Phone self-test ready for {Event}", e.Id);
    }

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
        Studio.SkipPreflight = true;
        SelectedTab = StudioTab;

        await Studio.GoLiveCommand.ExecuteAsync(null);
        if (Studio.IsLive) await _chat.PostHostAsync(e.Id, "Pure Heart Events", "Self-test: hello from the host!");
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
            // FR-EVT-09 / FR-MOD-05: export the report and chat like the operator would.
            await _viewers.FlushWatchTimeAsync(e.Id);
            var report = await _engagement.BuildReportAsync(e.Id);
            var ended = await _events.GetAsync(e.Id);
            if (report is not null && ended is not null)
            {
                var dir = _paths.EventExportsDir(AppPaths.Folder(e.Id));
                Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(Path.Combine(dir, "report.csv"), ReportExporter.Csv(report, ended));
                await ModerationViewModel.ExportChatAsync(_engagement, _paths, ended);
            }
            Events.Filter = EventFilter.Past;
            await Events.LoadAsync();
            Events.SelectedRow = Events.Rows.FirstOrDefault(r => r.Event.Id == e.Id);
            SelectedTab = EventsTab;
            await File.WriteAllTextAsync(Path.Combine(_paths.DataRoot, "selftest-ended.json"), "{\"ended\":true}");
            // Show the Settings page too, so the E2E run can screenshot every page.
            await Task.Delay(TimeSpan.FromSeconds(6));
            SelectedTab = SettingsTab;
            await File.WriteAllTextAsync(Path.Combine(_paths.DataRoot, "selftest-settings.json"), "{}");
        }
    }
}
