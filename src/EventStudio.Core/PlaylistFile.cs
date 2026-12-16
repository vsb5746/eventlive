using System.Collections.Concurrent;

namespace EventStudio.Core;

/// <summary>
/// D-115: the one reader of FFmpeg's live playlists for the whole app (cloud upload, guests, the restart checks). The
/// file is opened only when its time or size changed, once for everyone, because every open is a chance to make
/// FFmpeg's rename fail on Windows (D-069; seen on the 720p copy in 0.18.8). Unchanged, the same string comes back, so
/// callers can tell "no change" with <see cref="object.ReferenceEquals"/>. Null when missing or busy (try again later).
/// </summary>
public static class PlaylistFile
{
    private static readonly ConcurrentDictionary<string, (DateTime Written, long Length, string Text)> Entries =
        new(StringComparer.OrdinalIgnoreCase);

    public static string? Read(string path) => Cached(path, out var info) ?? Store(path, info, SharedFile.ReadAllText(path));

    public static async Task<string?> ReadAsync(string path, CancellationToken ct = default) =>
        Cached(path, out var info) ?? Store(path, info, await SharedFile.ReadAllTextAsync(path, ct).ConfigureAwait(false));

    private static string? Cached(string path, out FileInfo info)
    {
        info = new FileInfo(path);
        return info.Exists && Entries.TryGetValue(path, out var e) && e.Written == info.LastWriteTimeUtc && e.Length == info.Length ? e.Text : null;
    }

    private static string? Store(string path, FileInfo info, string? text)
    {
        if (text is null || !info.Exists) return text;
        // The time/size seen before reading: if FFmpeg replaced the file meanwhile, the next call reads it again.
        Entries[path] = (info.LastWriteTimeUtc, info.Length, text);
        if (Entries.Count > 32) foreach (var k in Entries.Keys.Where(k => k != path)) Entries.TryRemove(k, out _);
        return text;
    }
}
