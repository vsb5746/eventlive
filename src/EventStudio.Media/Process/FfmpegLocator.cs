namespace EventStudio.Media.Process;

/// <summary>
/// Finds the bundled ffmpeg/ffprobe. Search order: explicit setting → next to the app
/// (<c>ffmpeg\</c> sub-folder, as laid out by the installer) → repo <c>tools/ffmpeg</c> (dev) → PATH.
/// </summary>
public sealed class FfmpegLocator
{
    private readonly string? _configuredPath;

    public FfmpegLocator(string? configuredPath = null) => _configuredPath = configuredPath;

    private static string ExeName(string tool) => OperatingSystem.IsWindows() ? tool + ".exe" : tool;

    public string? FindFfmpeg() => Find("ffmpeg");
    public string? FindFfprobe() => Find("ffprobe");

    public string RequireFfmpeg() =>
        FindFfmpeg() ?? throw new FileNotFoundException(
            "FFmpeg was not found. Reinstall EventStudio, or run tools\\ffmpeg\\get-ffmpeg.ps1 for a developer build.");

    private string? Find(string tool)
    {
        var exe = ExeName(tool);
        if (!string.IsNullOrWhiteSpace(_configuredPath))
        {
            var p = Directory.Exists(_configuredPath) ? Path.Combine(_configuredPath, exe) : _configuredPath;
            if (File.Exists(p) && Path.GetFileNameWithoutExtension(p).Equals(tool, StringComparison.OrdinalIgnoreCase)) return p;
            if (Directory.Exists(_configuredPath)) return null;
        }

        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDir, "ffmpeg", exe),
                     Path.Combine(baseDir, exe),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }

        // Dev: walk up to the repo root looking for tools/ffmpeg.
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "ffmpeg", exe);
            if (File.Exists(candidate)) return candidate;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(segment.Trim(), exe);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
