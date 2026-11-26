using EventStudio.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EventStudio.Data;

public static class DatabaseSetup
{
    public static string ConnectionString(string dbFile) => new SqliteConnectionStringBuilder
    {
        DataSource = dbFile,
        Cache = SqliteCacheMode.Shared,
        Pooling = true,
    }.ToString();

    /// <summary>Registers the DbContext factory and data services.</summary>
    public static IServiceCollection AddEventStudioData(this IServiceCollection services, AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataRoot);
        services.AddDbContextFactory<EventStudioDbContext>(o => o.UseSqlite(ConnectionString(paths.DatabaseFile)));
        var secrets = new SecretStore(paths.SecretsFile);
        services.AddSingleton(secrets);
        services.AddSingleton<Core.Security.ISecretStore>(secrets);
        services.AddSingleton<EventService>();
        services.AddSingleton<EngagementStore>();
        services.AddSingleton<RetentionService>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<Core.Events.ILiveEventStore>(sp => sp.GetRequiredService<EventService>());
        return services;
    }

    /// <summary>
    /// Backs up the database before applying pending migrations (§14 upgrade), then migrates and enables WAL.
    /// </summary>
    public static async Task InitializeAsync(IDbContextFactory<EventStudioDbContext> factory, string dbFile, ILogger logger, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count > 0 && File.Exists(dbFile) && new FileInfo(dbFile).Length > 0)
        {
            var backup = $"{dbFile}.{DateTime.UtcNow:yyyyMMdd_HHmmss}.bak";
            SqliteConnection.ClearAllPools();
            File.Copy(dbFile, backup, overwrite: false);
            logger.LogInformation("Backed up database to {Backup} before migrations {Migrations}", backup, pending);
        }
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }
}

/// <summary>Used by <c>dotnet ef</c> at design time only.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<EventStudioDbContext>
{
    public EventStudioDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite("Data Source=design.db").Options);
}
