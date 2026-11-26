namespace EventStudio.Core;

/// <summary>
/// Data folder layout (§10.4). Default root is %ProgramData%\EventStudio; the
/// operator may move it to another drive (FR-SETUP step 8, NFR-05).
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? dataRoot = null)
    {
        DataRoot = string.IsNullOrWhiteSpace(dataRoot) ? DefaultDataRoot : Path.GetFullPath(dataRoot);
    }

    public static string DefaultDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EventStudio");

    public string DataRoot { get; }
    public string DatabaseFile => Path.Combine(DataRoot, "eventstudio.db");
    public string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public string SecretsFile => Path.Combine(DataRoot, "secrets.bin");
    public string CertsDir => Path.Combine(DataRoot, "certs");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string EventsDir => Path.Combine(DataRoot, "events");

    public string EventDir(string eventId) => Path.Combine(EventsDir, SafeId(eventId));
    public string EventLiveDir(string eventId) => Path.Combine(EventDir(eventId), "live");
    public string EventMasterDir(string eventId) => Path.Combine(EventDir(eventId), "master");
    public string EventAssetsDir(string eventId) => Path.Combine(EventDir(eventId), "assets");
    public string EventExportsDir(string eventId) => Path.Combine(EventDir(eventId), "exports");

    /// <summary>Event ids become folder names; reject anything that could escape the events folder.</summary>
    public static string SafeId(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 64 ||
            !eventId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new ArgumentException($"Invalid event id '{eventId}'.", nameof(eventId));
        }
        return eventId;
    }
}
