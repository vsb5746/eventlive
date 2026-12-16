using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.Data;
using EventStudio.Media;

namespace EventStudio.App.ViewModels;

/// <summary>Studio screen: pairing the phone camera and its status (FR-PHONE-01/05/06).</summary>
public sealed partial class StudioViewModel
{
    [ObservableProperty] public partial ImageSource? PhoneQr { get; set; }
    [ObservableProperty] public partial string? PhonePairUrl { get; set; }
    [ObservableProperty] public partial string? PhoneHint { get; set; }
    [ObservableProperty] public partial string PhoneStatus { get; set; } = StudioText.NoPhone;
    [ObservableProperty] public partial bool PhoneConnected { get; set; }

    /// <summary>Shows a single-use QR code (10 minutes) that opens the camera page on the phone, signed in to this event.</summary>
    [RelayCommand]
    private void PairPhone()
    {
        ClearError();
        var e = _live.LiveEventId is { } liveId ? StudioEvents.FirstOrDefault(x => x.Id == liveId) ?? SelectedEvent : SelectedEvent;
        if (e is null) { ReportError("Choose an event first.", "Pick the event in the list above, then press Pair phone."); return; }
        if (_web.Cameras is not { } cameras) { ReportError("The guest web server isn't running.", "Check Settings → Internet access, then try again."); return; }
        PhonePairUrl = $"{_links.BaseUrl}/camera/pair/{cameras.CreatePairingCode(e.Id)}";
        PhoneQr = ToImage(EventService.QrPng(PhonePairUrl, 6));
        PhoneHint = _links.IsLanOnly
            ? "⚠ Phones only allow the camera on secure https:// addresses. Set up your domain in Settings → Internet access first — " +
              "until then the phone shows how to fix it."
            : $"Scan with the phone's camera app within 10 minutes (works once). The phone streams to \"{e.Title}\" only.";
    }

    [RelayCommand]
    private void CopyPhonePairUrl()
    {
        if (!string.IsNullOrEmpty(PhonePairUrl)) Clipboard.SetText(PhonePairUrl);
        StatusMessage = "Pairing link copied — send it to the phone and open it there within 10 minutes (it works once).";
    }

    [RelayCommand]
    private void OpenPhonePairUrl()
    {
        if (!string.IsNullOrEmpty(PhonePairUrl)) Process.Start(new ProcessStartInfo(PhonePairUrl) { UseShellExecute = true });
    }

    /// <summary>FR-PHONE-06: the phone loses access at once; pair again to reconnect.</summary>
    [RelayCommand]
    private async Task DisconnectPhoneAsync()
    {
        var id = _live.LiveEventId ?? SelectedEvent?.Id;
        if (id is null || _web.Cameras is not { } cameras) return;
        await cameras.DisconnectAsync(id.Value);
        PhoneQr = null;
        PhonePairUrl = null;
        PhoneHint = null;
        StatusMessage = "Phone disconnected. Press \"Pair phone\" to connect a phone again.";
    }

    private void UpdatePhoneStatus()
    {
        var s = _phone.Status; // the phone on air (D-121)
        PhoneConnected = s.Connected;
        if (s.Connected)
        {
            PhoneQr = null; // paired: the QR has done its job
            PhoneHint = null;
        }
        PhoneStatus = StudioText.Phones(_phone.Feeds, _phone.UnavailableReason, IsLive);
        UpdatePhonePreview();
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
}
