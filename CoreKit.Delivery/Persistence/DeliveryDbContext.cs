using CoreKit.Delivery.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Delivery.Persistence;

/// <summary>Delivery owns every table in this context (schema "delivery").</summary>
public sealed class DeliveryDbContext : DbContext
{
    public const string Schema = "delivery";
    public const string MigrationsHistoryTable = "__DeliveryMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    public DeliveryDbContext(DbContextOptions<DeliveryDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>Bound by the tenant query filters; null matches nothing
    /// (fail closed). Trusted cross-tenant reads opt out per query with
    /// IgnoreQueryFilters() and name their tenant explicitly.</summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<BranchDeliverySettings> BranchSettings => Set<BranchDeliverySettings>();
    public DbSet<DeliveryJob> Jobs => Set<DeliveryJob>();
    public DbSet<DeliveryHistory> History => Set<DeliveryHistory>();
    public DbSet<DeliveryAuditLog> AuditLogs => Set<DeliveryAuditLog>();
    public DbSet<DeliveryAssignmentHistory> AssignmentHistory => Set<DeliveryAssignmentHistory>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<BranchDeliverySettings>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("DEL_BranchDeliverySettings", t =>
            {
                t.HasCheckConstraint("CK_DEL_BranchDeliverySettings_AreaType",
                    "\"AreaType\" IN ('radius','polygon')");
                t.HasCheckConstraint("CK_DEL_BranchDeliverySettings_Money",
                    "\"FeeAmount\" >= 0 AND (\"RadiusKm\" IS NULL OR \"RadiusKm\" > 0)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.FeeAmount).HasPrecision(18, 2);
            e.Property(x => x.RadiusKm).HasPrecision(8, 2);
            e.Property(x => x.AreaType).HasMaxLength(16).IsRequired();
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.BranchId }).IsUnique();
        });
        b.Entity<DeliveryJob>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("DEL_DeliveryJobs", t =>
                t.HasCheckConstraint("CK_DEL_DeliveryJobs_Status",
                    "\"Status\" IN ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => x.OrderId).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.Status });
            e.HasMany(x => x.History).WithOne(x => x.Job)
                .HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.AssignmentHistory).WithOne(x => x.Job)
                .HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeliveryHistory>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("DEL_DeliveryHistory");
            e.HasKey(x => x.Id);
            e.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => x.OrderId);
            e.HasIndex(x => x.JobId);
        });
        b.Entity<DeliveryAssignmentHistory>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("DEL_DeliveryAssignmentHistory");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.OrderId);
            e.HasIndex(x => x.JobId);
        });
        b.Entity<DeliveryAuditLog>(e =>
        {
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("DEL_DeliveryAuditLogs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
    }
}
