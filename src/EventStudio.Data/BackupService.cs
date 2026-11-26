using System.IO.Compression;
using System.Text.Json;
using EventStudio.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EventStudio.Data;

public sealed record BackupManifest(string App, string Version, DateTime CreatedUtc, string Machine, bool IncludesRecordings);

/// <summary>
/// FR-OPS-03 backup/restore of database + settings + keys + certificates (+ optionally recordings) as one zip.
/// Restore is staged and applied on the next start, before the database is opened (the current data is kept as
/// <c>before-restore-*</c>). Note: secrets.bin is DPAPI-protected for this PC — on a different PC the links and
/// certificate must be regenerated (D-034).
/// </summary>
public sealed class BackupService(IDbContextFactory<EventStudioDbContext> dbFactory, AppPaths paths, ILogger<BackupService> logger)
{
    public const string ManifestName = "eventstudio-backup.json";
    private const string StagingDir = "restore-staging";

    public async Task<string> CreateAsync(string zipPath, bool includeRecordings, string appVersion, CancellationToken ct = default)
    {
        var tmpDb = Path.Combine(Path.GetTempPath(), $"es-backup-{Guid.NewGuid():N}.db");
        try
        {
            // Consistent snapshot while the app is running (WAL-safe).
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Database.ExecuteSqlAsync($"VACUUM INTO {tmpDb}", ct); // parameterised path
            }
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var manifest = new BackupManifest("EventStudio", appVersion, DateTime.UtcNow, Environment.MachineName, includeRecordings);
            await using (var s = zip.CreateEntry(ManifestName).Open()) await JsonSerializer.SerializeAsync(s, manifest, cancellationToken: ct);
            zip.CreateEntryFromFile(tmpDb, "eventstudio.db", CompressionLevel.Optimal);
            foreach (var f in new[] { paths.SettingsFile, paths.SecretsFile })
            {
                if (File.Exists(f)) zip.CreateEntryFromFile(f, Path.GetFileName(f));
            }
            AddTree(zip, paths.CertsDir, "certs");
            AddTree(zip, Path.Combine(paths.DataRoot, "assets"), "assets");
            if (Directory.Exists(paths.EventsDir))
            {
                foreach (var ev in Directory.EnumerateDirectories(paths.EventsDir))
                {
                    var name = Path.GetFileName(ev);
                    AddTree(zip, Path.Combine(ev, "assets"), $"events/{name}/assets");
                    if (!includeRecordings) continue;
                    AddTree(zip, Path.Combine(ev, "live"), $"events/{name}/live", CompressionLevel.NoCompression);
                    AddTree(zip, Path.Combine(ev, "master"), $"events/{name}/master", CompressionLevel.NoCompression);
                }
            }
            logger.LogInformation("Backup written to {Zip} (recordings: {Rec})", zipPath, includeRecordings);
            return zipPath;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(tmpDb); } catch (IOException) { }
        }
    }

    /// <summary>Checks the zip and extracts it to a staging folder; applied by <see cref="ApplyPendingRestore"/> on next start.</summary>
    public BackupManifest StageRestore(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("This file is not an EventStudio backup.");
        BackupManifest manifest;
        using (var s = entry.Open()) manifest = JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new InvalidDataException("The backup is damaged.");
        if (zip.GetEntry("eventstudio.db") is null) throw new InvalidDataException("The backup has no database.");

        var staging = Path.Combine(paths.DataRoot, StagingDir);
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            var target = Path.GetFullPath(Path.Combine(staging, e.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The backup contains an invalid path."); // zip-slip guard
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target, overwrite: true);
        }
        logger.LogInformation("Restore staged from {Zip} (created {Created:u} on {Machine})", zipPath, manifest.CreatedUtc, manifest.Machine);
        return manifest;
    }

    /// <summary>Call at startup before opening the database. Returns true if a restore was applied.</summary>
    public static bool ApplyPendingRestore(AppPaths paths)
    {
        var staging = Path.Combine(paths.DataRoot, StagingDir);
        if (!File.Exists(Path.Combine(staging, ManifestName))) return false;

        SqliteConnection.ClearAllPools();
        var keep = Path.Combine(paths.DataRoot, $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(keep);
        foreach (var f in new[] { paths.DatabaseFile, paths.DatabaseFile + "-wal", paths.DatabaseFile + "-shm", paths.SettingsFile, paths.SecretsFile })
        {
            if (File.Exists(f)) File.Move(f, Path.Combine(keep, Path.GetFileName(f)));
        }
        foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(staging, file);
            if (rel == ManifestName) continue;
            var target = Path.Combine(paths.DataRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        Directory.Delete(staging, recursive: true);
        return true;
    }

    private static void AddTree(ZipArchive zip, string dir, string prefix, CompressionLevel level = CompressionLevel.Optimal)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (f.EndsWith(".tmp", StringComparison.Ordinal) || f.EndsWith(".finalising.mp4", StringComparison.Ordinal)) continue;
            zip.CreateEntryFromFile(f, prefix + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/'), level);
        }
    }
}
