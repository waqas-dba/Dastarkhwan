using CoreKit.FeatureFlags.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.FeatureFlags.Persistence;

/// <summary>FeatureFlags owns every table in this context (schema
/// "flags"). Definitions and audit are platform facts with no tenant
/// leg; overrides carry TenantId. There are deliberately NO EF query
/// filters: flag reads are platform/global by design and run under the
/// RLS system/platform scope the service enters explicitly — a tenant
/// query filter here would hide definitions from evaluation. RLS
/// (migration) is the database leg: definitions/audit are
/// system+platform only, overrides are tenant-readable for the owning
/// tenant but platform-writable only.</summary>
public sealed class FeatureFlagsDbContext : DbContext
{
    public const string Schema = "flags";
    public const string MigrationsHistoryTable = "__FeatureFlagsMigrationsHistory";

    public FeatureFlagsDbContext(DbContextOptions<FeatureFlagsDbContext> options)
        : base(options)
    {
    }

    public DbSet<FeatureFlag> Features => Set<FeatureFlag>();
    public DbSet<FeatureFlagTenantOverride> TenantOverrides => Set<FeatureFlagTenantOverride>();
    public DbSet<FeatureFlagAuditLog> AuditLogs => Set<FeatureFlagAuditLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<FeatureFlag>(e =>
        {
            e.ToTable("FLG_Features");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.Description).HasMaxLength(1000);
            e.Property(x => x.OwningModule).HasMaxLength(60).IsRequired();
            e.Property(x => x.Environments).HasMaxLength(400).IsRequired();
            e.Property(x => x.EntitlementKeyDependency).HasMaxLength(100);
            e.Property(x => x.IntroducedInRelease).HasMaxLength(40);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
        });
        b.Entity<FeatureFlagTenantOverride>(e =>
        {
            e.ToTable("FLG_TenantOverrides");
            e.HasKey(x => x.Id);
            e.Property(x => x.FeatureKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.FeatureKey, x.TenantId }).IsUnique();
            e.HasIndex(x => x.TenantId);
            e.HasOne<FeatureFlag>().WithMany()
                .HasForeignKey(x => x.FeatureKey)
                .OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<FeatureFlagAuditLog>(e =>
        {
            e.ToTable("FLG_AuditLogs");
            e.HasKey(x => x.Id);
            e.Property(x => x.FeatureKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.FeatureKey, x.OccurredAtUtc });
        });
    }
}
