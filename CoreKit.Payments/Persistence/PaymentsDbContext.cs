using CoreKit.Payments.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Payments.Persistence;

/// <summary>Payments owns every table in this context (schema "payments").</summary>
public sealed class PaymentsDbContext : DbContext
{
    public const string Schema = "payments";
    public const string MigrationsHistoryTable = "__PaymentsMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    public PaymentsDbContext(DbContextOptions<PaymentsDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options) => _currentTenant = currentTenant;

    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<CodPayment> CodPayments => Set<CodPayment>();
    public DbSet<CodPaymentHistory> History => Set<CodPaymentHistory>();
    public DbSet<PaymentsAuditLog> AuditLogs => Set<PaymentsAuditLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<CodPayment>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("PAY_CodPayments", t =>
            {
                t.HasCheckConstraint("CK_PAY_CodPayments_Status",
                    "\"Status\" IN ('Pending','Collected','Failed','Cancelled')");
                t.HasCheckConstraint("CK_PAY_CodPayments_Amounts",
                    "\"ExpectedAmount\" >= 0 AND (\"CollectedAmount\" IS NULL OR \"CollectedAmount\" >= 0)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ExpectedAmount).HasPrecision(18, 2);
            e.Property(x => x.CollectedAmount).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.CollectIdempotencyKey).HasMaxLength(120);
            e.Property(x => x.CollectIdempotencyFingerprint).HasMaxLength(64);
            e.Property(x => x.CollectReference).HasMaxLength(120);
            e.Property(x => x.FailureReason).HasMaxLength(500);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => x.OrderId).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.CollectIdempotencyKey }).IsUnique()
                .HasFilter("\"CollectIdempotencyKey\" IS NOT NULL");
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.Status, x.CreatedAtUtc });
            e.HasMany(x => x.History).WithOne(x => x.CodPayment)
                .HasForeignKey(x => x.CodPaymentId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CodPaymentHistory>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("PAY_CodPaymentHistory", t =>
                t.HasCheckConstraint("CK_PAY_CodPaymentHistory_ToStatus",
                    "\"ToStatus\" IN ('Pending','Collected','Failed','Cancelled')"));
            e.HasKey(x => x.Id);
            e.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => x.OrderId);
            e.HasIndex(x => x.CodPaymentId);
        });
        b.Entity<PaymentsAuditLog>(e =>
        {
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("PAY_PaymentsAuditLogs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
    }
}
