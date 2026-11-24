using AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Data;

public class DeviceDbContext : AppDbContext
{
    public DeviceDbContext(DbContextOptions<DeviceDbContext> options) : base(options) { }

    public DbSet<SystemConfiguration> SystemConfigurations => Set<SystemConfiguration>();
    public DbSet<DetectorHistory> DetectorHistory => Set<DetectorHistory>();
    public DbSet<AlarmHistory> AlarmHistory => Set<AlarmHistory>();
    public DbSet<EmergencyStopHistory> EmergencyStopHistory => Set<EmergencyStopHistory>();
    public DbSet<Animal> Animals => Set<Animal>();
    public DbSet<SystemNote> SystemNotes => Set<SystemNote>();
    public DbSet<BehaviorNote> BehaviorNotes => Set<BehaviorNote>();
    public DbSet<EventLoadRun> EventLoadRuns => Set<EventLoadRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SystemConfiguration>().ToTable("SystemConfiguration");
        modelBuilder.Entity<DetectorHistory>().ToTable("DetectorHistory");
        modelBuilder.Entity<AlarmHistory>().ToTable("AlarmHistory");

        modelBuilder.Entity<EmergencyStopHistory>(e =>
        {
            e.ToTable("EmergencyStopHistory");
            e.HasIndex(x => x.OccurredAt);   // time-ordered reads
        });

        // These history tables grow without bound on a long-running device. The (event time, index) index serves
        // the identity check and the unfiltered read; the composite (kind, event time) serves the kind-filtered
        // read, which the first cannot.
        modelBuilder.Entity<AlarmHistory>().HasIndex(x => new { x.OccurredAt, x.EventIndex });
        modelBuilder.Entity<AlarmHistory>().HasIndex(x => new { x.AlarmId, x.OccurredAt });
        modelBuilder.Entity<DetectorHistory>().HasIndex(x => new { x.OccurredAt, x.EventIndex });
        modelBuilder.Entity<DetectorHistory>().HasIndex(x => new { x.DetectorId, x.OccurredAt });

        modelBuilder.Entity<EventLoadRun>(e =>
        {
            e.ToTable("EventLoadRun");
            e.HasIndex(x => x.StartedAt);
        });

        modelBuilder.Entity<Animal>(e =>
        {
            e.ToTable("Animal");
            e.Property(x => x.Identifier).IsRequired();
            e.HasIndex(x => x.Identifier).IsUnique();
        });

        modelBuilder.Entity<SystemNote>(e =>
        {
            e.ToTable("SystemNote");
            e.Property(x => x.Body).IsRequired();
            e.HasIndex(x => x.CreatedAt);   // the log is always read in time order
        });

        modelBuilder.Entity<BehaviorNote>(e =>
        {
            e.ToTable("BehaviorNote");
            e.Property(x => x.Body).IsRequired();
            e.HasOne<Animal>().WithMany().HasForeignKey(x => x.AnimalId).IsRequired();
            // Every read is scoped to one animal, so the composite index is the only one needed.
            e.HasIndex(x => new { x.AnimalId, x.CreatedAt });
        });

        base.OnModelCreating(modelBuilder); // applies soft-delete filters last
    }
}
