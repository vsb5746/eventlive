using EventStudio.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Data.Tests;

/// <summary>A fresh data folder + migrated SQLite database per test.</summary>
public sealed class DataFixture
{
    public AppPaths Paths { get; }
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero));
    public IDbContextFactory<EventStudioDbContext> Db { get; }
    public EventService Events { get; }
    public SecretStore Secrets { get; }

    private DataFixture(AppPaths paths, IDbContextFactory<EventStudioDbContext> db, SecretStore secrets)
    {
        Paths = paths;
        Db = db;
        Secrets = secrets;
        Events = new EventService(db, secrets, paths, Time, NullLogger<EventService>.Instance);
    }

    public static async Task<DataFixture> CreateAsync()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-data").FullName);
        Directory.CreateDirectory(paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>()
            .UseSqlite(DatabaseSetup.ConnectionString(paths.DatabaseFile)).Options;
        var factory = new Factory(options);
        await DatabaseSetup.InitializeAsync(factory, paths.DatabaseFile, NullLogger.Instance);
        return new DataFixture(paths, factory, new SecretStore(paths.SecretsFile));
    }

    private sealed class Factory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
