using CoreKit.Printing.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Printing.Persistence;

/// <summary>Printing owns every table in this context (schema "printing").</summary>
public sealed class PrintingDbContext : DbContext
{
    public const string Schema = "printing";
    public const string MigrationsHistoryTable = "__PrintingMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    public PrintingDbContext(DbContextOptions<PrintingDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>Bound by the tenant query filters; null matches nothing
    /// (fail closed). Trusted cross-tenant reads opt out per query with
    /// IgnoreQueryFilters() and name their tenant explicitly.</summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<BranchPrintSettings> BranchSettings => Set<BranchPrintSettings>();
    public DbSet<PrintingAuditLog> AuditLogs => Set<PrintingAuditLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<BranchPrintSettings>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("PRN_BranchPrintSettings");
            e.HasKey(x => x.Id);
            // The receipt footer line's cap, restated from the
            // settings validator as the column length (D-172 parity).
            e.Property(x => x.ReceiptFooterText).HasMaxLength(120);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.BranchId }).IsUnique();
        });
        b.Entity<PrintingAuditLog>(e =>
        {
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("PRN_PrintingAuditLogs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
    }
}
