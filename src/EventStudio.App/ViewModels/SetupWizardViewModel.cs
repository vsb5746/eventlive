using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EventStudio.Core.Events;
using EventStudio.Core.Settings;
using EventStudio.Data;

namespace EventStudio.App.ViewModels;

public sealed record WizardStep(string Title, string Section);

/// <summary>
/// FR-SETUP first-run wizard (re-run from Settings). Steps follow §6.9; "Choose mode" shows All-in-One only until
/// Venue/Home Base arrive in M4, and Venue pairing (step 6) is skipped for the same reason.
/// </summary>
public sealed partial class SetupWizardViewModel(
    SettingsViewModel settingsVm,
    StudioViewModel studio,
    EventService events,
    AppSettings settings,
    SettingsStore store) : ObservableObject
{
    public IReadOnlyList<WizardStep> Steps { get; } =
    [
        new("1. Welcome", "Welcome"),
        new("2. Camera and sound", "Camera"),
        new("3. Encoder", "Encoder"),
        new("4. Internet access", "Internet"),
        new("5. Upload speed", "Upload"),
        new("6. Storage", "Storage"),
        new("7. Finish", "Finish"),
    ];

    public SettingsViewModel Settings { get; } = settingsVm;
    public StudioViewModel Studio { get; } = studio;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Current), nameof(IsFirst), nameof(IsLast))]
    [NotifyCanExecuteChangedFor(nameof(BackCommand), nameof(NextCommand))]
    public partial int StepIndex { get; set; }

    [ObservableProperty] public partial bool CreateTestEvent { get; set; } = true;

    partial void OnStepIndexChanged(int value)
    {
        if (Steps[value].Section == "Internet") _ = Settings.CheckWithoutChangesAsync();
    }

    public WizardStep Current => Steps[StepIndex];
    public bool IsFirst => StepIndex == 0;
    public bool IsLast => StepIndex == Steps.Count - 1;

    /// <summary>Closes the window: true = finished, false = skipped.</summary>
    public event Action<bool>? Done;

    private bool CanBack() => StepIndex > 0;
    private bool CanNext() => StepIndex < Steps.Count - 1;

    [RelayCommand(CanExecute = nameof(CanBack))]
    private void Back() => StepIndex--;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private async Task NextAsync()
    {
        // Persist what was entered so far (business name, domain, upload…) when leaving a settings step.
        if (Current.Section is "Welcome" or "Internet" or "Upload") await Settings.SaveCommand.ExecuteAsync(null);
        if (Settings.ErrorMessage is null) StepIndex++;
    }

    [RelayCommand]
    private async Task FinishAsync()
    {
        await Settings.SaveCommand.ExecuteAsync(null);
        if (Settings.ErrorMessage is not null) return;
        settings.SetupCompleted = true;
        store.Save(settings);
        if (CreateTestEvent)
        {
            await events.CreateAsync(new LiveEvent
            {
                Title = "Test event",
                Type = EventType.Other,
                StartsAtUtc = DateTime.UtcNow.AddMinutes(10),
                TimeZoneId = EventText.SystemIanaZoneId(),
                HostMessage = "A short test with friends or family before the first real event.",
            });
        }
        Done?.Invoke(true);
    }

    [RelayCommand]
    private void Skip()
    {
        settings.SetupCompleted = true;
        store.Save(settings);
        Done?.Invoke(false);
    }
}
