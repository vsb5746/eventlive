using System.Text;

namespace EventStudio.Core;

/// <summary>
/// Reads a file that FFmpeg may be replacing at the same moment (its playlists, D-069): opened with every sharing flag
/// and held open as briefly as possible, because Windows refuses FFmpeg's rename while anyone has the file open. Null
/// when the file is missing or busy right now — callers try again at their next pass. D-110: one copy of this, instead
/// of three that each caught different errors.
/// </summary>
public static class SharedFile
{
    public static byte[]? ReadAllBytes(string path)
    {
        try
        {
            using var fs = Open(path);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (Busy(ex))
        {
            return null;
        }
    }

    public static async Task<byte[]?> ReadAllBytesAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await using var fs = Open(path);
            using var ms = new MemoryStream();
            await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch (Exception ex) when (Busy(ex))
        {
            return null;
        }
    }

    public static string? ReadAllText(string path) => ReadAllBytes(path) is { } b ? Encoding.UTF8.GetString(b) : null;

    public static async Task<string?> ReadAllTextAsync(string path, CancellationToken ct = default) =>
        await ReadAllBytesAsync(path, ct).ConfigureAwait(false) is { } b ? Encoding.UTF8.GetString(b) : null;

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // FileNotFound and DirectoryNotFound are IOExceptions; UnauthorizedAccess is what Windows reports mid-replace.
    private static bool Busy(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
