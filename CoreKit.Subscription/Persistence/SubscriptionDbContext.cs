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
    private readonly TimeProvider _time;

    // The tenant is optional so design-time tooling and tests that never resolve a tenant keep
    // constructing the context exactly as before; a missing tenant makes the tenant query
    // filters below match nothing (fail closed), never everything. The clock is optional the
    // same way: DI supplies the registered TimeProvider (system in production, the same
    // instance the commission service writes against), direct constructions get the system
    // clock. The commission save guard needs it to tell an ended rate row (history) from a
    // current row whose boundary may still move.
    public SubscriptionDbContext(DbContextOptions<SubscriptionDbContext> options, ICurrentTenant? currentTenant = null,
        TimeProvider? time = null)
        : base(options)
    {
        _currentTenant = currentTenant;
        _time = time ?? TimeProvider.System;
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
    public DbSet<SubscriptionAgreement> Agreements => Set<SubscriptionAgreement>();
    public DbSet<SubscriptionDefaultPlan> DefaultPlans => Set<SubscriptionDefaultPlan>();
    public DbSet<SubscriptionDefaultPlanChange> DefaultPlanChanges => Set<SubscriptionDefaultPlanChange>();
    public DbSet<CommissionRate> CommissionRates => Set<CommissionRate>();
    public DbSet<CommissionEnablement> CommissionEnablements => Set<CommissionEnablement>();
    public DbSet<CommissionAccrual> CommissionAccruals => Set<CommissionAccrual>();
    public DbSet<CommissionException> CommissionExceptions => Set<CommissionException>();
    public DbSet<CommissionAdjustment> CommissionAdjustments => Set<CommissionAdjustment>();
    public DbSet<CommissionStatement> CommissionStatements => Set<CommissionStatement>();
    public DbSet<CommissionTenantState> CommissionTenantStates => Set<CommissionTenantState>();
    public DbSet<CommissionCredit> CommissionCredits => Set<CommissionCredit>();
    public DbSet<CommissionCreditApplication> CommissionCreditApplications => Set<CommissionCreditApplication>();
    public DbSet<CommissionRefundDrive> CommissionRefundDrives => Set<CommissionRefundDrive>();
    public DbSet<CommissionSyncState> CommissionSyncStates => Set<CommissionSyncState>();
    public DbSet<CommissionDisclosure> CommissionDisclosures => Set<CommissionDisclosure>();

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
            e.ToTable("SUB_PlanVersions", t =>
            {
                t.HasCheckConstraint("CK_SUB_PlanVersions_Prices", "\"MonthlyPrice\" >= 0 AND \"AnnualPrice\" >= 0");
                // BILL-03: plan commission rate, null = inherit, else 0-100.
                t.HasCheckConstraint("CK_SUB_PlanVersions_CommissionRate",
                    "\"CommissionRatePercent\" IS NULL OR (CAST(\"CommissionRatePercent\" AS numeric) >= 0 AND CAST(\"CommissionRatePercent\" AS numeric) <= 100)");
            }); e.HasKey(x => x.Id); e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.CommissionRatePercent).HasPrecision(9, 4);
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
            e.Property(x => x.PendingChangeKind).HasMaxLength(16);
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
            e.ToTable("SUB_Invoices", t =>
            {
                t.HasCheckConstraint("CK_SUB_Invoices_Balance", "CAST(\"Total\" AS numeric) >= 0 AND CAST(\"Paid\" AS numeric) >= 0 AND CAST(\"Paid\" AS numeric) <= CAST(\"Total\" AS numeric)");
                // BILL-08 P1-3: the purpose vocabulary is pinned in
                // the database (InvoicePurposes) so an unknown
                // purpose cannot be written at all; code predicates
                // still fail closed on membership if a row ever
                // predates the constraint.
                t.HasCheckConstraint("CK_SUB_Invoices_Purpose",
                    "\"Purpose\" IN ('Initial', 'Renewal', 'PlanChange', 'Commission')");
            }); e.HasKey(x => x.Id); e.Property(x => x.Number).HasMaxLength(48).IsRequired();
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
            // BILL-06 (§7.4): LineKind + CommissionStatementId. The
            // shape check pins Commission lines to a statement and
            // Subscription lines to none; Amount >= 0 untouched
            // (no negative lines anywhere in the design).
            e.ToTable("SUB_InvoiceLines", t =>
            {
                t.HasCheckConstraint("CK_SUB_InvoiceLines_Amounts", "\"Quantity\" > 0 AND \"UnitPrice\" >= 0 AND \"Amount\" >= 0");
                t.HasCheckConstraint("CK_SUB_InvoiceLines_LineKind",
                    "\"LineKind\" IN ('Subscription', 'Commission')");
                t.HasCheckConstraint("CK_SUB_InvoiceLines_CommissionShape",
                    "(\"LineKind\" = 'Commission') = (\"CommissionStatementId\" IS NOT NULL)");
            }); e.HasKey(x => x.Id); e.Property(x => x.Description).HasMaxLength(300).IsRequired();
            e.Property(x => x.Quantity).HasPrecision(18, 4); e.Property(x => x.UnitPrice).HasPrecision(18, 2); e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.LineKind).HasMaxLength(20).IsRequired().HasDefaultValue("Subscription");
            e.HasIndex(x => x.CommissionStatementId);
            e.HasOne<CommissionStatement>().WithMany()
                .HasForeignKey(x => x.CommissionStatementId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ManualPayment>(e =>
        {
            // MIGRATION-ONLY INDEX — deliberately absent from this model (DBA-5, D-055):
            // migration 20261204120000_AddPaymentReferenceUniqueIndex creates the
            // PostgreSQL partial unique index UX_SUB_ManualPayments_Method_Reference on
            // (upper("Method"), upper("Reference")) WHERE "Status" NOT IN
            // ('Rejected','Expired','Withdrawn','Voided') (Voided added MVP-05) — the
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
            e.Property(x => x.SenderName).HasMaxLength(160);
            e.Property(x => x.SenderMobile).HasMaxLength(20);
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
        b.Entity<SubscriptionAgreement>(e =>
        {
            // J-09: explicit agreement record, tenant-direct with the
            // fail-closed filter; platform reads/writes bypass explicitly
            // behind platform.subscriptions.manage. RLS policies ship in
            // the same migration that creates the table.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_Agreements", t =>
            {
                t.HasCheckConstraint("CK_SUB_Agreements_Price", "\"AgreedPrice\" >= 0");
                t.HasCheckConstraint("CK_SUB_Agreements_Validity",
                    "\"ValidUntilUtc\" IS NULL OR \"ValidUntilUtc\" > \"ValidFromUtc\"");
                t.HasCheckConstraint("CK_SUB_Agreements_RenewalBehaviour",
                    "\"RenewalBehaviour\" IN ('KeepAgreedPrice', 'FollowCatalogue')");
                t.HasCheckConstraint("CK_SUB_Agreements_Status",
                    "\"Status\" IN ('Active', 'Ended', 'Superseded')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.AgreedPrice).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.BillingCycle).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Terms).HasMaxLength(2000).IsRequired();
            e.Property(x => x.RenewalBehaviour).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.EndReason).HasMaxLength(500);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // One Active agreement per subscription; history rows exempt.
            e.HasIndex(x => x.SubscriptionId).IsUnique().HasFilter("\"Status\" = 'Active'")
                .HasDatabaseName("UX_SUB_Agreements_Subscription_Active");
            e.HasIndex(x => new { x.TenantId, x.Status });
            e.HasOne<TenantSubscription>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubscriptionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SubscriptionDefaultPlan>(e =>
        {
            // D-175: singleton platform config. The query filter
            // matches nothing on purpose — platform/system data with
            // no tenant leg (RLS mirrors this in the migration);
            // every legitimate read opts out with IgnoreQueryFilters
            // behind a platform guard or the onboarding system scope,
            // so a tenant-scoped context can never read the default.
            e.HasQueryFilter(x => false);
            e.ToTable("SUB_DefaultPlan", t => t.HasCheckConstraint(
                "CK_SUB_DefaultPlan_Singleton", "\"Id\" = 1"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasOne<SubscriptionPlan>().WithMany().HasForeignKey(x => x.PlanId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SubscriptionPlanVersion>().WithMany().HasForeignKey(x => x.PlanVersionId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SubscriptionDefaultPlanChange>(e =>
        {
            // D-175: append-only structured history, same
            // platform/system-only posture as the config row.
            e.HasQueryFilter(x => false);
            e.ToTable("SUB_DefaultPlanChanges");
            e.HasKey(x => x.Id);
            e.Property(x => x.OldPlanName).HasMaxLength(160);
            e.Property(x => x.NewPlanName).HasMaxLength(160).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.HasIndex(x => x.ChangedAtUtc);
            e.HasOne<SubscriptionPlan>().WithMany().HasForeignKey(x => x.NewPlanId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SubscriptionPlanVersion>().WithMany().HasForeignKey(x => x.NewPlanVersionId)
                .OnDelete(DeleteBehavior.Restrict);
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
            // BILL-06 (§8.5.4): alternate key for the credit-
            // application composite FK + conversion idempotency.
            e.Property(x => x.IdempotencyKey).HasMaxLength(120);
            e.Property(x => x.IdempotencyFingerprint).HasMaxLength(64);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_MoneyCorrections_Tenant_Id");
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_MoneyCorrections_Tenant_IdempotencyKey");
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.HasIndex(x => x.InvoiceId);
            e.HasIndex(x => x.PaymentId);
        });
        b.Entity<CommissionRate>(e =>
        {
            // BILL-03 (D-174): platform/tenant/branch commission rates.
            // The EF filter mirrors the RLS SELECT policy: a tenant
            // context reads platform rows (TenantId null — the standard
            // rate is public by design, D8) plus its own tenant/branch
            // rows, never another tenant's. In a platform context
            // (CurrentTenantId null) the filter alone returns only
            // platform rows, so platform service paths IgnoreQueryFilters
            // behind the platform permission guard, always paired with
            // an explicit scope predicate (BILL-02 §3.2).
            e.HasQueryFilter(x => x.TenantId == null || x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionRates", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionRates_Scope",
                    "\"Scope\" IN ('Platform', 'Tenant', 'Branch')");
                t.HasCheckConstraint("CK_SUB_CommissionRates_ScopeShape",
                    "(\"Scope\" = 'Platform' AND \"TenantId\" IS NULL AND \"BranchId\" IS NULL)"
                    + " OR (\"Scope\" = 'Tenant' AND \"TenantId\" IS NOT NULL AND \"BranchId\" IS NULL)"
                    + " OR (\"Scope\" = 'Branch' AND \"TenantId\" IS NOT NULL AND \"BranchId\" IS NOT NULL)");
                // CAST keeps the range check numeric on SQLite (decimals
                // store as text there; the invoice-balance precedent).
                t.HasCheckConstraint("CK_SUB_CommissionRates_RatePercent",
                    "CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100");
                t.HasCheckConstraint("CK_SUB_CommissionRates_Interval",
                    "\"EffectiveToUtc\" IS NULL OR \"EffectiveToUtc\" > \"EffectiveFromUtc\"");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.RatePercent).HasPrecision(9, 4);
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            // One open-ended live row per scope identity. Overlap of
            // closed intervals is prevented by the per-scope advisory
            // lock + in-lock validation in CommissionRateService; an
            // exclusion constraint would need the btree_gist extension
            // (no precedent in this codebase, new DB privilege surface).
            e.HasIndex(x => x.Scope).IsUnique()
                .HasFilter("\"Scope\" = 'Platform' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL")
                .HasDatabaseName("UX_SUB_CommissionRates_Platform_Open");
            e.HasIndex(x => x.TenantId).IsUnique()
                .HasFilter("\"Scope\" = 'Tenant' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL")
                .HasDatabaseName("UX_SUB_CommissionRates_Tenant_Open");
            e.HasIndex(x => new { x.TenantId, x.BranchId }).IsUnique()
                .HasFilter("\"Scope\" = 'Branch' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL")
                .HasDatabaseName("UX_SUB_CommissionRates_Branch_Open");
            // Resolution indexes (branch / tenant / platform legs).
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.EffectiveFromUtc });
            e.HasIndex(x => new { x.TenantId, x.EffectiveFromUtc });
            e.HasIndex(x => new { x.Scope, x.EffectiveFromUtc });
        });
        b.Entity<CommissionEnablement>(e =>
        {
            // BILL-04 (D-174): enablement intervals, the eligibility
            // record. Tenant filter like the other tenant-owned sets;
            // platform/system paths IgnoreQueryFilters behind their
            // guards with explicit tenant predicates. RLS split
            // policies in the migration: SELECT system/platform/own
            // tenant, writes system/platform only.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionEnablements", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionEnablements_Mode",
                    "\"Mode\" IN ('Shadow', 'Live')");
                t.HasCheckConstraint("CK_SUB_CommissionEnablements_Interval",
                    "\"ToUtc\" IS NULL OR \"ToUtc\" > \"FromUtc\"");
                t.HasCheckConstraint("CK_SUB_CommissionEnablements_FinalState",
                    "\"FinalStatementState\" IS NULL OR \"FinalStatementState\" IN ('Pending', 'PendingFlag', 'PendingExceptions')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Mode).HasMaxLength(16).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.FinalStatementState).HasMaxLength(24);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionEnablements_Tenant_Id");
            // One open interval per tenant; overlap of closed
            // intervals is prevented by the per-tenant advisory lock
            // + in-lock validation in CommissionEnablementService.
            e.HasIndex(x => x.TenantId).IsUnique()
                .HasFilter("\"ToUtc\" IS NULL")
                .HasDatabaseName("UX_SUB_CommissionEnablements_Tenant_Open");
            e.HasIndex(x => new { x.TenantId, x.FromUtc });
        });
        b.Entity<CommissionAccrual>(e =>
        {
            // BILL-04: immutable per-order accrual. UNIQUE(OrderId)
            // is the exactly-once arbiter (stronger than
            // (TenantId, OrderId): a tenant-mismatch bug still
            // cannot double-accrue).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionAccruals", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionAccruals_OrderTotal",
                    "CAST(\"OrderTotal\" AS numeric) >= 0");
                t.HasCheckConstraint("CK_SUB_CommissionAccruals_CommissionAmount",
                    "CAST(\"CommissionAmount\" AS numeric) >= 0");
                t.HasCheckConstraint("CK_SUB_CommissionAccruals_RatePercent",
                    "CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100");
                t.HasCheckConstraint("CK_SUB_CommissionAccruals_RateSource",
                    "\"RateSource\" IN ('Branch', 'Tenant', 'PlanVersion', 'Platform', 'RecoveryOverride')");
                // RateId is null exactly when no rate-table row
                // supplied the rate (plan column or explicit
                // recovery override).
                t.HasCheckConstraint("CK_SUB_CommissionAccruals_RateIdShape",
                    "(\"RateSource\" IN ('RecoveryOverride', 'PlanVersion')) = (\"RateId\" IS NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.OrderNumber).HasMaxLength(48).IsRequired();
            e.Property(x => x.Channel).HasMaxLength(16).IsRequired();
            e.Property(x => x.OrderType).HasMaxLength(16).IsRequired();
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.RateSource).HasMaxLength(20).IsRequired();
            e.Property(x => x.OrderTotal).HasPrecision(18, 2);
            e.Property(x => x.RatePercent).HasPrecision(9, 4);
            e.Property(x => x.CommissionAmount).HasPrecision(18, 2);
            // CT-02/CT-08 (D-176): trial/status snapshot + calc version.
            e.Property(x => x.SubscriptionStatusAtCompletion).HasMaxLength(32);
            e.Property(x => x.CalcVersion).HasDefaultValue(1);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionAccruals_Tenant_Id");
            e.HasIndex(x => x.OrderId).IsUnique()
                .HasDatabaseName("UX_SUB_CommissionAccruals_OrderId");
            e.HasIndex(x => new { x.TenantId, x.CompletedAtUtc });
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.CompletedAtUtc });
            e.HasIndex(x => new { x.TenantId, x.CompletedAtUtc })
                .HasFilter("\"StatementId\" IS NULL AND \"IsShadow\" = false")
                .HasDatabaseName("IX_SUB_CommissionAccruals_UnstatementedLive");
            e.HasIndex(x => x.StatementId);
            e.HasOne<TenantSubscription>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubscriptionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CommissionRate>().WithMany()
                .HasForeignKey(x => x.RateId)
                .OnDelete(DeleteBehavior.Restrict);
            // BILL-06: claim FK — a claimed accrual names a
            // statement of the SAME tenant, Restrict (statements
            // are never deleted; claims never unstamp).
            e.HasOne<CommissionStatement>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.StatementId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionException>(e =>
        {
            // BILL-04: the one deliberately mutable commission table
            // (status/attempts/resolution). UNIQUE(OrderId) pairs
            // with the accrual unique as the exactly-once arbiters;
            // cross-table exclusivity is the per-order lock protocol
            // in CommissionAccrualService.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionExceptions", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionExceptions_Reason",
                    "\"Reason\" IN ('NoRateConfigured', 'CurrencyMismatch', 'OrderFactsMissing')");
                t.HasCheckConstraint("CK_SUB_CommissionExceptions_Status",
                    "\"Status\" IN ('Open', 'Resolved', 'Waived')");
                t.HasCheckConstraint("CK_SUB_CommissionExceptions_ResolutionKind",
                    "\"ResolutionKind\" IS NULL OR \"ResolutionKind\" IN ('EffectiveRate', 'RecoveryOverride', 'Waived', 'ResolvedByAccrual')");
                t.HasCheckConstraint("CK_SUB_CommissionExceptions_AttemptCount",
                    "\"AttemptCount\" >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.OrderNumber).HasMaxLength(48);
            e.Property(x => x.Channel).HasMaxLength(16);
            e.Property(x => x.OrderType).HasMaxLength(16);
            e.Property(x => x.OrderTotal).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3);
            e.Property(x => x.Reason).HasMaxLength(32).IsRequired();
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.ResolutionKind).HasMaxLength(24);
            e.Property(x => x.ResolutionNote).HasMaxLength(500);
            e.Property(x => x.SubscriptionStatusAtCompletion).HasMaxLength(32);
            e.Property(x => x.ResolutionIdempotencyKey).HasMaxLength(120);
            e.Property(x => x.ResolutionFingerprint).HasMaxLength(64);
            e.HasIndex(x => x.OrderId).IsUnique()
                .HasDatabaseName("UX_SUB_CommissionExceptions_OrderId");
            e.HasIndex(x => new { x.Status, x.FirstSeenAtUtc })
                .HasFilter("\"Status\" = 'Open'")
                .HasDatabaseName("IX_SUB_CommissionExceptions_OpenQueue");
            e.HasIndex(x => new { x.TenantId, x.Status });
            e.HasOne<CommissionAccrual>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.ResolvedAccrualId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            // SubscriptionId/PlanVersionId are captured facts, plain
            // values with no FK: the capture must survive even if
            // episode administration later does something the FK
            // would refuse, and PlanVersionId alone has no principal
            // key to composite against.
        });
        b.Entity<CommissionAdjustment>(e =>
        {
            // BILL-05 (BILL-02 §6.1): append-only refund reversals +
            // manual corrections. UNIQUE(OrderPaymentId) is the
            // refund exactly-once arbiter; UNIQUE(TenantId,
            // IdempotencyKey) the manual replay arbiter. Amount is
            // a positive magnitude, sign by Kind. Shape checks pin
            // the kind legs in the database, not only in services:
            // a reversal always names its refund row, accrual,
            // branch and order and carries the computation audit;
            // a manual row always names reason + idempotency key
            // and never a refund row.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionAdjustments", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_Kind",
                    "\"Kind\" IN ('RefundReversal', 'ManualCredit', 'ManualDebit')");
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_Amount",
                    "CAST(\"Amount\" AS numeric) >= 0");
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_RefundShape",
                    "(\"Kind\" = 'RefundReversal') = (\"OrderPaymentId\" IS NOT NULL)");
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_ReversalLinks",
                    "\"Kind\" <> 'RefundReversal' OR (\"AccrualId\" IS NOT NULL"
                    + " AND \"BranchId\" IS NOT NULL AND \"OrderId\" IS NOT NULL"
                    + " AND \"RefundedAmount\" IS NOT NULL"
                    + " AND \"CumulativeRefundedAfter\" IS NOT NULL"
                    + " AND \"CumulativeReversedAfter\" IS NOT NULL)");
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_ManualShape",
                    "\"Kind\" = 'RefundReversal' OR (\"Reason\" IS NOT NULL"
                    + " AND \"IdempotencyKey\" IS NOT NULL AND \"IsShadow\" = false)");
                t.HasCheckConstraint("CK_SUB_CommissionAdjustments_RefundAmounts",
                    "(\"RefundedAmount\" IS NULL OR CAST(\"RefundedAmount\" AS numeric) >= 0)"
                    + " AND (\"CumulativeRefundedAfter\" IS NULL"
                    + " OR CAST(\"CumulativeRefundedAfter\" AS numeric) >= 0)"
                    + " AND (\"CumulativeReversedAfter\" IS NULL"
                    + " OR CAST(\"CumulativeReversedAfter\" AS numeric) >= 0)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(120);
            e.Property(x => x.IdempotencyFingerprint).HasMaxLength(64);
            e.Property(x => x.RefundedAmount).HasPrecision(18, 2);
            e.Property(x => x.CumulativeRefundedAfter).HasPrecision(18, 2);
            e.Property(x => x.CumulativeReversedAfter).HasPrecision(18, 2);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionAdjustments_Tenant_Id");
            e.HasIndex(x => x.OrderPaymentId).IsUnique()
                .HasFilter("\"OrderPaymentId\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionAdjustments_OrderPaymentId");
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionAdjustments_Tenant_IdempotencyKey");
            e.HasIndex(x => x.AccrualId);
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.HasIndex(x => x.TenantId)
                .HasFilter("\"StatementId\" IS NULL AND \"IsShadow\" = false")
                .HasDatabaseName("IX_SUB_CommissionAdjustments_UnstatementedLive");
            e.HasIndex(x => x.StatementId);
            e.HasOne<CommissionAccrual>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.AccrualId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            // BILL-06: claim FK, same-tenant statement, Restrict.
            e.HasOne<CommissionStatement>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.StatementId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionStatement>(e =>
        {
            // BILL-06 (§7.4): Issued-only statement, totals foot
            // by check, operation-key + period uniques are the
            // generation idempotency arbiters. IssuanceState is
            // the BILL-07 pending-issuance intent: positive net
            // is PendingIssuance/Issued, zero/negative is
            // NotRequired with no invoice; CreditEarned is
            // exactly the negative net or zero.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionStatements", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionStatements_Kind",
                    "\"Kind\" IN ('Canonical', 'Final', 'SupplementalFinal', 'EpisodeFinal')");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_SourceShape",
                    "(\"Kind\" = 'Canonical') = (\"SourceEnablementId\" IS NULL)");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_Period",
                    "\"PeriodEndUtc\" > \"PeriodStartUtc\"");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_Status",
                    "\"Status\" = 'Issued'");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_IssuanceState",
                    "\"IssuanceState\" IN ('NotRequired', 'PendingIssuance', 'Issued')");
                // CT-02 (D-176): trial split foots to gross.
                t.HasCheckConstraint("CK_SUB_CommissionStatements_TrialSplit",
                    "CAST(\"TrialGrossCommission\" AS numeric) >= 0"
                    + " AND CAST(\"NonTrialGrossCommission\" AS numeric) >= 0"
                    + " AND CAST(\"TrialGrossCommission\" AS numeric)"
                    + " + CAST(\"NonTrialGrossCommission\" AS numeric)"
                    + " = CAST(\"GrossCommission\" AS numeric)");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_TotalsFoot",
                    "CAST(\"PreCreditNetAmount\" AS numeric) = CAST(\"GrossCommission\" AS numeric)"
                    + " - CAST(\"ReversalTotal\" AS numeric)"
                    + " + CAST(\"ManualAdjustmentNet\" AS numeric)");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_Amounts",
                    "CAST(\"GrossCommission\" AS numeric) >= 0"
                    + " AND CAST(\"ReversalTotal\" AS numeric) >= 0"
                    + " AND CAST(\"CommissionCreditApplied\" AS numeric) >= 0"
                    + " AND CAST(\"OverpaymentCreditApplied\" AS numeric) >= 0"
                    + " AND CAST(\"CreditEarned\" AS numeric) >= 0"
                    + " AND CAST(\"AmountDueAtIssue\" AS numeric) >= 0"
                    + " AND \"AccrualCount\" >= 0 AND \"AdjustmentCount\" >= 0"
                    + " AND \"OpenExceptionCountAtIssue\" >= 0");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_CreditEarned",
                    "(CAST(\"PreCreditNetAmount\" AS numeric) < 0"
                    + " AND CAST(\"CreditEarned\" AS numeric) = -CAST(\"PreCreditNetAmount\" AS numeric))"
                    + " OR (CAST(\"PreCreditNetAmount\" AS numeric) >= 0"
                    + " AND CAST(\"CreditEarned\" AS numeric) = 0)");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_IssuanceShape",
                    "(CAST(\"PreCreditNetAmount\" AS numeric) > 0"
                    + " AND \"IssuanceState\" IN ('PendingIssuance', 'Issued'))"
                    + " OR (CAST(\"PreCreditNetAmount\" AS numeric) <= 0"
                    + " AND \"IssuanceState\" = 'NotRequired' AND \"InvoiceId\" IS NULL"
                    + " AND \"DueAtUtc\" IS NULL)");
                t.HasCheckConstraint("CK_SUB_CommissionStatements_InvoiceShape",
                    "(\"IssuanceState\" = 'Issued') = (\"InvoiceId\" IS NOT NULL)");
                // BILL-07: AmountDueAtIssue is finalized exactly
                // once by issuance — pre-credit while pending,
                // pre-credit minus applied credits once issued,
                // zero when no invoice exists.
                t.HasCheckConstraint("CK_SUB_CommissionStatements_AmountDueAtIssue",
                    "(\"IssuanceState\" = 'NotRequired'"
                    + " AND CAST(\"CommissionCreditApplied\" AS numeric) = 0"
                    + " AND CAST(\"OverpaymentCreditApplied\" AS numeric) = 0"
                    + " AND CAST(\"AmountDueAtIssue\" AS numeric) = 0)"
                    + " OR (\"IssuanceState\" = 'PendingIssuance'"
                    + " AND CAST(\"CommissionCreditApplied\" AS numeric) = 0"
                    + " AND CAST(\"OverpaymentCreditApplied\" AS numeric) = 0"
                    + " AND CAST(\"AmountDueAtIssue\" AS numeric)"
                    + " = CAST(\"PreCreditNetAmount\" AS numeric))"
                    + " OR (\"IssuanceState\" = 'Issued'"
                    + " AND CAST(\"CommissionCreditApplied\" AS numeric)"
                    + " + CAST(\"OverpaymentCreditApplied\" AS numeric)"
                    + " <= CAST(\"PreCreditNetAmount\" AS numeric)"
                    + " AND CAST(\"AmountDueAtIssue\" AS numeric)"
                    + " = CAST(\"PreCreditNetAmount\" AS numeric)"
                    + " - CAST(\"CommissionCreditApplied\" AS numeric)"
                    + " - CAST(\"OverpaymentCreditApplied\" AS numeric))");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            e.Property(x => x.OperationKey).HasMaxLength(160).IsRequired();
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.IssuanceState).HasMaxLength(24).IsRequired();
            foreach (var money in new[]
                     {
                         nameof(CommissionStatement.GrossCommission),
                         nameof(CommissionStatement.ReversalTotal),
                         nameof(CommissionStatement.ManualAdjustmentNet),
                         nameof(CommissionStatement.PreCreditNetAmount),
                         nameof(CommissionStatement.CommissionCreditApplied),
                         nameof(CommissionStatement.OverpaymentCreditApplied),
                         nameof(CommissionStatement.CreditEarned),
                         nameof(CommissionStatement.AmountDueAtIssue),
                         nameof(CommissionStatement.TrialGrossCommission),
                         nameof(CommissionStatement.NonTrialGrossCommission),
                     })
                e.Property(money).HasPrecision(18, 2);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionStatements_Tenant_Id");
            e.HasIndex(x => x.OperationKey).IsUnique()
                .HasDatabaseName("UX_SUB_CommissionStatements_OperationKey");
            e.HasIndex(x => new
                    { x.TenantId, x.SubscriptionId, x.PeriodStartUtc, x.PeriodEndUtc })
                .IsUnique()
                .HasDatabaseName("UX_SUB_CommissionStatements_Tenant_Period");
            // One Final per closed Live interval; supplemental
            // finals repeat with distinct bounds/keys.
            e.HasIndex(x => x.SourceEnablementId).IsUnique()
                .HasFilter("\"Kind\" = 'Final' AND \"SourceEnablementId\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionStatements_FinalPerInterval");
            e.HasIndex(x => x.InvoiceId).IsUnique()
                .HasFilter("\"InvoiceId\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionStatements_InvoiceId");
            // CT-08 (D-176): human statement number, per-tenant
            // sequence — unique per tenant where set (two shops
            // both legitimately hold ...-0001).
            e.Property(x => x.StatementNumber).HasMaxLength(32);
            e.HasIndex(x => new { x.TenantId, x.StatementNumber }).IsUnique()
                .HasFilter("\"StatementNumber\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionStatements_StatementNumber");
            e.HasIndex(x => new { x.TenantId, x.PeriodEndUtc });
            e.HasOne<TenantSubscription>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubscriptionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CommissionEnablement>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SourceEnablementId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SubscriptionInvoice>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.InvoiceId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionTenantState>(e =>
        {
            // BILL-06 (§7.1): watermark + slice-pattern state.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionTenantStates", t =>
                t.HasCheckConstraint("CK_SUB_CommissionTenantStates_Cycle",
                    "\"SlicePatternCycle\" IS NULL OR \"SlicePatternCycle\" IN ('Monthly', 'Annual')"));
            e.HasKey(x => x.TenantId);
            e.Property(x => x.SlicePatternCycle).HasMaxLength(16);
        });
        b.Entity<CommissionCredit>(e =>
        {
            // BILL-06 (§8.5): append-only earn ledger; negative
            // statement is the only source (no ManualGrant).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionCredits", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionCredits_Amount",
                    "CAST(\"Amount\" AS numeric) > 0");
                t.HasCheckConstraint("CK_SUB_CommissionCredits_SourceKind",
                    "\"SourceKind\" = 'NegativeStatement'");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.SourceKind).HasMaxLength(24).IsRequired();
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionCredits_Tenant_Id");
            e.Property(x => x.SourceStatementId).IsRequired();
            e.HasIndex(x => x.SourceStatementId).IsUnique()
                .HasDatabaseName("UX_SUB_CommissionCredits_SourceStatementId");
            e.HasIndex(x => new { x.TenantId, x.Currency, x.CreatedAtUtc });
            e.HasOne<CommissionStatement>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SourceStatementId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionCreditApplication>(e =>
        {
            // BILL-06 schema (§8.5): insert-only FIFO applications,
            // exactly one shape — issuance (statement+invoice) XOR
            // conversion (money correction), composite FKs all
            // same-tenant Restrict.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionCreditApplications", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionCreditApplications_Amount",
                    "CAST(\"Amount\" AS numeric) > 0");
                t.HasCheckConstraint("CK_SUB_CommissionCreditApplications_Shape",
                    "((\"StatementId\" IS NOT NULL AND \"InvoiceId\" IS NOT NULL"
                    + " AND \"MoneyCorrectionId\" IS NULL)"
                    + " OR (\"StatementId\" IS NULL AND \"InvoiceId\" IS NULL"
                    + " AND \"MoneyCorrectionId\" IS NOT NULL))");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.HasAlternateKey(x => new { x.TenantId, x.Id })
                .HasName("AK_SUB_CommissionCreditApplications_Tenant_Id");
            e.HasIndex(x => new { x.MoneyCorrectionId, x.CreditId }).IsUnique()
                .HasFilter("\"MoneyCorrectionId\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionCreditApplications_ConversionCredit");
            e.HasIndex(x => new { x.TenantId, x.StatementId, x.CreditId }).IsUnique()
                .HasFilter("\"StatementId\" IS NOT NULL")
                .HasDatabaseName("UX_SUB_CommissionCreditApplications_StatementCredit");
            e.HasIndex(x => x.CreditId);
            e.HasIndex(x => new { x.TenantId, x.StatementId });
            e.HasOne<CommissionCredit>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.CreditId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CommissionStatement>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.StatementId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SubscriptionInvoice>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.InvoiceId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SubscriptionMoneyCorrection>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.MoneyCorrectionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionRefundDrive>(e =>
        {
            // BILL-06: durable pending refund-drive markers.
            // System-only RLS in the migration (sync-state
            // precedent); no tenant filter — reached only by
            // system/platform commission paths with explicit
            // tenant/order predicates.
            e.ToTable("SUB_CommissionRefundDrives");
            e.HasKey(x => x.OrderId);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.HasIndex(x => new { x.CreatedAtUtc, x.OrderId });
        });
        b.Entity<CommissionDisclosure>(e =>
        {
            // CT-03 (D-176): append-only consent records. Tenant
            // reads own rows (EF filter + RLS split policies in the
            // migration); writes only through the consent endpoint.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("SUB_CommissionDisclosures", t =>
            {
                t.HasCheckConstraint("CK_SUB_CommissionDisclosures_Kind",
                    "\"Kind\" IN ('TrialStart', 'Enablement', 'MerchantAcknowledgement')");
                t.HasCheckConstraint("CK_SUB_CommissionDisclosures_RatePercent",
                    "\"RatePercent\" IS NULL OR (CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100)");
                t.HasCheckConstraint("CK_SUB_CommissionDisclosures_Version",
                    "\"DisclosureVersion\" >= 1");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(32).IsRequired();
            e.Property(x => x.RatePercent).HasPrecision(9, 4);
            e.Property(x => x.RateSource).HasMaxLength(20);
            e.Property(x => x.EnablementMode).HasMaxLength(20);
            e.Property(x => x.DisclosureText).HasMaxLength(4000).IsRequired();
            e.Property(x => x.BranchRatesSnapshot).HasMaxLength(2000)
                .IsRequired().HasDefaultValue("");
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            // Fix cycle 1 P2: consent idempotency is a database
            // fact, not a check-then-insert race. One standing
            // record per (tenant, kind, wording, rate, source,
            // episode, branch-rate set). Null rate/episode legs
            // dedupe too: NULLS NOT DISTINCT, modelled here via
            // AreNullsDistinct(false) (Npgsql 10 supports it) so
            // the EF model/snapshot carry what the fix-cycle-1
            // migration created by raw SQL — a future scaffold
            // must not silently recreate the index without the
            // clause. No new migration: the database already has
            // exactly this index.
            e.HasIndex(x => new
            {
                x.TenantId, x.Kind, x.DisclosureVersion, x.RatePercent,
                x.RateSource, x.SubscriptionId, x.BranchRatesSnapshot,
            }).IsUnique()
                .AreNullsDistinct(false)
                .HasDatabaseName("UX_SUB_CommissionDisclosures_Consent");
            e.HasOne<TenantSubscription>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubscriptionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CommissionSyncState>(e =>
        {
            // BILL-04: sweep cursors. No tenant column and no tenant
            // filter — system-only RLS in the migration, reached
            // only by the sweep in system scope.
            e.ToTable("SUB_CommissionSyncStates");
            e.HasKey(x => x.Stream);
            e.Property(x => x.Stream).HasMaxLength(40).IsRequired();
            e.Property(x => x.LastError).HasMaxLength(500);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        DeriveStatementTrialSplit();
        EnsurePublishedVersionsAreImmutable();
        EnsureCommissionRatesAreAppendOnly();
        EnsureCommissionFinancialRowsAreAppendOnly();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        DeriveStatementTrialSplit();
        await EnsurePublishedVersionsAreImmutableAsync(cancellationToken);
        EnsureCommissionRatesAreAppendOnly();
        EnsureCommissionFinancialRowsAreAppendOnly();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // CT-02 (D-176): a statement inserted without a recorded trial
    // split (split 0/0, gross above 0) is a pre-CT/legacy shape —
    // its gross is non-trial by definition, matching the migration
    // backfill. The engine always stamps the real split on claim;
    // this only keeps the footing check honest for other inserts.
    private void DeriveStatementTrialSplit()
    {
        foreach (var entry in ChangeTracker.Entries<CommissionStatement>()
                     .Where(x => x.State == EntityState.Added))
        {
            var st = entry.Entity;
            if (st.TrialGrossCommission == 0m
                && st.NonTrialGrossCommission == 0m
                && st.GrossCommission != 0m)
                st.NonTrialGrossCommission = st.GrossCommission;
        }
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

    // BILL-02 §1.2/§3.1: commission rate rows are append-only financial
    // facts. The only legal mutations are the §3.3 transitions, which
    // touch only EffectiveToUtc / CancelledAtUtc: closing a current
    // row, predecessor EffectiveToUtc adjustment while its successor
    // is still scheduled (the boundary is still in the future), and
    // cancelling a scheduled or same-tick row. Everything else is
    // refused here so no code path can rewrite rate history:
    // deleting a row, editing scope/rate/reason/identity, reopening a
    // closed row (EffectiveToUtc back to null), rewriting the
    // EffectiveToUtc of a row that has already ended, cancelling an
    // ended row (that would retroactively erase it from resolution),
    // touching a cancelled row at all (cancellation is set-once and
    // terminal), closing and cancelling in one write, or an interval
    // whose To is not after its From.
    private void EnsureCommissionRatesAreAppendOnly()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var entry in ChangeTracker.Entries<CommissionRate>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission rate rows are append-only and cannot be deleted; clear the rate instead.");
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.EffectiveToUtc is { } addedTo && addedTo <= entry.Entity.EffectiveFromUtc)
                    throw new InvalidOperationException(
                        "A commission rate interval must end after it starts (EffectiveToUtc must be after EffectiveFromUtc).");
                continue;
            }
            if (entry.State != EntityState.Modified) continue;
            foreach (var property in entry.Properties)
            {
                if (property.Metadata.Name is nameof(CommissionRate.EffectiveToUtc)
                    or nameof(CommissionRate.CancelledAtUtc))
                    continue;
                if (!Equals(property.OriginalValue, property.CurrentValue))
                    throw new InvalidOperationException(
                        $"Commission rate rows are append-only; {property.Metadata.Name} cannot be changed after insert.");
            }

            var from = entry.Property(x => x.EffectiveFromUtc).OriginalValue;
            var originalTo = entry.Property(x => x.EffectiveToUtc).OriginalValue;
            var newTo = entry.Property(x => x.EffectiveToUtc).CurrentValue;
            var originalCancelled = entry.Property(x => x.CancelledAtUtc).OriginalValue;
            var newCancelled = entry.Property(x => x.CancelledAtUtc).CurrentValue;
            var toChanged = newTo != originalTo;
            var cancelChanged = newCancelled != originalCancelled;

            if (originalCancelled is not null && (toChanged || cancelChanged))
                throw new InvalidOperationException(
                    "A cancelled commission rate row is terminal; CancelledAtUtc is set once and the row cannot be changed again.");
            if (toChanged && cancelChanged)
                throw new InvalidOperationException(
                    "A commission rate row is either closed or cancelled in one write, never both.");
            // Ended = its interval already ran out before this write.
            // The close transition itself (open or future boundary
            // moving to now / a new future boundary) is the one legal
            // rewrite; once ended, the boundary is history.
            var ended = originalTo is { } boundary && boundary <= now;
            if (toChanged)
            {
                if (newTo is null)
                    throw new InvalidOperationException(
                        "A closed commission rate row cannot be reopened (EffectiveToUtc cannot go back to null); set a new rate instead.");
                if (newTo <= from)
                    throw new InvalidOperationException(
                        "A commission rate interval must end after it starts (EffectiveToUtc must be after EffectiveFromUtc).");
                if (ended)
                    throw new InvalidOperationException(
                        "An ended commission rate row's EffectiveToUtc is history and cannot be rewritten.");
            }
            if (cancelChanged && ended)
                throw new InvalidOperationException(
                    "An ended commission rate row cannot be cancelled; its interval already governed past orders.");
        }
    }

    // BILL-02 §1.2: commission financial rows are append-only facts.
    // Accruals and adjustments: no deletion, no edit except the
    // claim stamp (StatementId/StatementedAtUtc paired, from null,
    // once — BILL-06/07), born unclaimed, and a shadow row can
    // never be claimed.
    // Enablements: no deletion; closing fields move only in the
    // one close transition (open -> ToUtc set), never while the
    // interval stays open and never after it closed. Exceptions:
    // capture fields (tenant/order/completion/shadow/episode/
    // first-seen) are immutable, deletion is refused, a closed
    // exception is terminal, and resolution fields are written
    // only in the closing write. Sync states are cursors and are
    // not guarded here.
    private void EnsureCommissionFinancialRowsAreAppendOnly()
    {
        foreach (var entry in ChangeTracker.Entries<CommissionAccrual>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission accruals are append-only financial facts and cannot be deleted.");
            if (entry.State == EntityState.Added)
            {
                EnsureClaimShape(entry.Entity.IsShadow, entry.Entity.StatementId,
                    entry.Entity.StatementedAtUtc);
                continue;
            }
            if (entry.State != EntityState.Modified) continue;
            foreach (var property in entry.Properties)
            {
                if (property.Metadata.Name is nameof(CommissionAccrual.StatementId)
                    or nameof(CommissionAccrual.StatementedAtUtc))
                {
                    if (property.OriginalValue is not null
                        && !Equals(property.OriginalValue, property.CurrentValue))
                        throw new InvalidOperationException(
                            "A claimed commission accrual cannot be re-claimed or unclaimed; corrections flow forward.");
                    continue;
                }
                if (!Equals(property.OriginalValue, property.CurrentValue))
                    throw new InvalidOperationException(
                        $"Commission accruals are append-only; {property.Metadata.Name} cannot be changed after insert.");
            }
            EnsureClaimShape(entry.Entity.IsShadow, entry.Entity.StatementId,
                entry.Entity.StatementedAtUtc);
        }
        foreach (var entry in ChangeTracker.Entries<CommissionAdjustment>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission adjustments are append-only financial facts and cannot be deleted; post a correcting adjustment instead.");
            if (entry.State == EntityState.Added)
            {
                // Born unclaimed: claiming is the BILL-06/07
                // statement transaction's stamp, never an insert
                // that fabricates statement membership.
                if (entry.Entity.StatementId is not null
                    || entry.Entity.StatementedAtUtc is not null)
                    throw new InvalidOperationException(
                        "A commission adjustment is created unstatemented; the claim stamp is written only by statement generation.");
                continue;
            }
            if (entry.State != EntityState.Modified) continue;
            foreach (var property in entry.Properties)
            {
                if (property.Metadata.Name is nameof(CommissionAdjustment.StatementId)
                    or nameof(CommissionAdjustment.StatementedAtUtc))
                {
                    if (property.OriginalValue is not null
                        && !Equals(property.OriginalValue, property.CurrentValue))
                        throw new InvalidOperationException(
                            "A claimed commission adjustment cannot be re-claimed or unclaimed; corrections flow forward.");
                    continue;
                }
                if (!Equals(property.OriginalValue, property.CurrentValue))
                    throw new InvalidOperationException(
                        $"Commission adjustments are append-only; {property.Metadata.Name} cannot be changed after insert.");
            }
            EnsureClaimShape(entry.Entity.IsShadow, entry.Entity.StatementId,
                entry.Entity.StatementedAtUtc);
        }
        foreach (var entry in ChangeTracker.Entries<CommissionStatement>())
        {
            // BILL-06: statements are never voided/reopened/
            // deleted. The one legal mutation is the BILL-07
            // issuance transition PendingIssuance → Issued
            // stamping invoice/due/credit-applied exactly once;
            // period, totals, counts and claim facts never move.
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission statements are issued financial facts and cannot be deleted or voided; corrections flow forward.");
            if (entry.State != EntityState.Modified) continue;
            var originalState = entry.Property(x => x.IssuanceState).OriginalValue;
            if (originalState != "PendingIssuance"
                || entry.Entity.IssuanceState != "Issued"
                || entry.Entity.InvoiceId is null)
                throw new InvalidOperationException(
                    "A commission statement changes only in the PendingIssuance to Issued transition that stamps its invoice.");
            foreach (var property in entry.Properties)
            {
                if (property.Metadata.Name is nameof(CommissionStatement.IssuanceState)
                    or nameof(CommissionStatement.InvoiceId)
                    or nameof(CommissionStatement.DueAtUtc)
                    or nameof(CommissionStatement.CommissionCreditApplied)
                    or nameof(CommissionStatement.OverpaymentCreditApplied)
                    or nameof(CommissionStatement.AmountDueAtIssue))
                    continue;
                if (!Equals(property.OriginalValue, property.CurrentValue))
                    throw new InvalidOperationException(
                        $"Commission statements are insert-only; {property.Metadata.Name} cannot be changed after issue.");
            }
        }
        foreach (var entry in ChangeTracker.Entries<CommissionCredit>())
        {
            if (entry.State is EntityState.Deleted or EntityState.Modified)
                throw new InvalidOperationException(
                    "Commission credit earns are append-only ledger facts and cannot be changed or deleted.");
        }
        foreach (var entry in ChangeTracker.Entries<CommissionDisclosure>())
        {
            // CT-03: consent records are append-only proof.
            if (entry.State is EntityState.Deleted or EntityState.Modified)
                throw new InvalidOperationException(
                    "Commission disclosure records are append-only consent proof and cannot be changed or deleted.");
        }
        foreach (var entry in ChangeTracker.Entries<CommissionCreditApplication>())
        {
            if (entry.State is EntityState.Deleted or EntityState.Modified)
                throw new InvalidOperationException(
                    "Commission credit applications are insert-only ledger facts and cannot be changed or deleted.");
        }
        foreach (var entry in ChangeTracker.Entries<CommissionEnablement>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission enablement intervals are eligibility history and cannot be deleted; disable instead.");
            if (entry.State == EntityState.Added)
            {
                // Intervals are born open; a row inserted already
                // closed would fabricate eligibility history.
                if (entry.Entity.ToUtc is not null || entry.Entity.ClosedBy is not null
                    || entry.Entity.ClosedAtUtc is not null
                    || entry.Entity.FinalStatementState is not null
                    || entry.Entity.FinalForceRequested)
                    throw new InvalidOperationException(
                        "A commission enablement interval is created open; closing fields are written only by the close transition.");
                continue;
            }
            if (entry.State != EntityState.Modified) continue;
            var wasOpen = entry.Property(x => x.ToUtc).OriginalValue is null;
            var closingNow = wasOpen && entry.Entity.ToUtc is not null;
            // BILL-07 P1-1: the one post-close mutation — recording a
            // GenerateFinal force decision (false→true, nothing else)
            // on a closed Live interval, so a forced zero-row final
            // derives as decided. Force can never be un-recorded.
            if (!wasOpen && !closingNow
                && entry.Entity.Mode == CommissionEnablementModes.Live
                && !entry.Property(x => x.FinalForceRequested).OriginalValue
                && entry.Entity.FinalForceRequested
                && entry.Properties.All(property =>
                    property.Metadata.Name == nameof(CommissionEnablement.FinalForceRequested)
                    || Equals(property.OriginalValue, property.CurrentValue)))
                continue;
            foreach (var property in entry.Properties)
            {
                if (Equals(property.OriginalValue, property.CurrentValue)) continue;
                var closingField = property.Metadata.Name is nameof(CommissionEnablement.ToUtc)
                    or nameof(CommissionEnablement.ClosedBy)
                    or nameof(CommissionEnablement.ClosedAtUtc)
                    or nameof(CommissionEnablement.FinalStatementState)
                    or nameof(CommissionEnablement.FinalForceRequested);
                if (!closingField || !closingNow)
                    throw new InvalidOperationException(
                        $"Commission enablement closing fields move only in the close transition; {property.Metadata.Name} cannot be changed while the interval stays open or after it closed.");
            }
            if (closingNow)
            {
                var from = entry.Property(x => x.FromUtc).OriginalValue;
                if (entry.Entity.ToUtc is { } to && to <= from)
                    throw new InvalidOperationException(
                        "A commission enablement interval must end after it starts (ToUtc must be after FromUtc).");
                if (entry.Entity.ClosedAtUtc is null)
                    throw new InvalidOperationException(
                        "Closing a commission enablement interval stamps ClosedAtUtc in the same write.");
                // Pending-final intent exists only for Live closes.
                var mode = entry.Property(x => x.Mode).OriginalValue;
                if (mode != CommissionEnablementModes.Live
                    && (entry.Entity.FinalStatementState is not null
                        || entry.Entity.FinalForceRequested))
                    throw new InvalidOperationException(
                        "Only a Live commission interval close records a pending-final intent.");
            }
        }
        foreach (var entry in ChangeTracker.Entries<CommissionException>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException(
                    "Commission exceptions are financial history and cannot be deleted; waive or recover instead.");
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.Status != "Open"
                    || entry.Entity.ResolutionKind is not null
                    || entry.Entity.ResolvedAccrualId is not null
                    || entry.Entity.ResolvedBy is not null
                    || entry.Entity.ResolvedAtUtc is not null
                    || entry.Entity.ResolutionNote is not null
                    || entry.Entity.ResolutionIdempotencyKey is not null
                    || entry.Entity.ResolutionFingerprint is not null)
                    throw new InvalidOperationException(
                        "A commission exception is created Open with no resolution fields; resolution is written only by the closing transition.");
                continue;
            }
            if (entry.State != EntityState.Modified) continue;
            // Capture fields: what was true at first attempt never
            // moves (episode/shadow capture is the P0-2 invariant).
            foreach (var name in new[]
                     {
                         nameof(CommissionException.TenantId),
                         nameof(CommissionException.OrderId),
                         nameof(CommissionException.CompletedAtUtc),
                         nameof(CommissionException.IsShadow),
                         nameof(CommissionException.SubscriptionId),
                         nameof(CommissionException.PlanVersionId),
                         nameof(CommissionException.FirstSeenAtUtc),
                         nameof(CommissionException.SubscriptionStatusAtCompletion),
                         nameof(CommissionException.IsTrialAtCompletion),
                     })
            {
                var property = entry.Property(name);
                if (!Equals(property.OriginalValue, property.CurrentValue))
                    throw new InvalidOperationException(
                        $"Commission exception capture fields are immutable; {name} cannot be changed after first attempt.");
            }
            var originalStatus = entry.Property(x => x.Status).OriginalValue;
            if (originalStatus != "Open")
            {
                if (entry.Properties.Any(x => !Equals(x.OriginalValue, x.CurrentValue)))
                    throw new InvalidOperationException(
                        "A closed commission exception is terminal and cannot be changed.");
                continue;
            }
            var closingNow = entry.Entity.Status != "Open";
            if (!closingNow)
            {
                foreach (var name in new[]
                         {
                             nameof(CommissionException.ResolutionKind),
                             nameof(CommissionException.ResolvedAccrualId),
                             nameof(CommissionException.ResolvedBy),
                             nameof(CommissionException.ResolvedAtUtc),
                             nameof(CommissionException.ResolutionNote),
                             nameof(CommissionException.ResolutionIdempotencyKey),
                             nameof(CommissionException.ResolutionFingerprint),
                         })
                {
                    var property = entry.Property(name);
                    if (!Equals(property.OriginalValue, property.CurrentValue))
                        throw new InvalidOperationException(
                            $"Commission exception resolution fields are written only when it closes; {name} cannot change while it stays Open.");
                }
                continue;
            }
            // Closing write shape: kind + stamp always; Resolved
            // names its accrual, Waived never does.
            if (entry.Entity.ResolutionKind is null || entry.Entity.ResolvedAtUtc is null)
                throw new InvalidOperationException(
                    "Closing a commission exception stamps ResolutionKind and ResolvedAtUtc in the same write.");
            if (entry.Entity.Status == "Resolved" && entry.Entity.ResolvedAccrualId is null)
                throw new InvalidOperationException(
                    "A Resolved commission exception must name the accrual that resolved it.");
            if (entry.Entity.Status == "Waived" && entry.Entity.ResolvedAccrualId is not null)
                throw new InvalidOperationException(
                    "A Waived commission exception cannot name an accrual; the order was never charged.");
        }
    }

    private static void EnsureClaimShape(bool isShadow, Guid? statementId,
        DateTime? statementedAtUtc)
    {
        if ((statementId is null) != (statementedAtUtc is null))
            throw new InvalidOperationException(
                "A commission claim stamps StatementId and StatementedAtUtc together, never one without the other.");
        if (isShadow && statementId is not null)
            throw new InvalidOperationException(
                "A shadow commission row can never be claimed onto a statement.");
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
