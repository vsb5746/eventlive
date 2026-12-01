using System.Windows;
using EventStudio.App.ViewModels;
using EventStudio.Core.Phone;
using Microsoft.Extensions.DependencyInjection;

namespace EventStudio.App.Services;

/// <summary>
/// FR-PHONE-04: the paired phone's Go Live / Be right back / End go through the Studio, so the PC screen always shows
/// the same state as the phone. Runs on the UI thread. Resolves the Studio lazily (the Studio depends on the web host).
/// </summary>
public sealed class PhoneCameraController(IServiceProvider services) : IPhoneCameraController
{
    private StudioViewModel Studio => services.GetRequiredService<StudioViewModel>();

    private static Task<string?> OnUi(Func<Task<string?>> action) =>
        Application.Current.Dispatcher.InvokeAsync(action).Task.Unwrap();

    public Task<string?> GoLiveAsync(Guid eventId, CancellationToken ct = default) => OnUi(() => Studio.GoLiveFromPhoneAsync(eventId));

    public Task<string?> SetPausedAsync(Guid eventId, bool paused, CancellationToken ct = default) =>
        OnUi(() => Studio.SetPausedFromPhoneAsync(eventId, paused));

    public Task<string?> EndAsync(Guid eventId, CancellationToken ct = default) => OnUi(() => Studio.EndFromPhoneAsync(eventId));
}
