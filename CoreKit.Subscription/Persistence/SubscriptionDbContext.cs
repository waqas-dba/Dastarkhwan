using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Persistence;

/// <summary>Subscription owns every table in this context and persists it in the subscription schema.</summary>
public sealed class SubscriptionDbContext : DbContext
{
    public const string Schema = "subscription";
    public const string MigrationsHistoryTable = "__SubscriptionMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    // The tenant is optional so design-time tooling and tests that never resolve a tenant keep
    // constructing the context exactly as before; a missing tenant makes the tenant query
    // filters below match nothing (fail closed), never everything.
    public SubscriptionDbContext(DbContextOptions<SubscriptionDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>
    /// Read by the tenant query filters on every query, so it follows the tenant of the moment.
    /// Null when no tenant is resolved: tenant-scoped queries then return no rows (fail closed),
    /// the same contract as CoreKit.Tenant's TenantAwareDbContext. Deliberate cross-tenant work
    /// (platform administration, the lifecycle worker, onboarding) opts out per query with
    /// IgnoreQueryFilters() and always names its tenant explicitly (D-030).
    /// Public because the context is sealed and EF binds the filter to this property.
    /// </summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<SubscriptionPlan> Plans => Set<SubscriptionPlan>();
    public DbSet<SubscriptionPlanVersion> PlanVersions => Set<SubscriptionPlanVersion>();
    public DbSet<SubscriptionFeature> Features => Set<SubscriptionFeature>();
    public DbSet<PlanEntitlement> PlanEntitlements => Set<PlanEntitlement>();
    public DbSet<TenantSubscription> Subscriptions => Set<TenantSubscription>();
    public DbSet<SubscriptionOverride> Overrides => Set<SubscriptionOverride>();
    public DbSet<SubscriptionInvoice> Invoices => Set<SubscriptionInvoice>();
    public DbSet<SubscriptionInvoiceLine> InvoiceLines => Set<SubscriptionInvoiceLine>();
    public DbSet<ManualPayment> Payments => Set<ManualPayment>();
    public DbSet<PaymentInstruction> PaymentInstructions => Set<PaymentInstruction>();
    public DbSet<TenantAlert> TenantAlerts => Set<TenantAlert>();
    public DbSet<TenantAlertRead> TenantAlertReads => Set<TenantAlertRead>();
    public DbSet<SubscriptionAuditLog> AuditLogs => Set<SubscriptionAuditLog>();
    public DbSet<SubscriptionMoneyCorrection> MoneyCorrections => Set<SubscriptionMoneyCorrection>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<SubscriptionPlan>(e =>
        {
            e.ToTable("SUB_Plans"); e.HasKey(x => x.Id); e.Property(x => x.Code).HasMaxLength(80).IsRequired();
            e.Property(x => x.Name).HasMaxLength(160).IsRequired(); e.Property(x => x.Description).HasMaxLength(2000);
            e.Property(x => x.Visibility).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16); e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => new { x.Status, x.Visibility, x.DisplayOrder });
            e.HasMany(x => x.Versions).WithOne(x => x.Plan).HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SubscriptionPlanVersion>(e =>
        {
            e.ToTable("SUB_PlanVersions", t => t.HasCheckConstraint("CK_SUB_PlanVersions_Prices", "\"MonthlyPrice\" >= 0 AND \"AnnualPrice\" >= 0")); e.HasKey(x => x.Id); e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.Description).HasMaxLength(2000); e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.MonthlyPrice).HasPrecision(18, 2); e.Property(x => x.AnnualPrice).HasPrecision(18, 2);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.PlanId, x.VersionNumber }).IsUnique();
            e.HasAlternateKey(x => new { x.PlanId, x.Id }).HasName("AK_SUB_PlanVersions_Plan_Id");
            e.HasIndex(x => x.PlanId).IsUnique().HasFilter("\"Status\" = 'Draft'");
            e.HasMany(x => x.Entitlements).WithOne(x => x.PlanVersion).HasForeignKey(x => x.PlanVersionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SubscriptionFeature>(e =>
        {
            e.ToTable("SUB_Features"); e.HasKey(x => x.Key); e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired(); e.Property(x => x.Description).HasMaxLength(1000);
            e.Property(x => x.Unit).HasMaxLength(40); e.Property(x => x.Type).HasConversion<string>().HasMaxLength(16);
        });
        b.Entity<PlanEntitlement>(e =>
        {
            e.ToTable("SUB_PlanEntitlements"); e.HasKey(x => new { x.PlanVersionId, x.FeatureKey });
            e.HasOne(x => x.Feature).WithMany().HasForeignKey(x => x.FeatureKey).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.NumericValue).HasPrecision(18, 4);
        });
        b.Entity<TenantSubscription>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_Subscriptions"); e.HasKey(x => x.Id); e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.BillingCycle).HasConversion<string>().HasMaxLength(16); e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.PlanNameSnapshot).HasMaxLength(160).IsRequired(); e.Property(x => x.TermsReason).HasMaxLength(500);
            e.Property(x => x.CancellationReason).HasMaxLength(500); e.Property(x => x.AgreedPrice).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasAlternateKey(x => new { x.TenantId, x.Id }).HasName("AK_SUB_Subscriptions_Tenant_Id");
            e.HasIndex(x => x.TenantId).IsUnique().HasFilter("\"Status\" IN ('Pending','Trialing','Active','PastDue','Suspended')");
            e.HasIndex(x => new { x.Status, x.CurrentPeriodEndsAtUtc });
            // The lifecycle sweep's PastDue legs (due + grace-ending reminders in
            // SubscriptionLifecycleOperations.ProcessDueAsync) filter Status == PastDue
            // and range-scan GraceEndsAtUtc; without this composite that branch scans
            // the table every sweep (DBA-11).
            e.HasIndex(x => new { x.Status, x.GraceEndsAtUtc });
            e.HasOne(x => x.PlanVersion).WithMany().HasForeignKey(x => new { x.PlanId, x.PlanVersionId })
                .HasPrincipalKey(x => new { x.PlanId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Overrides).WithOne(x => x.Subscription).HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SubscriptionOverride>(e =>
        {
            e.ToTable("SUB_Overrides"); e.HasKey(x => new { x.SubscriptionId, x.FeatureKey }); e.Property(x => x.NumericValue).HasPrecision(18, 4);
            e.Property(x => x.FeatureKey).HasMaxLength(100);
            e.HasOne<SubscriptionFeature>().WithMany().HasForeignKey(x => x.FeatureKey).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SubscriptionInvoice>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_Invoices", t => t.HasCheckConstraint("CK_SUB_Invoices_Balance", "CAST(\"Total\" AS numeric) >= 0 AND CAST(\"Paid\" AS numeric) >= 0 AND CAST(\"Paid\" AS numeric) <= CAST(\"Total\" AS numeric)")); e.HasKey(x => x.Id); e.Property(x => x.Number).HasMaxLength(48).IsRequired();
            e.Property(x => x.OperationKey).HasMaxLength(160).IsRequired(); e.Property(x => x.Purpose).HasMaxLength(30).IsRequired();
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired(); e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.Property(x => x.Subtotal).HasPrecision(18, 2); e.Property(x => x.Total).HasPrecision(18, 2); e.Property(x => x.Paid).HasPrecision(18, 2);
            e.HasIndex(x => x.Number).IsUnique(); e.HasIndex(x => x.OperationKey).IsUnique(); e.HasIndex(x => new { x.TenantId, x.IssuedAtUtc });
            // The lifecycle sweep's overdue scan filters Status == Issued and
            // range-scans DueAtUtc (SubscriptionLifecycleOperations.ProcessDueAsync);
            // this composite is its index (DBA-11).
            e.HasIndex(x => new { x.Status, x.DueAtUtc });
            e.HasAlternateKey(x => new { x.TenantId, x.Id }).HasName("AK_SUB_Invoices_Tenant_Id");
            e.HasOne<TenantSubscription>().WithMany().HasForeignKey(x => new { x.TenantId, x.SubscriptionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Lines).WithOne(x => x.Invoice).HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SubscriptionInvoiceLine>(e =>
        {
            e.ToTable("SUB_InvoiceLines", t => t.HasCheckConstraint("CK_SUB_InvoiceLines_Amounts", "\"Quantity\" > 0 AND \"UnitPrice\" >= 0 AND \"Amount\" >= 0")); e.HasKey(x => x.Id); e.Property(x => x.Description).HasMaxLength(300).IsRequired();
            e.Property(x => x.Quantity).HasPrecision(18, 4); e.Property(x => x.UnitPrice).HasPrecision(18, 2); e.Property(x => x.Amount).HasPrecision(18, 2);
        });
        b.Entity<ManualPayment>(e =>
        {
            // MIGRATION-ONLY INDEX — deliberately absent from this model (DBA-5, D-055):
            // migration 20261204120000_AddPaymentReferenceUniqueIndex creates the
            // PostgreSQL partial unique index UX_SUB_ManualPayments_Method_Reference on
            // (upper("Method"), upper("Reference")) WHERE "Status" NOT IN ('Rejected','Expired','Withdrawn') — the
            // database arbiter that one real-world payment reference pays for exactly
            // one invoice (D-031). It is an expression index with a predicate, which
            // EF Core cannot model: a plain HasIndex here would make the snapshot claim
            // a DIFFERENT (non-expression, non-partial) index and every future scaffold
            // would fight the raw-SQL one. So the index lives only in that migration,
            // is intentionally missing from the model and snapshot, and exists only on
            // PostgreSQL (SQLite test databases approximate the race with the
            // application-level check in SubmitPaymentAsync). The arrangement is pinned
            // by PaymentReferenceIndexPinTests in CoreKit.Subscription.Tests; do not
            // "fix" the apparent omission by adding a modelled index.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_ManualPayments", t => t.HasCheckConstraint("CK_SUB_ManualPayments_Amount", "\"Amount\" > 0")); e.HasKey(x => x.Id); e.Property(x => x.IdempotencyKey).HasMaxLength(120).IsRequired(); e.Property(x => x.IdempotencyFingerprint).HasMaxLength(64);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired(); e.Property(x => x.Method).HasMaxLength(40).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(120).IsRequired(); e.Property(x => x.Remarks).HasMaxLength(1000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20); e.Property(x => x.VerificationReason).HasMaxLength(500);
            e.Property(x => x.RejectionReason).HasMaxLength(500);
            e.Property(x => x.ProofUrl).HasMaxLength(2048);
            e.Property(x => x.Source).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.Property(x => x.Amount).HasPrecision(18, 2); e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            e.HasOne<SubscriptionInvoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InvoiceId).IsUnique().HasFilter("\"Status\" = 'PendingReview'");
            e.HasIndex(x => new { x.Status, x.SubmittedAtUtc });
        });
        b.Entity<PaymentInstruction>(e =>
        {
            // Platform-owned global reference data (D-037): like SubscriptionPlan and
            // SubscriptionFeature it carries no TenantId, so there is deliberately NO
            // tenant query filter here — the platform maintains one row per payment
            // method and every tenant reads the active rows to learn how to pay.
            e.ToTable("SUB_PaymentInstructions"); e.HasKey(x => x.Id); e.Property(x => x.Method).HasMaxLength(40).IsRequired();
            e.Property(x => x.AccountTitle).HasMaxLength(160).IsRequired(); e.Property(x => x.AccountNumber).HasMaxLength(64).IsRequired();
            e.Property(x => x.Instructions).HasMaxLength(2000);
            e.HasIndex(x => x.Method).IsUnique();
        });
        b.Entity<TenantAlert>(e =>
        {
            // Tenant-owned like the other filtered sets (D-030/D-044): no resolved
            // tenant, no rows. The composite FK to the invoice's (TenantId, Id)
            // alternate key keeps an alert bound to an invoice of the SAME tenant;
            // InvoiceId is nullable in the model (an alert conceptually may outlive
            // its invoice reference), though every current collection path sets it.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_TenantAlerts"); e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.PlanName).HasMaxLength(160).IsRequired();
            e.Property(x => x.InvoiceNumber).HasMaxLength(48);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.AmountDue).HasPrecision(18, 2);
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.Property(x => x.DedupeKey).HasMaxLength(160);
            e.HasIndex(x => x.DedupeKey).IsUnique().HasFilter("\"DedupeKey\" IS NOT NULL");
            e.HasOne<SubscriptionInvoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<TenantAlertRead>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_TenantAlertReads"); e.HasKey(x => new { x.AlertId, x.UserId });
            e.HasIndex(x => new { x.TenantId, x.UserId });
            e.HasOne<TenantAlert>().WithMany().HasForeignKey(x => x.AlertId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SubscriptionAuditLog>(e =>
        {
            // Audit rows are the one filtered set whose TenantId is nullable: plan/feature
            // administration writes platform rows with TenantId = null. The plain equality
            // filter used by the other sets would translate a null CurrentTenantId to
            // "TenantId IS NULL" and hand a tenant-less context exactly those platform rows
            // — fail OPEN for this set. The explicit CurrentTenantId != null term makes the
            // audit log fail closed like every other set: no resolved tenant, no rows; a
            // resolved tenant sees only its own rows, never the platform (null) rows (D-035).
            // ListAuditAsync, the only reader, bypasses with IgnoreQueryFilters() behind the
            // platform audit permission and is unaffected.
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("SUB_AuditLogs"); e.HasKey(x => x.Id); e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired(); e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500); e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
        b.Entity<SubscriptionMoneyCorrection>(e =>
        {
            // MVP-05: append-only correction ledger, tenant-direct with
            // the fail-closed filter; platform reads bypass explicitly
            // behind platform.subscriptions.manage.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_MoneyCorrections", t => t.HasCheckConstraint(
                "CK_SUB_MoneyCorrections_Amounts",
                "\"Amount\" >= 0 AND \"Days\" >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.Before).HasMaxLength(500).IsRequired();
            e.Property(x => x.After).HasMaxLength(500).IsRequired();
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.HasIndex(x => x.InvoiceId);
            e.HasIndex(x => x.PaymentId);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsurePublishedVersionsAreImmutable();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        await EnsurePublishedVersionsAreImmutableAsync(cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void EnsurePublishedVersionsAreImmutable()
    {
        if (ChangeTracker.Entries<SubscriptionPlanVersion>().Any(x =>
            (x.State is EntityState.Modified or EntityState.Deleted)
            && x.Property(y => y.Status).OriginalValue == PlanStatus.Published))
            throw new InvalidOperationException("Published plan versions are immutable; create a new draft version instead.");
        foreach (var entry in ChangeTracker.Entries<PlanEntitlement>().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var versionId = entry.Entity.PlanVersionId;
            var tracked = ChangeTracker.Entries<SubscriptionPlanVersion>().FirstOrDefault(x => x.Entity.Id == versionId);
            var published = tracked is not null
                ? tracked.Entity.Status == PlanStatus.Published
                : PlanVersions.Any(x => x.Id == versionId && x.Status == PlanStatus.Published);
            if (published) throw new InvalidOperationException("Entitlements of published plan versions are immutable.");
        }
    }

    private async Task EnsurePublishedVersionsAreImmutableAsync(CancellationToken cancellationToken)
    {
        if (ChangeTracker.Entries<SubscriptionPlanVersion>().Any(x =>
            (x.State is EntityState.Modified or EntityState.Deleted)
            && x.Property(y => y.Status).OriginalValue == PlanStatus.Published))
            throw new InvalidOperationException("Published plan versions are immutable; create a new draft version instead.");
        foreach (var entry in ChangeTracker.Entries<PlanEntitlement>().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var versionId = entry.Entity.PlanVersionId;
            var tracked = ChangeTracker.Entries<SubscriptionPlanVersion>().FirstOrDefault(x => x.Entity.Id == versionId);
            var published = tracked is not null
                ? tracked.Entity.Status == PlanStatus.Published
                : await PlanVersions.AnyAsync(x => x.Id == versionId && x.Status == PlanStatus.Published, cancellationToken);
            if (published) throw new InvalidOperationException("Entitlements of published plan versions are immutable.");
        }
    }
}
