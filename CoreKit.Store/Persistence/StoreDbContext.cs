using CoreKit.Store.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Persistence;

/// <summary>Store owns every table in this context and persists it in the store schema.</summary>
public sealed class StoreDbContext : DbContext
{
    public const string Schema = "store";
    public const string MigrationsHistoryTable = "__StoreMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    // The tenant is optional so design-time tooling and tests that never resolve a tenant keep
    // constructing the context exactly as before; a missing tenant makes the tenant query
    // filters below match nothing (fail closed), never everything.
    public StoreDbContext(DbContextOptions<StoreDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>
    /// Read by the tenant query filters on every query, so it follows the tenant of the moment.
    /// Null when no tenant is resolved: tenant-scoped queries then return no rows (fail closed),
    /// the same contract as the Subscription context (D-030). Deliberate cross-tenant work
    /// (the IStoreResolver contract, the global slug-namespace check) opts out per query with
    /// IgnoreQueryFilters() and always names its tenant or slug explicitly.
    /// Public because the context is sealed and EF binds the filter to this property.
    /// </summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<Domain.Store> Stores => Set<Domain.Store>();
    public DbSet<StoreBranch> Branches => Set<StoreBranch>();
    public DbSet<BranchHours> BranchHours => Set<BranchHours>();
    public DbSet<BranchSpecialHours> BranchSpecialHours => Set<BranchSpecialHours>();
    public DbSet<StoreSlugAlias> SlugAliases => Set<StoreSlugAlias>();
    public DbSet<StoreAuditLog> AuditLogs => Set<StoreAuditLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<Domain.Store>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_Stores"); e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.BusinessType).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Slug).HasMaxLength(80).IsRequired();
            e.Property(x => x.DescriptionShort).HasMaxLength(300);
            e.Property(x => x.DescriptionFull).HasMaxLength(2000);
            e.Property(x => x.LogoUrl).HasMaxLength(500);
            e.Property(x => x.CoverUrl).HasMaxLength(500);
            e.Property(x => x.Phone).HasMaxLength(32);
            e.Property(x => x.WhatsAppNumber).HasMaxLength(32);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.WebsiteUrl).HasMaxLength(500);
            e.Property(x => x.DefaultCurrency).HasMaxLength(3).IsRequired();
            e.Property(x => x.DefaultLocale).HasMaxLength(16).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // The model's cardinal rule (D-048): exactly one store per tenant.
            e.HasIndex(x => x.TenantId).IsUnique();
            // The public slug namespace is global, not per-tenant.
            e.HasIndex(x => x.Slug).IsUnique();
            e.HasIndex(x => x.Status);
            e.HasMany(x => x.SlugAliases).WithOne(x => x.Store).HasForeignKey(x => x.StoreId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Branches).WithOne(x => x.Store).HasForeignKey(x => x.StoreId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<StoreBranch>(e =>
        {
            // Denormalized TenantId carries the same fail-closed filter as the store
            // row (STR-SEC-004): no resolved tenant, no branches — never all of them.
            // Cross-store access is excluded one level up: every branch operation
            // additionally predicates on the caller's own StoreId (STR-SEC-002).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_Branches", t =>
            {
                // The marker rules the service validates (STR-FR-011), restated as
                // database backstops: ranges, and both-or-neither pairing.
                t.HasCheckConstraint("CK_STO_Branches_CoordinatesPaired",
                    "(\"Latitude\" IS NULL AND \"Longitude\" IS NULL) OR (\"Latitude\" IS NOT NULL AND \"Longitude\" IS NOT NULL)");
                // CAST keeps the range comparisons numeric on every provider: PostgreSQL
                // stores numeric natively (the cast is a no-op there), while SQLite —
                // the test provider — stores decimal as TEXT, where a bare comparison
                // against a number is always false by SQLite's type ordering and would
                // reject every valid coordinate (found by CI run #166).
                t.HasCheckConstraint("CK_STO_Branches_LatitudeRange",
                    "\"Latitude\" IS NULL OR (CAST(\"Latitude\" AS NUMERIC) >= -90 AND CAST(\"Latitude\" AS NUMERIC) <= 90)");
                t.HasCheckConstraint("CK_STO_Branches_LongitudeRange",
                    "\"Longitude\" IS NULL OR (CAST(\"Longitude\" AS NUMERIC) >= -180 AND CAST(\"Longitude\" AS NUMERIC) <= 180)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.Code).HasMaxLength(80).IsRequired();
            e.Property(x => x.Phone).HasMaxLength(32);
            e.Property(x => x.WhatsAppNumber).HasMaxLength(32);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.Country).HasMaxLength(2).IsRequired();
            e.Property(x => x.Province).HasMaxLength(80);
            e.Property(x => x.District).HasMaxLength(80);
            e.Property(x => x.City).HasMaxLength(80);
            e.Property(x => x.Locality).HasMaxLength(120);
            e.Property(x => x.Street).HasMaxLength(200);
            e.Property(x => x.Building).HasMaxLength(120);
            e.Property(x => x.Landmark).HasMaxLength(160);
            e.Property(x => x.PostalCode).HasMaxLength(16);
            e.Property(x => x.Latitude).HasPrecision(8, 6);
            e.Property(x => x.Longitude).HasPrecision(9, 6);
            e.Property(x => x.Timezone).HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // Branch public identity is unique per store, never global (D-049).
            e.HasIndex(x => new { x.StoreId, x.Code }).IsUnique();
            e.HasIndex(x => new { x.StoreId, x.Status });
            e.HasIndex(x => x.TenantId);
            // Exactly one Main among non-Closed branches (STR-FR-014): the service
            // maintains the flag; this partial unique index is the database backstop
            // that makes a second concurrent Main impossible on PostgreSQL.
            e.HasIndex(x => x.StoreId).IsUnique()
                .HasFilter("\"IsMain\" AND \"Status\" <> 'Closed'");
        });
        b.Entity<BranchHours>(e =>
        {
            // No tenant filter: hours are grandchild rows reached through the
            // tenant-filtered branch (STR-DB-003; the Subscription invoice-lines
            // precedent). Every read in the service and resolver loads them by a
            // BranchId that was itself resolved inside the caller's tenant scope.
            e.ToTable("STO_BranchHours", t =>
            {
                // The weekday is a string column (STR-DB-001 enum convention); the
                // IN-list is the portable form of STR-DB-003's "check-constrained"
                // (a text comparison — provider-safe, unlike the numeric CAST case).
                t.HasCheckConstraint("CK_STO_BranchHours_DayOfWeek",
                    "\"DayOfWeek\" IN ('Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.DayOfWeek).HasConversion<string>().HasMaxLength(16);
            // One interval may not start twice on the same weekday (STR-DB-003);
            // split shifts are multiple rows with distinct starts.
            e.HasIndex(x => new { x.BranchId, x.DayOfWeek, x.OpenTime }).IsUnique();
            e.HasOne(x => x.Branch).WithMany(x => x.Hours).HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<BranchSpecialHours>(e =>
        {
            // No tenant filter — same grandchild discipline as BranchHours.
            e.ToTable("STO_BranchSpecialHours", t =>
            {
                // The override-set shape (addendum A1) as a database backstop: a
                // row is either the closed-all-day marker (no times) or an
                // interval (both times). NULL-only comparisons — portable.
                t.HasCheckConstraint("CK_STO_BranchSpecialHours_Shape",
                    "(\"IsClosed\" AND \"OpenTime\" IS NULL AND \"CloseTime\" IS NULL) OR (NOT \"IsClosed\" AND \"OpenTime\" IS NOT NULL AND \"CloseTime\" IS NOT NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Reason).HasMaxLength(160);
            // A1 uniqueness: one interval may not start twice on the same date.
            // The marker's NULL OpenTime is distinct under unique-index semantics
            // on both providers, so marker exclusivity needs its own backstop:
            e.HasIndex(x => new { x.BranchId, x.Date, x.OpenTime }).IsUnique();
            // At most one closed marker per (branch, date).
            e.HasIndex(x => new { x.BranchId, x.Date }).IsUnique().HasFilter("\"IsClosed\"");
            e.HasOne(x => x.Branch).WithMany(x => x.SpecialHours).HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StoreSlugAlias>(e =>
        {
            // No tenant filter: aliases carry no TenantId and belong to the global slug
            // namespace — resolution and availability checks are global by design (the
            // same reason Subscription's invoice lines carry no filter). Tenant data
            // never travels through an alias row beyond the owning store's id.
            e.ToTable("STO_StoreSlugAliases"); e.HasKey(x => x.Id);
            e.Property(x => x.OldSlug).HasMaxLength(80).IsRequired();
            e.HasIndex(x => x.OldSlug).IsUnique();
            e.HasIndex(x => x.StoreId);
        });
        b.Entity<StoreAuditLog>(e =>
        {
            // The explicit CurrentTenantId != null term keeps the audit set fail-closed
            // exactly like Subscription's (D-035): no resolved tenant, no rows.
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("STO_StoreAuditLogs"); e.HasKey(x => x.Id);
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
    }
}
