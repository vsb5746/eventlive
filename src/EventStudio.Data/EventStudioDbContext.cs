using EventStudio.Core.Events;
using Microsoft.EntityFrameworkCore;

namespace EventStudio.Data;

public sealed class EventStudioDbContext(DbContextOptions<EventStudioDbContext> options) : DbContext(options)
{
    public DbSet<LiveEvent> Events => Set<LiveEvent>();
    public DbSet<EventAccess> EventAccess => Set<EventAccess>();
    public DbSet<StreamSession> StreamSessions => Set<StreamSession>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<Recording> Recordings => Set<Recording>();
    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();
    public DbSet<Viewer> Viewers => Set<Viewer>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<LiveEvent>(e =>
        {
            e.ToTable("Events");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Slug);
            e.HasIndex(x => x.State);
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Slug).HasMaxLength(64).IsRequired();
            e.Property(x => x.TimeZoneId).HasMaxLength(64);
            e.Property(x => x.AccentColor).HasMaxLength(16);
            e.Property(x => x.HostMessage).HasMaxLength(2000);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ReplayExpiry).HasConversion<string>().HasMaxLength(20);
        });
        b.Entity<EventAccess>(e =>
        {
            e.ToTable("EventAccess");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.EventId);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasOne<LiveEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StreamSession>(e =>
        {
            e.ToTable("StreamSessions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.EventId);
            e.HasOne<LiveEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Incident>(e =>
        {
            e.ToTable("Incidents");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.HasOne<StreamSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Recording>(e =>
        {
            e.ToTable("Recordings");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Path).IsUnique();
            e.Property(x => x.Location).HasConversion<string>().HasMaxLength(20);
            e.HasOne<LiveEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Viewer>(e =>
        {
            e.ToTable("Viewers");
            e.HasKey(x => new { x.EventId, x.Id });
            e.Property(x => x.Id).HasMaxLength(32);
            e.Property(x => x.DisplayName).HasMaxLength(40);
            e.Property(x => x.IpHash).HasMaxLength(64);
            e.Property(x => x.UserAgentFamily).HasMaxLength(40);
            e.HasOne<LiveEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade); // PRIV-03
        });
        b.Entity<ChatMessage>(e =>
        {
            e.ToTable("ChatMessages");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.EventId, x.Id });
            e.HasIndex(x => new { x.EventId, x.CloudId });
            e.Property(x => x.AuthorName).HasMaxLength(40);
            e.Property(x => x.Text).HasMaxLength(300);
            e.Property(x => x.ViewerId).HasMaxLength(32);
            e.HasOne<LiveEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade); // PRIV-03
        });
        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditLog");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.AtUtc);
        });

        // SQLite has no native DateTime; EF stores ISO-8601 text. Mark values read back as UTC (NFR-11).
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var prop in entity.GetProperties())
            {
                if (prop.ClrType == typeof(DateTime))
                    prop.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                        v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
                else if (prop.ClrType == typeof(DateTime?))
                    prop.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                        v => v.HasValue ? v.Value.ToUniversalTime() : v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v));
            }
        }
    }
}
