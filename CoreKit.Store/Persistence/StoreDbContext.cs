using CoreKit.Store.Contracts;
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
    public DbSet<BranchSection> BranchSections => Set<BranchSection>();
    public DbSet<BranchTable> BranchTables => Set<BranchTable>();
    public DbSet<BranchTableQr> BranchTableQrs => Set<BranchTableQr>();
    public DbSet<StoreQr> StoreQrs => Set<StoreQr>();
    public DbSet<StorefrontConfig> StorefrontConfigs => Set<StorefrontConfig>();
    public DbSet<StoreCustomerPolicy> CustomerPolicies => Set<StoreCustomerPolicy>();
    public DbSet<StoreCustomerPolicyVersion> CustomerPolicyVersions => Set<StoreCustomerPolicyVersion>();
    public DbSet<StoreDomain> StoreDomains => Set<StoreDomain>();
    public DbSet<StoreSlugAlias> SlugAliases => Set<StoreSlugAlias>();
    public DbSet<StoreAuditLog> AuditLogs => Set<StoreAuditLog>();
    public DbSet<StoreBoundary> Boundaries => Set<StoreBoundary>();
    public DbSet<BranchDineInVerification> BranchDineInVerifications => Set<BranchDineInVerification>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<Domain.Store>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_Stores", t =>
            {
                // The primary-location marker rules the service validates,
                // restated as database backstops — the branch marker's
                // exact shape (paired + CAST range checks, provider-safe).
                t.HasCheckConstraint("CK_STO_Stores_CoordinatesPaired",
                    "(\"Latitude\" IS NULL AND \"Longitude\" IS NULL) OR (\"Latitude\" IS NOT NULL AND \"Longitude\" IS NOT NULL)");
                t.HasCheckConstraint("CK_STO_Stores_LatitudeRange",
                    "\"Latitude\" IS NULL OR (CAST(\"Latitude\" AS NUMERIC) >= -90 AND CAST(\"Latitude\" AS NUMERIC) <= 90)");
                t.HasCheckConstraint("CK_STO_Stores_LongitudeRange",
                    "\"Longitude\" IS NULL OR (CAST(\"Longitude\" AS NUMERIC) >= -180 AND CAST(\"Longitude\" AS NUMERIC) <= 180)");
                // Announcement line cap (Phase 1), restated as a backstop.
                t.HasCheckConstraint("CK_STO_Stores_AnnouncementLength",
                    "\"AnnouncementText\" IS NULL OR length(\"AnnouncementText\") <= 80");
            });
            e.HasKey(x => x.Id);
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
            e.Property(x => x.FacebookUrl).HasMaxLength(500);
            e.Property(x => x.InstagramUrl).HasMaxLength(500);
            e.Property(x => x.TiktokUrl).HasMaxLength(500);
            e.Property(x => x.YoutubeUrl).HasMaxLength(500);
            e.Property(x => x.AnnouncementText).HasMaxLength(80);
            e.Property(x => x.ShowCover).HasDefaultValue(true);
            e.Property(x => x.Latitude).HasPrecision(8, 6);
            e.Property(x => x.Longitude).HasPrecision(9, 6);
            e.Property(x => x.DefaultCurrency).HasMaxLength(3).IsRequired();
            e.Property(x => x.DefaultLocale).HasMaxLength(16).IsRequired();
            // Tax rate (D-118): a percentage with two decimal places
            // (numeric(5,2) holds 0.00–100.00 exactly); range validity is
            // enforced by the tax operation — no check constraint on a
            // decimal column (the house provider lesson).
            e.Property(x => x.TaxRatePercent).HasPrecision(5, 2);
            // Service-charge rate (D-133, A-05): a percentage with two
            // decimal places (numeric(5,2) holds 0.00–100.00 exactly),
            // twin of the tax rate; range validity is enforced by the
            // service-charge operation — no check constraint on a
            // decimal column (the house provider lesson).
            e.Property(x => x.ServiceChargeRatePercent).HasPrecision(5, 2);
            // Discount-approval threshold (D-124, B-03): a nullable
            // percentage, numeric(5,2) like the tax rate; null = no
            // approval tier. Range validity is enforced by the dedicated
            // operation — no check constraint on a decimal column.
            e.Property(x => x.DiscountApprovalThresholdPercent).HasPrecision(5, 2);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // The model's cardinal rule (D-048): exactly one store per tenant.
            e.HasIndex(x => x.TenantId).IsUnique();
            // The public slug namespace is global, not per-tenant.
            e.HasIndex(x => x.Slug).IsUnique();
            e.HasIndex(x => x.Status);
            // F-06: alternate key so children can FK on (TenantId, StoreId)
            // and a branch can never point at another tenant's store.
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.HasMany(x => x.SlugAliases).WithOne(x => x.Store).HasForeignKey(x => x.StoreId).OnDelete(DeleteBehavior.Cascade);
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
            // F-06 composite FK: (TenantId, StoreId) -> store (TenantId, Id).
            e.HasOne(x => x.Store).WithMany(x => x.Branches)
                .HasForeignKey(x => new { x.TenantId, x.StoreId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.HasAlternateKey(x => new { x.StoreId, x.Id });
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
                // The service rejects a zero-length interval (StoreService.Hours
                // ValidateIntervalSet: OpensAt == ClosesAt has no 24-hour encoding);
                // this is its database backstop (DBA-9), the sibling shape checks'
                // missing counterpart. Portability: the check needs only
                // DISTINCTNESS, never ordering. PostgreSQL stores TimeOnly as a
                // native time; SQLite stores it as TEXT in EF Core's one canonical
                // format, so two equal times always store identically and two
                // different times never collide — a bare <> is exact on both.
                // (The ST-03 CAST lesson was about RANGE comparisons over
                // decimal-as-TEXT, where ordering breaks; inequality does not
                // depend on ordering, so no CAST is needed or wanted here.)
                t.HasCheckConstraint("CK_STO_BranchHours_NonZeroLength",
                    "\"OpenTime\" <> \"CloseTime\"");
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
        b.Entity<BranchSection>(e =>
        {
            // No tenant filter — grandchild discipline (STR-SEC-004): sections are
            // reached through the tenant-filtered branch, and every service read
            // loads them by a BranchId resolved inside the caller's tenant scope.
            e.ToTable("STO_BranchSections");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.NormalizedName).HasMaxLength(160).IsRequired();
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // A section's name is taken within its branch for as long as the
            // section exists — active or not (STR-DB-004 states this unique
            // without the active-only qualifier it gives tables; rename frees
            // it). On the NORMALIZED name (2026-12-16) so case/whitespace
            // variants are duplicates structurally, races included.
            e.HasIndex(x => new { x.BranchId, x.NormalizedName }).IsUnique();
            e.HasAlternateKey(x => new { x.BranchId, x.Id });
            e.HasOne(x => x.Branch).WithMany(x => x.Sections).HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<BranchTable>(e =>
        {
            // No tenant filter — same grandchild discipline as sections.
            e.ToTable("STO_BranchTables", t =>
            {
                // Capacity, when asserted, is a real seat count (service-validated
                // 1–100; this backstop only excludes the nonsense values). A
                // NULL-only comparison — provider-safe without CAST.
                t.HasCheckConstraint("CK_STO_BranchTables_CapacityPositive",
                    "\"Capacity\" IS NULL OR \"Capacity\" >= 1");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.NormalizedName).HasMaxLength(160).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(500);
            // Guest-ordering pause (2027-01-02): existing tables are
            // not paused — the column default is the existing-row truth.
            e.Property(x => x.OrderingPaused).HasDefaultValue(false);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // Unique among ACTIVE tables only (STR-FR-021): deactivation frees
            // the name for reuse. Bare-boolean filter — the portable form the
            // ST-06 special-hours marker index already ships. On the
            // NORMALIZED name (2026-12-16): case/whitespace variants are
            // duplicates structurally, races included.
            e.HasIndex(x => new { x.BranchId, x.NormalizedName }).IsUnique().HasFilter("\"IsActive\"");
            e.HasIndex(x => new { x.BranchId, x.IsActive });
            e.HasIndex(x => new { x.BranchId, x.SectionId });
            e.HasOne(x => x.Branch).WithMany(x => x.Tables).HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Cascade);
            // F-06: a table's section must belong to the SAME branch —
            // composite FK (BranchId, SectionId) -> section (BranchId, Id).
            // Nullable SectionId keeps the FK optional (MATCH SIMPLE).
            e.HasOne(x => x.Section).WithMany(x => x.Tables)
                .HasForeignKey(x => new { x.BranchId, x.SectionId })
                .HasPrincipalKey(x => new { x.BranchId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<BranchTableQr>(e =>
        {
            // No tenant filter BY DESIGN: QR validation starts from the token,
            // not from a tenant context — the row's chain (table → branch →
            // store) is what ESTABLISHES tenancy (see StoreResolver). This is the
            // third sanctioned filter exception beside slug resolution and the
            // explicit-tenant resolver contracts (STR-SEC-006, D-052).
            e.ToTable("STO_BranchTableQrs", t =>
            {
                // The status vocabulary and the hash shape as database backstops
                // (the DayOfWeek IN-list precedent; length() exists on both
                // PostgreSQL and SQLite).
                t.HasCheckConstraint("CK_STO_BranchTableQrs_Status",
                    "\"Status\" IN ('Active','Revoked')");
                t.HasCheckConstraint("CK_STO_BranchTableQrs_TokenHashLength",
                    "length(\"TokenHash\") = 64");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.RevocationReason).HasMaxLength(80);
            // The unique index IS the validation hot path (STR-DB-005): one
            // equality probe answers "was this token ever issued here".
            e.HasIndex(x => x.TokenHash).IsUnique();
            // One live code per table, structural (STR-DB-005): the partial
            // unique makes a second Active row impossible on either provider.
            e.HasIndex(x => x.TableId).IsUnique().HasFilter("\"Status\" = 'Active'");
            e.HasIndex(x => x.BranchId);
            e.HasOne(x => x.Table).WithMany(x => x.Qrs).HasForeignKey(x => x.TableId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StoreQr>(e =>
        {
            // No tenant filter BY DESIGN — the fourth sanctioned exception,
            // on exactly the BranchTableQr grounds (STR-SEC-006, D-134):
            // QR resolution starts from the token, not from a tenant
            // context — the row's chain (StoreId → store) is what
            // ESTABLISHES tenancy (see StoreResolver). Management access
            // never touches this set directly: it resolves the
            // tenant-filtered store/branch first, then loads QR rows by
            // StoreId/BranchId (the branch-grandchild discipline).
            e.ToTable("STO_StoreQrs", t =>
            {
                // The status/scope vocabularies, the hash shape and the
                // scope/pairing rule as database backstops (the
                // BranchTableQr precedent; length() exists on both
                // PostgreSQL and SQLite, and the pairing check needs only
                // NULL comparisons — provider-safe).
                t.HasCheckConstraint("CK_STO_StoreQrs_Status",
                    "\"Status\" IN ('Active','Revoked')");
                t.HasCheckConstraint("CK_STO_StoreQrs_Scope",
                    "\"Scope\" IN ('Store','Branch')");
                t.HasCheckConstraint("CK_STO_StoreQrs_TokenHashLength",
                    "length(\"TokenHash\") = 64");
                t.HasCheckConstraint("CK_STO_StoreQrs_ScopePairing",
                    "(\"Scope\" = 'Store' AND \"BranchId\" IS NULL) OR (\"Scope\" = 'Branch' AND \"BranchId\" IS NOT NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.RevocationReason).HasMaxLength(80);
            // The unique index IS the resolution hot path: one equality
            // probe answers "was this token ever issued here".
            e.HasIndex(x => x.TokenHash).IsUnique();
            // One live code per scope target, structural: the partial
            // uniques make a second Active row impossible on either
            // provider. SQLite's filtered-index semantics need the Scope
            // literal in the filter alongside the status (a nullable
            // BranchId cannot be the store-scope filter there), so both
            // filters carry their scope term.
            e.HasIndex(x => x.StoreId).IsUnique()
                .HasFilter("\"Scope\" = 'Store' AND \"Status\" = 'Active'");
            e.HasIndex(x => x.BranchId).IsUnique()
                .HasFilter("\"Scope\" = 'Branch' AND \"Status\" = 'Active'");
            e.HasIndex(x => x.StoreId);
            e.HasIndex(x => x.BranchId);
            // Cascade mirrors the slug-alias cascade (stores are never
            // hard-deleted in the service, so this is a backstop only);
            // Restrict on the branch mirrors the table→section posture
            // for optional parents.
            e.HasOne(x => x.Store).WithMany().HasForeignKey(x => x.StoreId).OnDelete(DeleteBehavior.Cascade);
            // F-06: branch-scope QR's branch must belong to its store.
            e.HasOne(x => x.Branch).WithMany()
                .HasForeignKey(x => new { x.StoreId, x.BranchId })
                .HasPrincipalKey(x => new { x.StoreId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<StorefrontConfig>(e =>
        {
            // Denormalized TenantId carries the same fail-closed filter as
            // the branch rows (STR-SEC-004). Classification (a)
            // tenant-direct for the RLS gate package.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_StorefrontConfigs", t =>
            {
                // F-20: bounded theme JSON (generous cap).
                t.HasCheckConstraint("CK_STO_StorefrontConfigs_JsonLength",
                    "(\"DraftJson\" IS NULL OR length(\"DraftJson\") <= 65536) AND (\"PublishedJson\" IS NULL OR length(\"PublishedJson\") <= 65536) AND (\"PreviousPublishedJson\" IS NULL OR length(\"PreviousPublishedJson\") <= 65536)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // One config row per store, structurally.
            e.HasIndex(x => x.StoreId).IsUnique();
            e.HasIndex(x => x.TenantId);
            // F-06 composite tenant FK.
            e.HasOne(x => x.Store).WithMany()
                .HasForeignKey(x => new { x.TenantId, x.StoreId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StoreCustomerPolicy>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_CustomerPolicies", t => t.HasCheckConstraint("CK_STO_CustomerPolicies_DraftLength",
                "\"DraftContent\" IS NULL OR length(\"DraftContent\") <= 40000"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24).IsRequired();
            e.Property(x => x.DraftContent).HasMaxLength(40000);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.StoreId, x.Kind }).IsUnique();
            e.HasIndex(x => x.TenantId);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.HasOne(x => x.Store).WithMany().HasForeignKey(x => new { x.TenantId, x.StoreId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            // Publication pointer: composite tenant FK to the version row.
            // Restrict — a pointed-at version cannot be deleted under the
            // pointer (tenant purge clears pointers first).
            e.HasOne(x => x.CurrentVersion).WithMany()
                .HasForeignKey(x => new { x.TenantId, x.CurrentVersionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<StoreCustomerPolicyVersion>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_CustomerPolicyVersions", t =>
            {
                t.HasCheckConstraint("CK_STO_CustomerPolicyVersions_ContentLength",
                    "length(\"Content\") BETWEEN 1 AND 40000");
                // Hash shape backstop, portable PostgreSQL/SQLite:
                // exactly 64 chars and trim(..., hex-alphabet) empties it
                // iff every character is lowercase hex (any non-hex
                // character anywhere survives the trim).
                t.HasCheckConstraint("CK_STO_CustomerPolicyVersions_ContentSha256Hex",
                    "length(\"ContentSha256\") = 64 AND trim(\"ContentSha256\", '0123456789abcdef') = ''");
                t.HasCheckConstraint("CK_STO_CustomerPolicyVersions_VersionPositive",
                    "\"Version\" > 0");
            });
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24).IsRequired();
            e.Property(x => x.Content).HasMaxLength(40000).IsRequired();
            e.Property(x => x.ContentSha256).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.StoreId, x.Kind, x.Version }).IsUnique();
            e.HasIndex(x => x.TenantId);
            e.HasOne(x => x.Policy).WithMany(x => x.Versions)
                .HasForeignKey(x => new { x.TenantId, x.PolicyId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Domain.Store>().WithMany().HasForeignKey(x => new { x.TenantId, x.StoreId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StoreDomain>(e =>
        {
            // Tenant filter for the tenant plane; anonymous resolution and
            // the platform read bypass it deliberately with IgnoreQueryFilters
            // + an explicit host/tenant predicate (the resolver discipline).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_StoreDomains", t =>
            {
                // The status vocabulary and the hash shape as database
                // backstops (the StoreQr precedent).
                t.HasCheckConstraint("CK_STO_StoreDomains_Status",
                    "\"Status\" IN ('Pending','Verified','Active')");
                t.HasCheckConstraint("CK_STO_StoreDomains_TokenHashLength",
                    "length(\"VerificationTokenHash\") = 64");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Host).HasMaxLength(253).IsRequired();
            e.Property(x => x.VerificationTokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // A hostname names exactly one store on the whole platform.
            e.HasIndex(x => x.Host).IsUnique();
            e.HasIndex(x => x.TenantId);
            // At most one primary per store, structurally (bare-boolean
            // filter — the portable form the table-name index ships).
            e.HasIndex(x => x.StoreId).IsUnique().HasFilter("\"IsPrimary\"");
            // F-06 composite tenant FK: a domain can never name another
            // tenant's store.
            e.HasOne(x => x.Store).WithMany()
                .HasForeignKey(x => new { x.TenantId, x.StoreId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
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
        b.Entity<StoreBoundary>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_StoreBoundaries", t =>
            {
                t.HasCheckConstraint("CK_STO_StoreBoundaries_ShapeType",
                    "\"ShapeType\" IN ('circle','polygon')");
                t.HasCheckConstraint("CK_STO_StoreBoundaries_Shape",
                    "(\"ShapeType\" = 'circle' AND \"CenterLatitude\" IS NOT NULL AND \"CenterLongitude\" IS NOT NULL AND \"RadiusKm\" IS NOT NULL AND CAST(\"RadiusKm\" AS NUMERIC) > 0 AND \"PolygonJson\" IS NULL) OR (\"ShapeType\" = 'polygon' AND \"PolygonJson\" IS NOT NULL AND \"RadiusKm\" IS NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.ShapeType).HasMaxLength(16).IsRequired();
            e.Property(x => x.CenterLatitude).HasPrecision(9, 6);
            e.Property(x => x.CenterLongitude).HasPrecision(9, 6);
            e.Property(x => x.RadiusKm).HasPrecision(8, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // ONE boundary per store.
            e.HasIndex(x => x.StoreId).IsUnique();
            e.HasIndex(x => x.TenantId);
            // StoreId is a plain value (no FK): the boundary is deleted
            // explicitly on tenant purge, like Delivery's zones.
        });
        b.Entity<BranchDineInVerification>(e =>
        {
            // Denormalized TenantId carries the fail-closed filter
            // (STR-SEC-004, tenant-direct for RLS). The anonymous QR
            // resolver reads it with AsPlatformAdmin + explicit
            // tenant/branch predicates (the token chain's facts).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("STO_BranchDineInVerifications", t =>
            {
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_AreaMode",
                    "\"AreaMode\" IN ('disabled','radius','polygon')");
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_Policy",
                    "\"Policy\" IN ('qr_only','check','strict')");
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_ActivationMode",
                    "\"ActivationMode\" IN ('scan_and_order','waiter_activation')");
                // XOR by mode (the boundary shape precedent): radius
                // carries centre + metres and no ring; polygon the
                // ring only; disabled neither. A non-qr_only policy
                // requires a real area. NULL/range comparisons only —
                // provider-safe (CAST for the decimal centre ranges).
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_Shape",
                    "(\"AreaMode\" = 'disabled' AND \"CenterLatitude\" IS NULL AND \"CenterLongitude\" IS NULL AND \"RadiusMeters\" IS NULL AND \"PolygonJson\" IS NULL)"
                    + " OR (\"AreaMode\" = 'radius' AND \"CenterLatitude\" IS NOT NULL AND \"CenterLongitude\" IS NOT NULL AND \"RadiusMeters\" IS NOT NULL AND \"RadiusMeters\" >= 10 AND \"RadiusMeters\" <= 5000 AND \"PolygonJson\" IS NULL)"
                    + " OR (\"AreaMode\" = 'polygon' AND \"PolygonJson\" IS NOT NULL AND \"CenterLatitude\" IS NULL AND \"CenterLongitude\" IS NULL AND \"RadiusMeters\" IS NULL)");
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_PolicyArea",
                    "\"Policy\" = 'qr_only' OR \"AreaMode\" <> 'disabled'");
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_MaxAccuracy",
                    "\"MaxAccuracyMeters\" >= 10 AND \"MaxAccuracyMeters\" <= 1000");
                t.HasCheckConstraint("CK_STO_BranchDineInVerifications_CenterRange",
                    "(\"CenterLatitude\" IS NULL OR (CAST(\"CenterLatitude\" AS NUMERIC) >= -90 AND CAST(\"CenterLatitude\" AS NUMERIC) <= 90))"
                    + " AND (\"CenterLongitude\" IS NULL OR (CAST(\"CenterLongitude\" AS NUMERIC) >= -180 AND CAST(\"CenterLongitude\" AS NUMERIC) <= 180))");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.AreaMode).HasMaxLength(16).IsRequired();
            e.Property(x => x.Policy).HasMaxLength(16).IsRequired();
            // E-01: database default mirrors the entity default, so a
            // row inserted without the column (or the migration's
            // backfill of existing rows) is scan_and_order.
            e.Property(x => x.ActivationMode).HasMaxLength(32).IsRequired()
                .HasDefaultValue(DineInActivationModes.ScanAndOrder);
            e.Property(x => x.CenterLatitude).HasPrecision(9, 6);
            e.Property(x => x.CenterLongitude).HasPrecision(9, 6);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // ONE verification configuration per branch.
            e.HasIndex(x => x.BranchId).IsUnique();
            e.HasIndex(x => x.TenantId);
            // BranchId is a plain value (no FK), the boundary posture.
        });
    }
}
