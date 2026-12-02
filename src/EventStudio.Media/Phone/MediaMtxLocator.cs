namespace EventStudio.Media.Phone;

/// <summary>
/// Finds the bundled MediaMTX (D-050). Search order: explicit path → next to the app (<c>mediamtx\</c> sub-folder, as
/// laid out by the installer) → repo <c>tools/mediamtx</c> (dev) → PATH. Same layout as FFmpeg (SEC-10).
/// </summary>
public sealed class MediaMtxLocator(string? configuredPath = null)
{
    private static string ExeName => OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx";

    public string? Find()
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var p = Directory.Exists(configuredPath) ? Path.Combine(configuredPath, ExeName) : configuredPath;
            return File.Exists(p) ? p : null;
        }

        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[] { Path.Combine(baseDir, "mediamtx", ExeName), Path.Combine(baseDir, ExeName) })
        {
            if (File.Exists(candidate)) return candidate;
        }

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "mediamtx", ExeName);
            if (File.Exists(candidate)) return candidate;
        }

        foreach (var segment in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(segment.Trim(), ExeName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
