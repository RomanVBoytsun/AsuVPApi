using Microsoft.EntityFrameworkCore;

namespace AsuVPApi.Sample.Data;

public class TelemetryDbContext : DbContext
{
    public TelemetryDbContext(DbContextOptions<TelemetryDbContext> options) : base(options) { }
    public DbSet<TelemetryRecord> Telemetries => Set<TelemetryRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TelemetryRecord>()
            .HasIndex(x => new { x.MeterId, x.Timestamp });
    }
}