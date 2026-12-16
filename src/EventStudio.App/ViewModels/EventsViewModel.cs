using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.App.Services;
using EventStudio.App.Views;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Core.Settings;
using EventStudio.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace EventStudio.App.ViewModels;

/// <summary>Home / Events list + Event editor (§13 #1–2, FR-EVT-01…08).</summary>
public sealed partial class EventsViewModel(
    EventService events,
    EngagementStore engagement,
    EventStudio.Web.Engagement.ViewerTracker viewers,
    LinkService links,
    AppSettings settings,
    AppPaths paths,
    EventStudio.Media.Cloud.CloudMirror cloud,
    ILogger<EventsViewModel> logger) : ObservableObject
{
    public ObservableCollection<EventRow> Rows { get; } = [];
    public IReadOnlyList<EventFilter> Filters { get; } = [EventFilter.Upcoming, EventFilter.Live, EventFilter.Past, EventFilter.All];
    public IReadOnlyList<EventType> Types { get; } = Enum.GetValues<EventType>();
    public IReadOnlyList<KeyValuePair<ReplayExpiry, string>> Expiries { get; } =
    [
        new(ReplayExpiry.Days7, "7 days"), new(ReplayExpiry.Days30, "30 days"),
        new(ReplayExpiry.Days90, "90 days"), new(ReplayExpiry.Never, "forever"),
    ];
    public IReadOnlyList<string> TimeZones { get; } = EventEditor.CommonTimeZones;
    public IReadOnlyList<KeyValuePair<int, string>> SlowModes { get; } =
        [new(0, "Off"), new(5, "5 s"), new(10, "10 s"), new(30, "30 s"), new(60, "1 min")];

    /// <summary>FR-NET-06: suggested cap from the upload speed in Settings (Normal preset).</summary>
    public string CapSuggestion => settings.UploadMbps > 0
        ? $"Your upload ({settings.UploadMbps:0.#} Mbps) allows about {Core.Planning.CapacityPlanner.MaxViewers(settings.UploadMbps, Core.Media.QualityPresets.Normal)} viewers at Normal quality."
        : "Enter your upload speed in Settings to see a suggested limit.";

    [ObservableProperty] public partial EventFilter Filter { get; set; } = EventFilter.Upcoming;
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial EventRow? SelectedRow { get; set; }
    [ObservableProperty] public partial EventEditor? Editor { get; set; }
    [ObservableProperty] public partial string LinkUrl { get; set; } = "";
    [ObservableProperty] public partial ImageSource? QrImage { get; set; }
    [ObservableProperty] public partial ImageSource? CoverImage { get; set; }
    [ObservableProperty] public partial string PinText { get; set; } = "";
    [ObservableProperty] public partial string PinStatus { get; set; } = "No PIN — anyone with the link can watch.";
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial string RecordingsText { get; set; } = "";

    public bool HasSelection => Editor is { IsNew: false };
    public string LanNote => links.IsLanOnly
        ? "Links work on this Wi-Fi only until internet access (domain + HTTPS) is set up in Settings."
        : "";

    /// <summary>Raised when the operator wants to go live with the selected event.</summary>
    public event Action<Guid>? OpenInStudio;

    partial void OnFilterChanged(EventFilter value) => _ = LoadAsync();
    partial void OnSearchChanged(string value) => _ = LoadAsync();
    partial void OnEditorChanged(EventEditor? value) => OnPropertyChanged(nameof(HasSelection));

    partial void OnSelectedRowChanged(EventRow? value)
    {
        if (value is not null) _ = ShowAsync(value.Event);
    }

    public async Task LoadAsync()
    {
        var keep = SelectedRow?.Event.Id ?? Editor?.Id;
        var list = await events.ListAsync(Filter, Search);
        Rows.Clear();
        foreach (var e in list) Rows.Add(new EventRow(e));
        var again = Rows.FirstOrDefault(r => r.Event.Id == keep);
        if (again is not null) SelectedRow = again;
    }

    private async Task ShowAsync(LiveEvent e)
    {
        ErrorMessage = null;
        Message = null;
        Editor = EventEditor.From(e);
        var access = await events.GetActiveAccessAsync(e.Id);
        if (access is not null)
        {
            LinkUrl = events.LinkUrl(links.GuestBaseUrl, e, access);
            QrImage = ToImage(EventService.QrPng(LinkUrl, 8));
            var pin = events.PinFor(access);
            PinText = pin ?? "";
            PinStatus = access.HasPin ? "PIN is on — guests must enter it once." : "No PIN — anyone with the link can watch.";
        }
        var cover = e.CoverPath is null ? null : Path.Combine(paths.EventAssetsDir(e.Id), e.CoverPath);
        CoverImage = cover is not null && File.Exists(cover) ? LoadImage(cover) : null;

        var recs = await events.GetRecordingsAsync(e.Id);
        RecordingsText = recs.Count == 0
            ? (e.State is EventState.Ended or EventState.Archived ? "No recording found." : "")
            : string.Join("\n", recs.Select(r => $"{Path.GetFileName(r.Path)} — {r.SizeBytes / 1e9:0.00} GB" +
                                                   (r.DurationSec is { } d ? $", {TimeSpan.FromSeconds(d):h\\:mm\\:ss}" : "") +
                                                   (r.Finalized ? "" : " (not finalised)")));
    }

    // ---- create / save / duplicate / delete --------------------------------------------
    [RelayCommand]
    private void New()
    {
        SelectedRow = null;
        Editor = EventEditor.ForNew();
        LinkUrl = "";
        QrImage = null;
        CoverImage = null;
        PinText = "";
        PinStatus = "Optional: set a 4–8 digit PIN after saving.";
        RecordingsText = "";
        ErrorMessage = null;
        Message = "Fill in the details and press Save. A private link and QR code are created automatically.";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Editor is null) return;
        try
        {
            ErrorMessage = null;
            var draft = Editor.ToEvent();
            LiveEvent saved;
            if (Editor.IsNew)
            {
                saved = await events.CreateAsync(draft);
                Message = "Event created. Copy the invite and send it to your client.";
            }
            else
            {
                saved = await events.UpdateAsync(draft);
                Message = "Saved.";
            }
            Filter = saved.State is EventState.Live or EventState.Paused ? EventFilter.Live
                : saved.State is EventState.Ended or EventState.Archived ? EventFilter.Past : EventFilter.Upcoming;
            await LoadAsync();
            SelectedRow = Rows.FirstOrDefault(r => r.Event.Id == saved.Id);
            if (SelectedRow is null) await ShowAsync(saved);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DuplicateAsync()
    {
        if (Editor?.Id is not { } id) return;
        var copy = await events.DuplicateAsync(id);
        Filter = EventFilter.Upcoming;
        await LoadAsync();
        SelectedRow = Rows.FirstOrDefault(r => r.Event.Id == copy.Id);
        Message = "Duplicated. Change the date and title, then Save.";
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        // FR-EVT-08: type the title to confirm; recordings need an extra tick.
        var dialog = new ConfirmDeleteWindow(e.Title) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await events.DeleteAsync(e.Id, dialog.DeleteRecordings);
            var cloudDeleted = await cloud.DeleteEventAsync(e.Id); // D-065: its cloud copy too (if cloud delivery is set up)
            Editor = null;
            SelectedRow = null;
            LinkUrl = "";
            QrImage = null;
            await LoadAsync();
            Message = cloudDeleted || cloud.Origin is null
                ? $"\"{e.Title}\" was deleted."
                : $"\"{e.Title}\" was deleted on this PC. Its cloud copy could not be deleted now; it is removed automatically within 7 days.";
        }
        catch (InvalidOperationException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    // ---- link / QR / invite / PIN / cover -------------------------------------------------
    [RelayCommand]
    private void CopyLink()
    {
        if (LinkUrl.Length == 0) return;
        Clipboard.SetText(LinkUrl);
        Message = "Link copied.";
    }

    [RelayCommand]
    private async Task CopyInviteAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        var access = await events.GetActiveAccessAsync(e.Id);
        if (access is null) return;
        Clipboard.SetText(events.InviteText(e, access, links.GuestBaseUrl, settings.BusinessName));
        Message = "Invite copied — paste it into WhatsApp, SMS or email.";
    }

    [RelayCommand]
    private void OpenGuestPage()
    {
        if (LinkUrl.Length > 0) Process.Start(new ProcessStartInfo(LinkUrl) { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task SaveQrAsync()
    {
        if (SelectedRow?.Event is not { } e || LinkUrl.Length == 0) return;
        var file = await events.SaveQrAsync(e, LinkUrl);
        var dlg = new SaveFileDialog { FileName = $"{e.Slug}-qr.png", Filter = "PNG image|*.png" };
        if (dlg.ShowDialog() == true) File.Copy(file, dlg.FileName, overwrite: true);
        Message = "QR code saved — print it or add it to the invitation.";
    }

    [RelayCommand]
    private async Task RegenerateLinkAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        if (MessageBox.Show("Make a new link?\n\nThe old link stops working immediately — guests who already have it will need the new one.",
                "New link", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await events.RegenerateLinkAsync(e.Id);
        await ShowAsync(e);
        Message = "New link created. Send the new invite to your client.";
    }

    [RelayCommand]
    private async Task SetPinAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        var pin = PinText.Trim();
        if (!PinHasher.IsValidPin(pin))
        {
            ErrorMessage = "The PIN must be 4 to 8 digits.";
            return;
        }
        await events.SetPinAsync(e.Id, pin);
        await ShowAsync(e);
        Message = "PIN set. It's included when you Copy invite.";
    }

    [RelayCommand]
    private async Task RemovePinAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        await events.SetPinAsync(e.Id, null);
        await ShowAsync(e);
        Message = "PIN removed.";
    }

    [RelayCommand]
    private async Task ChooseCoverAsync()
    {
        if (SelectedRow?.Event is not { } e) return;
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.webp" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await events.SetCoverAsync(e.Id, dlg.FileName);
            var fresh = await events.GetAsync(e.Id);
            if (fresh is not null) await ShowAsync(fresh);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenRecordings()
    {
        if (Editor?.Id is not { } id) return;
        var dir = paths.EventMasterDir(id);
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    /// <summary>FR-EVT-09 post-event report (view + CSV / printable HTML) and FR-MOD-05 chat export.</summary>
    [RelayCommand]
    private async Task ReportAsync()
    {
        if (Editor?.Id is not { } id || await events.GetAsync(id) is not { } e) return;
        await viewers.FlushWatchTimeAsync(id);
        var report = await engagement.BuildReportAsync(id);
        if (report is null) return;
        new ReportWindow(report, e, async () =>
        {
            var dir = paths.EventExportsDir(AppPaths.Folder(id));
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "report.csv"), ReportExporter.Csv(report, e), new System.Text.UTF8Encoding(true));
            await File.WriteAllTextAsync(Path.Combine(dir, "report.html"), ReportExporter.Html(report, e, settings.BusinessName));
            await ModerationViewModel.ExportChatAsync(engagement, paths, e);
            return dir;
        }) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

    [RelayCommand]
    private void GoToStudio()
    {
        if (Editor?.Id is { } id) OpenInStudio?.Invoke(id);
    }

    private static BitmapImage ToImage(byte[] png)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(png);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private BitmapImage? LoadImage(string path)
    {
        try
        {
            return ToImage(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException)
        {
            logger.LogWarning(ex, "Could not load cover {Path}", path);
            return null;
        }
    }
}
