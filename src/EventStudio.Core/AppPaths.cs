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

    /// <summary>
    /// D-041: the shared %ProgramData% folder when this user can write there (normal case, including per-user installs,
    /// since Windows lets users create folders in %ProgramData%); otherwise %LocalAppData%\EventStudio.
    /// </summary>
    public static string ResolveDefaultDataRoot(Func<string, bool>? canWrite = null)
    {
        canWrite ??= CanWrite;
        if (canWrite(DefaultDataRoot)) return DefaultDataRoot;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EventStudio");
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public string DataRoot { get; }
    public string DatabaseFile => Path.Combine(DataRoot, "eventstudio.db");
    public string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public string SecretsFile => Path.Combine(DataRoot, "secrets.bin");
    public string CertsDir => Path.Combine(DataRoot, "certs");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string EventsDir => Path.Combine(DataRoot, "events");

    /// <summary>Folder name for an event id (32 hex chars).</summary>
    public static string Folder(Guid eventId) => eventId.ToString("N");

    public string EventDir(Guid eventId) => EventDir(Folder(eventId));
    public string EventLiveDir(Guid eventId) => EventLiveDir(Folder(eventId));
    public string EventMasterDir(Guid eventId) => EventMasterDir(Folder(eventId));
    public string EventAssetsDir(Guid eventId) => EventAssetsDir(Folder(eventId));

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
