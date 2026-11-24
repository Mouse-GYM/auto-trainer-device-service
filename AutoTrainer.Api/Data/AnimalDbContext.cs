using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data.Entities;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AutoTrainer.Api.Data;

public class AnimalDbContext : AppDbContext
{
    public AnimalDbContext(DbContextOptions<AnimalDbContext> options) : base(options) { }

    public DbSet<AnimalHistory> AnimalHistory => Set<AnimalHistory>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Trial> Trials => Set<Trial>();
    public DbSet<BatchAnalysis> BatchAnalyses => Set<BatchAnalysis>();
    public DbSet<IntertrialResult> IntertrialResults => Set<IntertrialResult>();
    public DbSet<RawReachEvent> RawReachEvents => Set<RawReachEvent>();
    public DbSet<HandReachEvent> HandReachEvents => Set<HandReachEvent>();
    public DbSet<OtherReachEvent> OtherReachEvents => Set<OtherReachEvent>();
    public DbSet<ReachStatusTotal> ReachStatusTotals => Set<ReachStatusTotal>();
    public DbSet<ReachStatusDay> ReachStatusDays => Set<ReachStatusDay>();
    public DbSet<AutoClampAttempt> AutoClampAttempts => Set<AutoClampAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AnimalHistory>(e =>
        {
            e.ToTable("AnimalHistory");
            e.HasIndex(x => new { x.OccurredAt, x.EventIndex });
        });

        modelBuilder.Entity<Session>(e =>
        {
            e.ToTable("Session");
            e.Property(x => x.Identifier).IsRequired();
            e.HasIndex(x => x.Identifier).IsUnique();
            e.HasIndex(x => x.FirstEventAt);
        });

        modelBuilder.Entity<BatchAnalysis>(e =>
        {
            e.ToTable("BatchAnalysis");
            e.Property(x => x.Identifier).IsRequired();
            e.HasIndex(x => x.Identifier).IsUnique();
            e.HasOne(x => x.Session).WithMany(s => s.BatchAnalyses)
                .HasForeignKey(x => x.SessionId).IsRequired();
        });

        modelBuilder.Entity<Trial>(e =>
        {
            e.ToTable("Trial");
            // trial_id is unique only within a session, so this composite is the trial's key.
            e.HasIndex(x => new { x.SessionId, x.Identifier }).IsUnique();
            e.HasOne(x => x.Session).WithMany(s => s.Trials)
                .HasForeignKey(x => x.SessionId).IsRequired();
            e.HasOne(x => x.BatchAnalysis).WithMany(b => b.Trials)
                .HasForeignKey(x => x.BatchAnalysisId).IsRequired(false);
        });

        modelBuilder.Entity<IntertrialResult>(e =>
        {
            e.ToTable("IntertrialResult");
            // HasForeignKey<IntertrialResult> is what names the dependent side, and what makes TrialId unique:
            // a trial has at most one result.
            e.HasOne(x => x.Trial).WithOne(t => t.IntertrialResult)
                .HasForeignKey<IntertrialResult>(x => x.TrialId).IsRequired();
            e.HasIndex(x => x.OccurredAt);
            // The comparer compares by serialized value: EF's default for a converted reference type is
            // reference equality, which would miss an in-place edit to the list.
            e.Property(x => x.RhMaxVpList).HasConversion(
                v => RhMaxVpToJson(v),
                v => RhMaxVpFromJson(v),
                new ValueComparer<IReadOnlyList<IReadOnlyList<double>?>?>(
                    (a, b) => RhMaxVpToJson(a) == RhMaxVpToJson(b),
                    v => RhMaxVpToJson(v).GetHashCode(),
                    v => RhMaxVpFromJson(RhMaxVpToJson(v))));
        });

        // ReachEventBase is deliberately absent from this list: no DbSet and no configuration, so each of the
        // three reach entities below gets its own table instead of one TPH table with a discriminator.
        modelBuilder.Entity<RawReachEvent>(e =>
        {
            e.ToTable("RawReachEvent");
            e.HasIndex(x => x.OccurredAt);
            e.HasOne(x => x.Trial).WithMany(t => t.RawReachEvents)
                .HasForeignKey(x => x.TrialId).IsRequired();
            e.HasOne(x => x.IntertrialResult).WithMany(r => r.RawReachEvents)
                .HasForeignKey(x => x.IntertrialResultId).IsRequired();
        });

        modelBuilder.Entity<HandReachEvent>(e =>
        {
            e.ToTable("HandReachEvent");
            e.HasIndex(x => x.OccurredAt);
            e.HasOne(x => x.IntertrialResult).WithMany(r => r.HandReachEvents)
                .HasForeignKey(x => x.IntertrialResultId).IsRequired();
        });

        modelBuilder.Entity<OtherReachEvent>(e =>
        {
            e.ToTable("OtherReachEvent");
            e.HasIndex(x => x.OccurredAt);
            e.HasOne(x => x.IntertrialResult).WithMany(r => r.OtherReachEvents)
                .HasForeignKey(x => x.IntertrialResultId).IsRequired();
        });

        modelBuilder.Entity<ReachStatusTotal>(e =>
        {
            e.ToTable("ReachStatusTotal");
            e.HasIndex(x => new { x.OccurredAt, x.EventIndex });
        });

        modelBuilder.Entity<ReachStatusDay>(e =>
        {
            e.ToTable("ReachStatusDay");
            e.HasIndex(x => new { x.OccurredAt, x.EventIndex });
            e.HasIndex(x => new { x.Day, x.OccurredAt });
        });

        modelBuilder.Entity<AutoClampAttempt>(e =>
        {
            e.ToTable("AutoClampAttempt");
            e.HasIndex(x => new { x.OccurredAt, x.EventIndex });
            e.HasOne(x => x.Session).WithMany(s => s.AutoClampAttempts)
                .HasForeignKey(x => x.SessionId).IsRequired(false);
        });

        base.OnModelCreating(modelBuilder); // applies soft-delete filters last
    }

    private static string RhMaxVpToJson(IReadOnlyList<IReadOnlyList<double>?>? value) =>
        JsonSerializer.Serialize(value, JsonDefaults.CamelCase);

    private static IReadOnlyList<IReadOnlyList<double>?>? RhMaxVpFromJson(string json) =>
        JsonSerializer.Deserialize<List<List<double>?>>(json, JsonDefaults.CamelCase);
}
