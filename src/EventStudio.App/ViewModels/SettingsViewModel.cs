using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.App.Services;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Core.Networking;
using EventStudio.Core.Planning;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Media;
using EventStudio.Network;
using EventStudio.Network.Acme;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.ViewModels;

/// <summary>A preset with the viewer cap for the entered upload speed (FR-NET-06, §9.4).</summary>
public sealed record CapacityRow(string Preset, string PerViewer, string Viewers);

/// <summary>
/// Settings (FR-SET subset for M1b) and the network part of the setup wizard: business name, domain + HTTPS
/// certificate (FR-NET-08/09), network checks (FR-NET-03/04), firewall (FR-NET-02), phone test (FR-NET-05),
/// upload speed → viewer cap (FR-NET-06/07).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly AppPaths _paths;
    private readonly WebHostController _web;
    private readonly CertificateService _certificates;
    private readonly NetworkCheckService _network;
    private readonly ReachabilityProbe _probe;
    private readonly LinkService _links;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private string? _phoneCode;
    private readonly BackupService _backup;
    private readonly DiagnosticsBundle _diagnostics;
    private readonly LiveSessionService _live;
    private readonly EventStudio.Core.Security.ISecretStore _secrets;
    private readonly EventStudio.Core.Updates.IAppUpdater _updater;

    public SettingsViewModel(AppSettings settings, SettingsStore store, AppPaths paths, WebHostController web,
        CertificateService certificates, NetworkCheckService network, ReachabilityProbe probe, LinkService links,
        BackupService backup, DiagnosticsBundle diagnostics, LiveSessionService live, EventStudio.Core.Security.ISecretStore secrets,
        EventStudio.Core.Updates.IAppUpdater updater, ILogger<SettingsViewModel> logger)
    {
        _updater = updater;
        _secrets = secrets;
        _backup = backup;
        _diagnostics = diagnostics;
        _live = live;
        _settings = settings;
        _store = store;
        _paths = paths;
        _web = web;
        _certificates = certificates;
        _network = network;
        _probe = probe;
        _links = links;
        _logger = logger;

        BusinessName = settings.BusinessName ?? AppSettings.DefaultBusinessName;
        Domain = settings.Domain ?? "";
        AcmeEmail = settings.AcmeEmail ?? "";
        AcmeStaging = settings.AcmeStaging;
        UploadMbps = settings.UploadMbps > 0 ? settings.UploadMbps.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "";
        WordFilter = string.Join(Environment.NewLine, settings.ChatWordFilter);
        CloudDelivery = settings.CloudDelivery;
        CloudUploadUrl = settings.CloudUploadUrl ?? "";
        CloudMediaUrl = settings.CloudMediaUrl ?? "";
        CloudLogsUrl = settings.CloudLogsUrl ?? "";
        ControlPageUrl = settings.ControlPageUrl ?? "";
        GuestSiteUrl = settings.GuestSiteUrl ?? "";
        AutoUpdate = settings.AutoUpdate;
        ShowUpdate(updater.Status);
        // The hourly check runs in the background: show what it found (only when the status changed, so an answer to
        // Update now stays until then).
        var updateTimer = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Background, (_, _) =>
        {
            if (!ReferenceEquals(updater.Status, _shownUpdate)) ShowUpdate(updater.Status);
        }, _ui);
        updateTimer.Start();
        UpdateCloudKeyText();
        UpdateLogo();
        HttpPort = settings.HttpPort;
        PublicHttpPort = settings.PublicHttpPort;
        PublicHttpsPort = settings.PublicHttpsPort;

        _certificates.StatusChanged += _ => _ui.BeginInvoke(UpdateCertificateText);
        _probe.Hit += OnProbeHit;
        UpdateCertificateText();
        UpdateCapacity();
        UpdateStorage();
        FirewallText = FirewallHelper.RuleExists(RelayExe is not null) ? "✅ EventStudio is allowed through Windows Firewall." : "⚠️ Not yet allowed through Windows Firewall.";
    }

    private static string? RelayExe => new EventStudio.Media.Phone.MediaMtxLocator().Find();

    // ---- business & links ----
    [ObservableProperty] public partial string BusinessName { get; set; }
    [ObservableProperty] public partial string Domain { get; set; }
    [ObservableProperty] public partial string AcmeEmail { get; set; }
    [ObservableProperty] public partial bool AcmeStaging { get; set; }
    [ObservableProperty] public partial int HttpPort { get; set; }
    [ObservableProperty] public partial int PublicHttpPort { get; set; }
    [ObservableProperty] public partial int PublicHttpsPort { get; set; }
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial string LinkBaseText { get; set; } = "";

    // ---- branding & chat (FR-WEB-11, FR-MOD-03) ----
    [ObservableProperty] public partial string WordFilter { get; set; } = "";
    [ObservableProperty] public partial ImageSource? LogoImage { get; set; }

    private string LogoDir => Path.Combine(_paths.DataRoot, "assets");

    private void UpdateLogo()
    {
        var file = _settings.LogoFile is { } f ? Path.Combine(LogoDir, f) : null;
        LogoImage = file is not null && File.Exists(file) ? ToImage(File.ReadAllBytes(file)) : null;
    }

    [RelayCommand]
    private async Task ChooseLogoAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.webp" };
        if (dlg.ShowDialog() != true) return;
        if (new FileInfo(dlg.FileName).Length > 1024 * 1024) { ErrorMessage = "Please choose a logo smaller than 1 MB."; return; }
        Directory.CreateDirectory(LogoDir);
        foreach (var old in Directory.EnumerateFiles(LogoDir, "logo.*")) File.Delete(old);
        var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant() == ".jpeg" ? ".jpg" : Path.GetExtension(dlg.FileName).ToLowerInvariant();
        File.Copy(dlg.FileName, Path.Combine(LogoDir, "logo" + ext));
        _settings.LogoFile = "logo" + ext;
        _store.Save(_settings);
        UpdateLogo();
        await RestartWebQuietlyAsync();
        Message = "Logo saved — it shows at the bottom of guest pages.";
    }

    [RelayCommand]
    private async Task RemoveLogoAsync()
    {
        _settings.LogoFile = null;
        _store.Save(_settings);
        UpdateLogo();
        await RestartWebQuietlyAsync();
    }

    private async Task RestartWebQuietlyAsync()
    {
        try { await _web.RestartAsync(); }
        catch (InvalidOperationException) { Message = "The logo appears on guest pages after the current live stream ends."; }
    }

    // ---- backup, restore, diagnostics (FR-OPS-02/03) ----
    [ObservableProperty] public partial bool BackupRecordings { get; set; }
    [ObservableProperty] public partial string BackupText { get; set; } = "";

    [RelayCommand]
    private async Task BackupAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"EventStudio-backup-{DateTime.Now:yyyy-MM-dd}.zip",
            Filter = "Backup|*.zip",
        };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        BackupText = "Creating backup…";
        try
        {
            var version = typeof(SettingsViewModel).Assembly.GetName().Version?.ToString() ?? "?";
            await Task.Run(() => _backup.CreateAsync(dlg.FileName, BackupRecordings, version));
            BackupText = $"✅ Backup saved: {dlg.FileName} ({new FileInfo(dlg.FileName).Length / 1e6:0} MB). Keep it on a USB drive or another computer.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "The backup could not be written: " + ex.Message;
            BackupText = "";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Restore()
    {
        if (_live.IsStreaming || _live.LiveEventId is not null)
        {
            ErrorMessage = "End the live stream before restoring a backup.";
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "EventStudio backup|*.zip" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var m = _backup.StageRestore(dlg.FileName);
            var ok = MessageBox.Show(
                $"Restore the backup from {m.CreatedUtc.ToLocalTime():d MMM yyyy h:mm tt}?\n\nEventStudio will close; open it again to finish. " +
                "Your current data is kept in a \"before-restore\" folder, just in case.",
                "Restore backup", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (ok == MessageBoxResult.OK) Application.Current.Shutdown();
        }
        catch (InvalidDataException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DiagnosticsAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"EventStudio-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            Filter = "Zip|*.zip",
        };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            await _diagnostics.CreateAsync(dlg.FileName);
            BackupText = "✅ Diagnostics saved: " + dlg.FileName + " — send this file to your support person. It contains no passwords, keys or guest details.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenLogs()
    {
        Directory.CreateDirectory(_paths.LogsDir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_paths.LogsDir) { UseShellExecute = true });
    }

    // ---- certificate ----
    [ObservableProperty] public partial string CertificateText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    // ---- network checks / firewall / phone test ----
    public ObservableCollection<NetworkCheck> Checks { get; } = [];
    [ObservableProperty] public partial string ManualInstructions { get; set; } = "";
    [ObservableProperty] public partial string FirewallText { get; set; } = "";
    [ObservableProperty] public partial string PhoneTestUrl { get; set; } = "";
    [ObservableProperty] public partial ImageSource? PhoneTestQr { get; set; }
    [ObservableProperty] public partial string PhoneTestResult { get; set; } = "";

    // ---- upload & capacity ----
    [ObservableProperty] public partial string UploadMbps { get; set; }
    public ObservableCollection<CapacityRow> Capacity { get; } = [];
    [ObservableProperty] public partial string RecommendedPreset { get; set; } = "";

    // ---- cloud delivery (D-065) ----
    [ObservableProperty] public partial bool CloudDelivery { get; set; }
    [ObservableProperty] public partial string CloudUploadUrl { get; set; } = "";
    [ObservableProperty] public partial string CloudMediaUrl { get; set; } = "";
    /// <summary>A new upload key to save; blank keeps the saved one.</summary>
    [ObservableProperty] public partial string CloudKey { get; set; } = "";
    [ObservableProperty] public partial string CloudKeyText { get; set; } = "";
    [ObservableProperty] public partial string CloudTestResult { get; set; } = "";
    /// <summary>D-079: the logs Worker; empty: no log copies in the cloud.</summary>
    [ObservableProperty] public partial string CloudLogsUrl { get; set; } = "";
    [ObservableProperty] public partial string GuestSiteUrl { get; set; } = "";
    [ObservableProperty] public partial string? GuestSiteTestResult { get; set; }
    [ObservableProperty] public partial string LogsTestResult { get; set; } = "";

    partial void OnCloudDeliveryChanged(bool value) => UpdateCapacity();

    private string SavedCloudKey => System.Text.Encoding.UTF8.GetString(_secrets.GetOrCreate(EventStudio.Media.Cloud.CloudMirror.UploadKeySecret, () => []));

    private void UpdateCloudKeyText() => CloudKeyText = SavedCloudKey.Length > 0
        ? "An upload key is saved. Paste a new one only to replace it."
        : "No upload key saved yet.";

    /// <summary>D-079: checks the logs Worker accepts the cloud upload key (nothing is written).</summary>
    [RelayCommand]
    private async Task TestLogsAsync()
    {
        var key = string.IsNullOrWhiteSpace(CloudKey) ? SavedCloudKey : CloudKey.Trim();
        if (!Core.Media.CloudDeliveryConfig.TryHttps(CloudLogsUrl, out var logs)) { LogsTestResult = "❌ The address must start with https://"; return; }
        if (key.Length == 0) { LogsTestResult = "❌ Paste the upload key above first."; return; }
        LogsTestResult = "Testing…";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(logs.AbsoluteUri.TrimEnd('/') + "/check"));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var r = await http.SendAsync(req);
            LogsTestResult = r.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "❌ The logs Worker refused the key: set its LOG_KEY secret to the same value as the upload key."
                : r.IsSuccessStatusCode ? "✅ Key accepted. Press Save settings: log copies start within a minute."
                : $"❌ The logs address answered {(int)r.StatusCode}. Check the address.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Log copies test failed");
            LogsTestResult = "❌ Could not reach the address: " + ex.Message;
        }
    }

    /// <summary>D-117: checks the guest site's Worker accepts the cloud upload key (nothing is changed).</summary>
    [RelayCommand]
    private async Task TestGuestSiteAsync()
    {
        var key = string.IsNullOrWhiteSpace(CloudKey) ? SavedCloudKey : CloudKey.Trim();
        if (EventStudio.Web.GuestSite.GuestSiteTarget.From(GuestSiteUrl, "x") is not { } site) { GuestSiteTestResult = "❌ The address must start with https://"; return; }
        if (key.Length == 0) { GuestSiteTestResult = "❌ Paste the upload key above first."; return; }
        GuestSiteTestResult = "Testing…";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(site.SiteUrl, "/pc/check"));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var r = await http.SendAsync(req);
            GuestSiteTestResult = r.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "❌ The guest site refused the key: set its PC_KEY secret to the same value as the upload key."
                : r.IsSuccessStatusCode ? "✅ Key accepted. Press Save settings: events are published within seconds and new links point there."
                : $"❌ The guest site answered {(int)r.StatusCode}. Check the address.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Guest site test failed");
            GuestSiteTestResult = "❌ Could not reach the address: " + ex.Message;
        }
    }

    // ---- updates (D-139) ----
    [ObservableProperty] public partial bool AutoUpdate { get; set; }
    [ObservableProperty] public partial string UpdateText { get; set; } = "";

    /// <summary>Saved at once (no Save needed): the automatic update runs only in the first minutes after start.</summary>
    partial void OnAutoUpdateChanged(bool value)
    {
        if (_settings.AutoUpdate == value) return;
        _settings.AutoUpdate = value;
        _store.Save(_settings);
        _logger.LogInformation("Automatic updates turned {State}", value ? "on" : "off");
    }

    private EventStudio.Core.Updates.UpdateStatus? _shownUpdate;

    private void ShowUpdate(EventStudio.Core.Updates.UpdateStatus s)
    {
        _shownUpdate = s;
        UpdateText = $"This PC has EventStudio {s.Current}." + (string.IsNullOrEmpty(s.Message) ? "" : " " + s.Message);
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        UpdateText = "Checking for updates…";
        ShowUpdate(await _updater.CheckAsync());
    }

    [RelayCommand]
    private async Task UpdateNowAsync()
    {
        if (MessageBox.Show("EventStudio closes, installs the new version and opens again in about a minute.\n\nUpdate now?",
                "EventStudio", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        UpdateText = "Getting the update ready (the download can take a few minutes)…";
        var r = await _updater.UpdateNowAsync();
        _logger.LogInformation("Settings Update now: {Started} {Message}", r.Started ? "started" : "not started", r.Message);
        UpdateText = (r.Started ? "✅ " : "❌ ") + r.Message;
        _shownUpdate = _updater.Status;
    }

    // ---- control page (D-090) ----
    /// <summary>The control page's address, e.g. https://control.mayilabel.com; empty: off.</summary>
    [ObservableProperty] public partial string ControlPageUrl { get; set; } = "";
    /// <summary>A new sign-in PIN for the control page (6–8 digits); never saved here.</summary>
    [ObservableProperty] public partial string ControlPin { get; set; } = "";
    [ObservableProperty] public partial string ControlResult { get; set; } = "";

    /// <summary>Copies the control key, for the control Worker's CONTROL_KEY secret.</summary>
    [RelayCommand]
    private void CopyControlKey()
    {
        System.Windows.Clipboard.SetText(EventStudio.Web.Host.ControlEndpoints.Key(_secrets));
        ControlResult = "Control key copied. Paste it as the CONTROL_KEY secret of the control Worker, then press Test.";
    }

    /// <summary>Makes a new control key: the old one stops working on this PC at once.</summary>
    [RelayCommand]
    private void NewControlKey()
    {
        System.Windows.Clipboard.SetText(EventStudio.Web.Host.ControlEndpoints.NewKey(_secrets));
        _logger.LogInformation("Control page: new control key made");
        ControlResult = "New control key made and copied. Set it as CONTROL_KEY on the control Worker: until then the control page can't reach this PC.";
    }

    /// <summary>Checks the control Worker answers and has the same control key.</summary>
    [RelayCommand]
    private async Task TestControlAsync() =>
        ControlResult = await ControlCallAsync(HttpMethod.Get, "/api/check", null, "✅ The control page has the same key as this PC.");

    /// <summary>Sets the control page's sign-in PIN. Signs out every phone signed in to it.</summary>
    [RelayCommand]
    private async Task SetControlPinAsync()
    {
        var pin = ControlPin.Trim();
        if (pin.Length is < 6 or > 8 || !pin.All(char.IsAsciiDigit)) { ControlResult = "❌ The control page PIN must be 6–8 digits."; return; }
        ControlResult = await ControlCallAsync(HttpMethod.Post, "/api/pin", System.Text.Json.JsonSerializer.Serialize(new { pin }),
            "✅ PIN set. Phones signed in to the control page were signed out; sign in again with the new PIN.");
        if (ControlResult.StartsWith('✅')) { ControlPin = ""; _logger.LogInformation("Control page: sign-in PIN changed"); }
    }

    private async Task<string> ControlCallAsync(HttpMethod method, string path, string? json, string ok)
    {
        if (!Core.Media.CloudDeliveryConfig.TryHttps(ControlPageUrl, out var url)) return "❌ The control page address must start with https://";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var req = new HttpRequestMessage(method, new Uri(url.AbsoluteUri.TrimEnd('/') + path));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", EventStudio.Web.Host.ControlEndpoints.Key(_secrets));
            if (json is not null) req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var r = await http.SendAsync(req);
            return r.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "❌ The control page refused this PC's key: press Copy control key and set it as CONTROL_KEY on the control Worker."
                : r.IsSuccessStatusCode ? ok : $"❌ The control page answered {(int)r.StatusCode}. Check the address.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Control page call failed");
            return "❌ Could not reach the control page: " + ex.Message;
        }
    }

    /// <summary>Checks the upload address accepts the key and the media address answers (no files are written).</summary>
    [RelayCommand]
    private async Task TestCloudAsync()
    {
        var key = string.IsNullOrWhiteSpace(CloudKey) ? SavedCloudKey : CloudKey.Trim();
        if (!Core.Media.CloudDeliveryConfig.TryHttps(CloudUploadUrl, out var upload) || !Core.Media.CloudDeliveryConfig.TryHttps(CloudMediaUrl, out var media))
        {
            CloudTestResult = "❌ Both addresses must start with https://";
            return;
        }
        if (key.Length == 0)
        {
            CloudTestResult = "❌ Paste the upload key first.";
            return;
        }
        CloudTestResult = "Testing…";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(upload.AbsoluteUri.TrimEnd('/') + "/check"));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var r = await http.SendAsync(req);
            if (r.StatusCode == System.Net.HttpStatusCode.Unauthorized) { CloudTestResult = "❌ The upload address refused the key. Check the key."; return; }
            if (!r.IsSuccessStatusCode) { CloudTestResult = $"❌ The upload address answered {(int)r.StatusCode}. Check the address."; return; }
            using var m = await http.GetAsync(media); // any answer (usually 404 for the bare address) means it is reachable over HTTPS
            CloudTestResult = "✅ Upload key accepted and the media address is reachable. Press Save settings, then go live as usual.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Cloud delivery test failed");
            CloudTestResult = "❌ Could not reach the addresses: " + ex.Message;
        }
    }

    // ---- storage ----
    [ObservableProperty] public partial string StorageText { get; set; } = "";

    partial void OnUploadMbpsChanged(string value) => UpdateCapacity();

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        var domain = NormaliseDomain(Domain);
        if (domain is not null && Uri.CheckHostName(domain) != UriHostNameType.Dns)
        {
            ErrorMessage = "The domain should look like events.pureheartevents.com.au (no http://, no slashes).";
            return;
        }
        if (domain is not null && System.Net.IPAddress.TryParse(domain, out _))
        {
            ErrorMessage = "Please enter a domain name, not an IP address — HTTPS certificates need a domain (FR-NET-08).";
            return;
        }
        if (!string.IsNullOrWhiteSpace(AcmeEmail) && !AcmeEmail.Contains('@'))
        {
            ErrorMessage = "The email address doesn't look right.";
            return;
        }
        if (!TryUpload(out var upload))
        {
            ErrorMessage = "Upload speed must be a number in Mbps, e.g. 20.";
            return;
        }
        if (CloudDelivery && (!Core.Media.CloudDeliveryConfig.TryHttps(CloudUploadUrl, out _) || !Core.Media.CloudDeliveryConfig.TryHttps(CloudMediaUrl, out _)))
        {
            ErrorMessage = "Cloud delivery: both addresses must start with https://";
            return;
        }
        if (!string.IsNullOrWhiteSpace(CloudLogsUrl) && !Core.Media.CloudDeliveryConfig.TryHttps(CloudLogsUrl, out _))
        {
            ErrorMessage = "Log copies: the address must start with https://";
            return;
        }
        if (!string.IsNullOrWhiteSpace(GuestSiteUrl) && !Core.Media.CloudDeliveryConfig.TryHttps(GuestSiteUrl, out _))
        {
            ErrorMessage = "Guest site: the address must start with https://";
            return;
        }
        if (!string.IsNullOrWhiteSpace(ControlPageUrl) && !Core.Media.CloudDeliveryConfig.TryHttps(ControlPageUrl, out _))
        {
            ErrorMessage = "Control page: the address must start with https://";
            return;
        }
        if (CloudDelivery && string.IsNullOrWhiteSpace(CloudKey) && SavedCloudKey.Length == 0)
        {
            ErrorMessage = "Cloud delivery: paste the upload key.";
            return;
        }

        var networkChanged = domain != _settings.Domain || HttpPort != _settings.HttpPort || PublicHttpPort != _settings.PublicHttpPort
                             || PublicHttpsPort != _settings.PublicHttpsPort || AcmeStaging != _settings.AcmeStaging
                             || BusinessName.Trim() != (_settings.BusinessName ?? "");
        _settings.BusinessName = string.IsNullOrWhiteSpace(BusinessName) ? null : BusinessName.Trim();
        _settings.Domain = domain;
        _settings.AcmeEmail = string.IsNullOrWhiteSpace(AcmeEmail) ? null : AcmeEmail.Trim();
        _settings.AcmeStaging = AcmeStaging;
        _settings.UploadMbps = upload;
        _settings.CloudDelivery = CloudDelivery;
        _settings.CloudUploadUrl = string.IsNullOrWhiteSpace(CloudUploadUrl) ? null : CloudUploadUrl.Trim();
        _settings.CloudMediaUrl = string.IsNullOrWhiteSpace(CloudMediaUrl) ? null : CloudMediaUrl.Trim();
        _settings.CloudLogsUrl = string.IsNullOrWhiteSpace(CloudLogsUrl) ? null : CloudLogsUrl.Trim();
        _settings.ControlPageUrl = string.IsNullOrWhiteSpace(ControlPageUrl) ? null : ControlPageUrl.Trim();
        _settings.GuestSiteUrl = string.IsNullOrWhiteSpace(GuestSiteUrl) ? null : GuestSiteUrl.Trim();
        if (!string.IsNullOrWhiteSpace(CloudKey))
        {
            _secrets.Set(EventStudio.Media.Cloud.CloudMirror.UploadKeySecret, System.Text.Encoding.UTF8.GetBytes(CloudKey.Trim()));
            CloudKey = "";
        }
        UpdateCloudKeyText();
        _settings.ChatWordFilter = WordFilter.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _settings.HttpPort = HttpPort;
        _settings.PublicHttpPort = PublicHttpPort;
        _settings.PublicHttpsPort = PublicHttpsPort;
        _store.Save(_settings);
        Domain = domain ?? "";

        if (networkChanged)
        {
            try
            {
                IsBusy = true;
                await _web.RestartAsync();
                if (_web.LastError is { } err) ErrorMessage = err + " What to do: close the other program or change the ports below.";
            }
            catch (InvalidOperationException ex)
            {
                ErrorMessage = ex.Message;
                return;
            }
            finally
            {
                IsBusy = false;
            }
        }
        UpdateCertificateText();
        Message = domain is null
            ? "Saved. Guest links work on this Wi-Fi only until a domain is set."
            : "Saved. Next: run the network checks, then press \"Get certificate now\".";
    }

    [RelayCommand]
    private async Task GetCertificateAsync()
    {
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(_settings.Domain))
        {
            ErrorMessage = "Enter your domain and press Save first.";
            return;
        }
        IsBusy = true;
        CertificateText = "Requesting a certificate from Let's Encrypt… (up to a minute)";
        try
        {
            var ok = await _certificates.EnsureAsync(force: true, CancellationToken.None);
            Message = ok ? "Certificate installed. Guest links now use https://" + _settings.Domain : null;
            if (!ok) ErrorMessage = _certificates.Status.LastError;
        }
        finally
        {
            IsBusy = false;
            UpdateCertificateText();
        }
    }

    /// <summary>Button: run the checks and try automatic port forwarding (FR-NET-03).</summary>
    [RelayCommand]
    private Task RunChecksAsync() => RunChecksCoreAsync(mapPorts: true);

    /// <summary>Read-only checks (no router changes) — run automatically when the wizard reaches the Internet step.</summary>
    public Task CheckWithoutChangesAsync() => Checks.Count == 0 ? RunChecksCoreAsync(mapPorts: false) : Task.CompletedTask;

    private async Task RunChecksCoreAsync(bool mapPorts)
    {
        IsBusy = true;
        Checks.Clear();
        try
        {
            var ports = new List<int> { _settings.PublicHttpPort, _settings.PublicHttpsPort };
            var report = await _network.RunAsync(_settings.Domain, ports, mapPorts, CancellationToken.None,
                phoneMediaPort: new EventStudio.Media.Phone.MediaMtxOptions().MediaPort); // phones on mobile data (D-050)
            foreach (var c in report.Checks) Checks.Add(c);
            ManualInstructions = report.UpnpAvailable && report.PortsMapped ? "" : report.ManualInstructions;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or HttpRequestException)
        {
            _logger.LogWarning(ex, "Network checks failed");
            Checks.Add(new NetworkCheck("Network checks", CheckLevel.Problem, "The checks could not run: " + ex.Message, "Check the PC is online and try again."));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void AllowFirewall()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "EventStudio.exe");
        var ok = FirewallHelper.AddRule([_settings.HttpPort, _settings.PublicHttpPort, _settings.PublicHttpsPort], exe, RelayExe);
        FirewallText = ok && FirewallHelper.RuleExists(RelayExe is not null)
            ? "✅ EventStudio is allowed through Windows Firewall."
            : "⚠️ Not allowed — Windows asked for permission and it was not given. Press the button again and choose Yes.";
    }

    /// <summary>FR-NET-05: open this on a phone with Wi-Fi OFF; the app shows ✅ when it arrives.</summary>
    [RelayCommand]
    private void StartPhoneTest()
    {
        _phoneCode = _probe.NewCode();
        PhoneTestUrl = _links.BaseUrl + "/reach/" + _phoneCode;
        PhoneTestQr = ToImage(EventService.QrPng(PhoneTestUrl, 6));
        PhoneTestResult = _links.IsLanOnly
            ? "Waiting… (No domain yet: this only proves phones on your Wi-Fi can connect.)"
            : "Waiting… Turn Wi-Fi OFF on your phone, then scan the code or open the link.";
    }

    private void OnProbeHit(ReachabilityHit hit)
    {
        if (hit.Code != _phoneCode) return;
        _ui.BeginInvoke(() => PhoneTestResult = hit.FromLocalNetwork
            ? $"Reached from your own network ({hit.RemoteIp}). Turn Wi-Fi OFF on the phone and try again to test from the internet."
            : $"✅ Success — a phone on the internet reached EventStudio ({(hit.IsHttps ? "secure HTTPS" : "HTTP")}).");
    }

    private void UpdateCertificateText()
    {
        var s = _certificates.Status;
        LinkBaseText = "Guest links start with: " + _links.GuestBaseUrl;
        if (string.IsNullOrWhiteSpace(_settings.Domain))
        {
            CertificateText = "No domain set — no certificate needed yet.";
            return;
        }
        var cert = _certificates.Current;
        CertificateText = cert is null
            ? "No certificate yet." + (s.LastError is { } e ? " Last attempt failed: " + e : "")
            : $"✅ Certificate for {_settings.Domain} valid until {cert.NotAfter:d MMM yyyy}{(_settings.AcmeStaging ? " (TEST certificate — browsers will warn)" : "")}. Renews automatically." +
              (s.LastError is { } e2 ? " ⚠️ Last renewal attempt failed: " + e2 : "");
    }

    private void UpdateCapacity()
    {
        Capacity.Clear();
        if (!TryUpload(out var mbps) || mbps <= 0)
        {
            RecommendedPreset = "Enter your upload speed (from your NBN plan or a speed test) to see how many guests can watch.";
            return;
        }
        foreach (var p in QualityPresets.All)
        {
            Capacity.Add(new CapacityRow(p.Label, $"{p.PerViewerMbps:0.##} Mbps", CapacityPlanner.MaxViewers(mbps, p).ToString(System.Globalization.CultureInfo.CurrentCulture)));
        }
        var normal = CapacityPlanner.MaxViewers(mbps, QualityPresets.Normal);
        if (CloudDelivery)
        {
            // D-065: one upload serves everyone; the PC only needs room for a single copy.
            RecommendedPreset = mbps * CapacityPlanner.UsableUploadFraction >= QualityPresets.Strong.PerViewerMbps
                ? "Cloud delivery is on: guests download from the cloud, so any number can watch. Your upload easily carries one copy, even at Strong (1080p)."
                : "Cloud delivery is on: guests download from the cloud, so any number can watch. Your upload carries one copy at Normal (720p).";
            return;
        }
        RecommendedPreset = normal >= 10
            ? $"Recommended: Normal (720p) — up to {normal} viewers at once."
            : $"Recommended: Weak (480p) — up to {CapacityPlanner.MaxViewers(mbps, QualityPresets.Weak)} viewers. A faster upload plan allows more.";
    }

    private void UpdateStorage()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_paths.DataRoot)!);
            var freeGb = drive.AvailableFreeSpace / 1e9;
            var hours = freeGb / 4.9; // §9.5: ~4.9 GB per hour (Normal live + master)
            StorageText = $"Recordings are saved in {_paths.DataRoot}. Free space: {freeGb:0} GB (about {hours:0} hours of events)." +
                          (freeGb < 10 ? " ⚠️ Less than 10 GB free (NFR-05) — free up space or use another drive." : "");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            StorageText = "Recordings are saved in " + _paths.DataRoot;
        }
    }

    private bool TryUpload(out double mbps)
    {
        mbps = 0;
        if (string.IsNullOrWhiteSpace(UploadMbps)) return true;
        return double.TryParse(UploadMbps.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mbps) && mbps >= 0;
    }

    private static string? NormaliseDomain(string? d)
    {
        if (string.IsNullOrWhiteSpace(d)) return null;
        d = d.Trim().ToLowerInvariant();
        if (d.StartsWith("https://", StringComparison.Ordinal)) d = d[8..];
        if (d.StartsWith("http://", StringComparison.Ordinal)) d = d[7..];
        return d.TrimEnd('/');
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

    public void CopyToClipboard(string text) => Clipboard.SetText(text);
}
