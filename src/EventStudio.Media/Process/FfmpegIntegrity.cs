using System.Security.Cryptography;

namespace EventStudio.Media.Process;

public enum IntegrityResult { Verified, NoPinnedHash, Mismatch, Missing }

/// <summary>
/// SEC-10: at startup, compare ffmpeg.exe with the SHA-256 recorded when it was packaged
/// (<c>SHA256</c> file next to it, written by tools/ffmpeg/get-ffmpeg.ps1: "ffmpeg.exe &lt;hex&gt;").
/// </summary>
public static class FfmpegIntegrity
{
    public static IntegrityResult Verify(string? ffmpegPath)
    {
        if (ffmpegPath is null || !File.Exists(ffmpegPath)) return IntegrityResult.Missing;
        var pinFile = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "SHA256");
        if (!File.Exists(pinFile)) return IntegrityResult.NoPinnedHash;

        var exeName = Path.GetFileName(ffmpegPath);
        var expected = File.ReadAllLines(pinFile)
            .Select(l => l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(p => p.Length == 2 && p[0].Equals(exeName, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1])
            .FirstOrDefault();
        if (expected is null) return IntegrityResult.NoPinnedHash;

        using var fs = File.OpenRead(ffmpegPath);
        var actual = Convert.ToHexStringLower(SHA256.HashData(fs));
        return string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase) ? IntegrityResult.Verified : IntegrityResult.Mismatch;
    }
}
