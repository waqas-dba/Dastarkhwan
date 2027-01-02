using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Persistence;

/// <summary>Catalog owns every table in this context and persists it in the catalog schema.</summary>
public sealed class CatalogDbContext : DbContext
{
    public const string Schema = "catalog";
    public const string MigrationsHistoryTable = "__CatalogMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    // The tenant is optional so design-time tooling and tests that never resolve a tenant keep
    // constructing the context exactly as before; a missing tenant makes the tenant query
    // filters below match nothing (fail closed), never everything.
    public CatalogDbContext(DbContextOptions<CatalogDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>
    /// Read by the tenant query filters on every query, so it follows the tenant of the moment.
    /// Null when no tenant is resolved: tenant-scoped queries then return no rows (fail closed),
    /// the same contract as the Store and Subscription contexts (D-030). Deliberate cross-tenant
    /// work (the public-menu and order-validation resolvers) opts out per query with
    /// IgnoreQueryFilters() and always names its tenant explicitly.
    /// Public because the context is sealed and EF binds the filter to this property.
    /// </summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<CatalogProduct> Products => Set<CatalogProduct>();
    public DbSet<CatalogMenu> Menus => Set<CatalogMenu>();
    public DbSet<CatalogMenuSection> MenuSections => Set<CatalogMenuSection>();
    public DbSet<CatalogMenuItem> MenuItems => Set<CatalogMenuItem>();
    public DbSet<CatalogProductVariant> ProductVariants => Set<CatalogProductVariant>();
    public DbSet<CatalogDealComponent> DealComponents => Set<CatalogDealComponent>();
    public DbSet<CatalogModifierGroup> ModifierGroups => Set<CatalogModifierGroup>();
    public DbSet<CatalogProductModifierGroup> ProductModifierGroups => Set<CatalogProductModifierGroup>();
    public DbSet<CatalogModifier> Modifiers => Set<CatalogModifier>();
    public DbSet<CatalogBranchModifierOverride> BranchModifierOverrides => Set<CatalogBranchModifierOverride>();
    public DbSet<CatalogBranchVariantOverride> BranchVariantOverrides => Set<CatalogBranchVariantOverride>();
    public DbSet<CatalogBranchItemOverride> BranchItemOverrides => Set<CatalogBranchItemOverride>();
    public DbSet<CatalogMenuBranch> MenuBranches => Set<CatalogMenuBranch>();
    public DbSet<CatalogPublishedMenu> PublishedMenus => Set<CatalogPublishedMenu>();
    public DbSet<CatalogImportSession> ImportSessions => Set<CatalogImportSession>();
    public DbSet<CatalogImportRow> ImportRows => Set<CatalogImportRow>();
    public DbSet<CatalogBranchDifferenceBatch> BranchDifferenceBatches => Set<CatalogBranchDifferenceBatch>();
    public DbSet<CatalogAuditLog> AuditLogs => Set<CatalogAuditLog>();
    public DbSet<CatalogMenuActivityEvent> MenuActivityEvents => Set<CatalogMenuActivityEvent>();
    public DbSet<CatalogMenuActivitySeen> MenuActivitySeen => Set<CatalogMenuActivitySeen>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<CatalogProduct>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_Products", t =>
                t.HasCheckConstraint("CK_CAT_Products_BasePrice",
                    "\"BasePrice\" IS NULL OR CAST(\"BasePrice\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            // Owner ruling 2026-12-15 (corrected same day: 100, not 50):
            // descriptions are short — max 100 characters, aligned across
            // product, menu, placement override and the import staging row.
            e.Property(x => x.Description).HasMaxLength(100);
            e.Property(x => x.ImageUrl).HasMaxLength(500);
            e.Property(x => x.PrepNotes).HasMaxLength(1000);
            // Money (D-076): decimal(18,2). NO range check constraint on a decimal
            // column — SQLite stores decimal as TEXT, where a bare range comparison
            // misbehaves (the Store ST-03 CAST lesson); non-negativity is enforced
            // by the service and pinned by tests instead.
            e.Property(x => x.BasePrice).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            // Product-wise discount (2026-12-15): enabled defaults false
            // (existing rows carry no discount); type is the enum's
            // integer value; value shares the money precision (18,2) —
            // a percentage and a fixed amount are both 2 dp quantities.
            e.Property(x => x.DiscountEnabled).HasDefaultValue(false);
            e.Property(x => x.DiscountValue).HasPrecision(18, 2);
            // Deal/bundle product (2026-12-15): existing rows are standard
            // products; the composition lives in CAT_DealComponents.
            e.Property(x => x.IsDeal).HasDefaultValue(false);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.StoreId });
            e.HasIndex(x => new { x.StoreId, x.IsActive });
        });
        b.Entity<CatalogMenu>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_Menus", t =>
                t.HasCheckConstraint("CK_CAT_Menus_Status",
                    "\"Status\" IN ('Draft','Archived')"));
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.Description).HasMaxLength(100);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.StoreId });
            e.HasIndex(x => new { x.StoreId, x.DisplayOrder });
            // Exactly one default menu per store (D-076 decision 6): the service's
            // advisory-locked lazy initialization maintains it; this partial unique
            // index is the database backstop that makes a second concurrent default
            // impossible on PostgreSQL (the Store IsMain partial-index precedent).
            e.HasIndex(x => x.StoreId).IsUnique().HasFilter("\"IsDefault\"");
            e.HasMany(x => x.Sections).WithOne(x => x.Menu).HasForeignKey(x => x.MenuId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Items).WithOne(x => x.Menu).HasForeignKey(x => x.MenuId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogMenuSection>(e =>
        {
            // No tenant filter: sections are grandchild rows reached through the
            // tenant-filtered menu (the Store grandchild discipline, STR-SEC-004).
            // Every read loads them by a MenuId resolved inside the caller's scope.
            e.ToTable("CAT_MenuSections", t =>
                t.HasCheckConstraint("CK_CAT_MenuSections_ShowWindow",
                    "\"ShowFrom\" IS NULL OR \"ShowTo\" IS NULL OR \"ShowFrom\" <= \"ShowTo\""));
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.MenuId, x.Id });
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // A section's name is taken within its menu for as long as the section
            // exists — active or not (the Store branch-section rule).
            e.HasIndex(x => new { x.MenuId, x.Name }).IsUnique();
            e.HasIndex(x => new { x.MenuId, x.DisplayOrder });
        });
        b.Entity<CatalogMenuItem>(e =>
        {
            // No tenant filter — same grandchild discipline as sections.
            e.ToTable("CAT_MenuItems", t =>
                t.HasCheckConstraint("CK_CAT_MenuItems_Price",
                    "\"Price\" IS NULL OR CAST(\"Price\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.Description).HasMaxLength(100);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.MenuId, x.SectionId, x.DisplayOrder });
            // The duplicate-placement rule's database backstop (the service's
            // pre-insert check is the friendly path; these are the arbitrators a
            // concurrent insert cannot both pass). A single unique index cannot
            // express the rule: NULL SectionId values are distinct under unique
            // semantics on both providers, so the sectioned and unsectioned
            // buckets each get their own partial unique index (the Store
            // partial-index precedent). Explicit names — the property sets
            // overlap the plain index above, whose default name would collide.
            e.HasIndex(x => new { x.MenuId, x.ProductId, x.SectionId }).IsUnique()
                .HasFilter("\"SectionId\" IS NOT NULL")
                .HasDatabaseName("IX_CAT_MenuItems_MenuId_ProductId_SectionId_Unique");
            e.HasIndex(x => new { x.MenuId, x.ProductId }).IsUnique()
                .HasFilter("\"SectionId\" IS NULL")
                .HasDatabaseName("IX_CAT_MenuItems_MenuId_ProductId_Unsectioned_Unique");
            // Restrict: a product placed on a menu cannot be deleted under the
            // placement, and a section cannot be deleted under its items —
            // the section-delete operation unsections placements first
            // (2026-12-16), this FK is the backstop.
            e.HasOne(x => x.Product).WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Restrict);
            // F-06: an item's section must belong to the SAME menu.
            e.HasOne(x => x.Section).WithMany(x => x.Items)
                .HasForeignKey(x => new { x.MenuId, x.SectionId })
                .HasPrincipalKey(x => new { x.MenuId, x.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CatalogProductVariant>(e =>
        {
            // No tenant filter — grandchild discipline: variants are reached
            // through the tenant-filtered product.
            e.ToTable("CAT_ProductVariants", t =>
                t.HasCheckConstraint("CK_CAT_ProductVariants_Price",
                    "CAST(\"Price\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.ProductId, x.Name }).IsUnique();
            e.HasIndex(x => new { x.ProductId, x.DisplayOrder });
            e.HasOne(x => x.Product).WithMany(x => x.Variants).HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogDealComponent>(e =>
        {
            // No tenant filter — grandchild discipline: components are
            // reached through the tenant-filtered deal product. The RLS
            // policy chains the same way (DealProductId -> CAT_Products).
            e.ToTable("CAT_DealComponents", t =>
                t.HasCheckConstraint("CK_CAT_DealComponents_Quantity",
                    "\"Quantity\" >= 1 AND \"Quantity\" <= 20"));
            e.HasKey(x => x.Id);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // One row per (deal, component): components are distinct, the
            // quantity carries the count. The component index serves the
            // delete guard and the menus-affected-by-component bump.
            e.HasIndex(x => new { x.DealProductId, x.ComponentProductId }).IsUnique();
            e.HasIndex(x => new { x.DealProductId, x.DisplayOrder });
            e.HasIndex(x => x.ComponentProductId);
            // Deleting the deal deletes its composition (cascade);
            // deleting a component product under a live deal is refused
            // (restrict backstop behind catalog.product_in_deal).
            e.HasOne(x => x.DealProduct).WithMany(x => x.DealComponents)
                .HasForeignKey(x => x.DealProductId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ComponentProduct).WithMany()
                .HasForeignKey(x => x.ComponentProductId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CatalogModifierGroup>(e =>
        {
            // Reusable store-level groups (2026-12-16): TenantId/StoreId on
            // the row, fail-closed tenant filter like every tenant-owned
            // aggregate. ProductId is the ORIGIN food only (nullable);
            // assignments (below) are which foods use the group.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_ModifierGroups", t =>
            {
                // The selection rules the service validates (spec §7.6), restated
                // as a database backstop. INTEGER comparisons only — provider-safe
                // on PostgreSQL and SQLite alike (no decimal-as-TEXT hazard).
                t.HasCheckConstraint("CK_CAT_ModifierGroups_SelectionRules",
                    "\"MinSelections\" >= 0 AND \"MaxSelections\" >= 1 AND \"MinSelections\" <= \"MaxSelections\" AND (NOT \"IsRequired\" OR \"MinSelections\" >= 1)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // NON-unique (StoreId, Name): legacy per-food groups may share a
            // name across foods and must survive the migration; the service
            // refuses a duplicate name for any NEW create (either endpoint)
            // and any rename onto a taken name.
            e.HasIndex(x => new { x.StoreId, x.Name });
            e.HasIndex(x => new { x.StoreId, x.DisplayOrder });
            e.HasIndex(x => new { x.TenantId, x.StoreId });
            // Deleting the origin food clears the origin, never the group
            // (a shared group outlives any one food).
            e.HasOne(x => x.Product).WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<CatalogProductModifierGroup>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // tenant-filtered product/group. One row per (food, group);
            // both legs cascade (deleting either side removes only the
            // assignment).
            e.ToTable("CAT_ProductModifierGroups"); e.HasKey(x => x.Id);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.ProductId, x.GroupId }).IsUnique();
            e.HasIndex(x => new { x.ProductId, x.DisplayOrder });
            e.HasOne(x => x.Product).WithMany(x => x.ModifierGroupAssignments)
                .HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Group).WithMany(x => x.Assignments)
                .HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogModifier>(e =>
        {
            // No tenant filter — grandchild discipline, reached through its group.
            e.ToTable("CAT_Modifiers"); e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.PriceDelta).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.GroupId, x.Name }).IsUnique();
            e.HasIndex(x => new { x.GroupId, x.DisplayOrder });
            e.HasOne(x => x.Group).WithMany(x => x.Modifiers).HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogBranchModifierOverride>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // modifier's tenant-filtered group. BranchId is a plain value
            // (Store-owned; no cross-schema FK), validated through
            // IBranchResolver at write time.
            e.ToTable("CAT_BranchModifierOverrides", t =>
                t.HasCheckConstraint("CK_CAT_BranchModifierOverrides_PriceDelta",
                    "CAST(\"PriceDelta\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.PriceDelta).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.ModifierId, x.BranchId }).IsUnique();
            e.HasIndex(x => x.BranchId);
            e.HasOne(x => x.Modifier).WithMany().HasForeignKey(x => x.ModifierId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogBranchVariantOverride>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // variant's tenant-filtered product. BranchId is a plain value
            // (Store-owned; no cross-schema FK), validated through
            // IBranchResolver at write time.
            e.ToTable("CAT_BranchVariantOverrides", t =>
                t.HasCheckConstraint("CK_CAT_BranchVariantOverrides_Price",
                    "CAST(\"Price\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.VariantId, x.BranchId }).IsUnique();
            e.HasIndex(x => x.BranchId);
            e.HasOne(x => x.Variant).WithMany().HasForeignKey(x => x.VariantId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogBranchItemOverride>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // filtered menu's item. BranchId is a plain value (Store-owned; no
            // cross-schema FK), validated through IBranchResolver at write time.
            e.ToTable("CAT_BranchItemOverrides", t =>
                t.HasCheckConstraint("CK_CAT_BranchItemOverrides_Price",
                    "\"Price\" IS NULL OR CAST(\"Price\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.MenuItemId, x.BranchId }).IsUnique();
            e.HasIndex(x => x.BranchId);
            e.HasOne(x => x.MenuItem).WithMany(x => x.BranchOverrides).HasForeignKey(x => x.MenuItemId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogMenuBranch>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // filtered menu. One row per (menu, branch): the assignment is a set.
            e.ToTable("CAT_MenuBranches"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.MenuId, x.BranchId }).IsUnique();
            e.HasIndex(x => x.BranchId);
            e.HasOne(x => x.Menu).WithMany().HasForeignKey(x => x.MenuId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogPublishedMenu>(e =>
        {
            // Tenant-owned: the fail-closed filter applies (the public resolver
            // opts out per query with IgnoreQueryFilters and names its tenant —
            // the Store resolver posture).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_PublishedMenus"); e.HasKey(x => x.Id);
            e.Property(x => x.Content).HasColumnType("jsonb").IsRequired();
            // F-20 bounded snapshot (generous: a large menu snapshot).
            // Applied via migration SQL check on octet_length(Content::text).
            e.HasIndex(x => new { x.TenantId, x.StoreId });
            e.HasIndex(x => new { x.MenuId, x.PublishedVersion }).IsUnique();
            // Q-17 (L12-06, selective): MenuId/StoreId/TenantId stay
            // plain values (no composite FK — that programme is
            // excluded); integrity is enforced at the real
            // cross-aggregate writes and re-verified at every read:
            // publish writes snapshot+pointer atomically in one
            // transaction (CatalogService.Publishing), the public
            // resolver predicates Id+MenuId+TenantId+StoreId
            // (CatalogResolver.LoadSnapshotContentAsync), and the
            // admin projection treats a foreign snapshot as
            // unpublished (CatalogService.ToDto). Deal components are
            // likewise store-scoped at write
            // (ResolveDealComponentsAsync).
        });
        b.Entity<CatalogImportSession>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_ImportSessions"); e.HasKey(x => x.Id);
            e.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            // CTO-03: the client's stage idempotency key, unique per store
            // where present — the race backstop behind the service check.
            e.Property(x => x.ClientStageKey).HasMaxLength(64);
            e.HasIndex(x => new { x.StoreId, x.ClientStageKey }).IsUnique()
                .HasFilter("\"ClientStageKey\" IS NOT NULL");
            e.HasIndex(x => new { x.TenantId, x.StoreId });
            e.HasMany(x => x.Rows).WithOne(x => x.Session).HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CatalogImportRow>(e =>
        {
            // No tenant filter — grandchild discipline, reached through the
            // tenant-filtered session.
            e.ToTable("CAT_ImportRows"); e.HasKey(x => x.Id);
            e.Property(x => x.SheetName).HasMaxLength(120).IsRequired();
            e.Property(x => x.SectionName).HasMaxLength(120);
            e.Property(x => x.ProductName).HasMaxLength(160).IsRequired();
            e.Property(x => x.Description).HasMaxLength(100);
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.ImageUrl).HasMaxLength(500);
            e.Property(x => x.PrepNotes).HasMaxLength(1000);
            e.Property(x => x.Resolution).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Error).HasMaxLength(500);
            // CTO-02/CTO-03: row kind (string like Resolution; the default
            // backfills pre-universal rows as Product) + the append part
            // idempotency stamp, indexed for the retried-append check.
            e.Property(x => x.EntityKind).HasConversion<string>().HasMaxLength(24)
                .HasDefaultValue(CatalogImportEntityKind.Product);
            e.Property(x => x.AppendPartKey).HasMaxLength(64);
            e.HasIndex(x => new { x.SessionId, x.SheetName, x.RowNumber });
            e.HasIndex(x => new { x.SessionId, x.AppendPartKey });
        });
        b.Entity<CatalogBranchDifferenceBatch>(e =>
        {
            // Prices smart batch idempotency record (2027-01-02):
            // tenant-owned, fail-closed filter like every tenant
            // aggregate. (TenantId, IdempotencyKey) unique is the race
            // backstop behind the service's advisory-locked check.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("CAT_BranchDifferenceBatches"); e.HasKey(x => x.Id);
            e.Property(x => x.IdempotencyKey).HasMaxLength(120).IsRequired();
            e.Property(x => x.RequestFingerprint).HasMaxLength(64).IsRequired();
            e.Property(x => x.ResultJson).HasColumnType("jsonb").IsRequired();
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.StoreId });
        });
        b.Entity<CatalogMenuActivityEvent>(e =>
        {
            // Structured menu activity (2027-01-02): tenant-owned,
            // fail-closed filter; branch scope is enforced in the
            // service read (BranchId null = shared change).
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("CAT_MenuActivityEvents");
            // Seq is the identity PK (monotonic cursor); Id stays the
            // public identity under a unique index. Identity-PK is
            // also the one shape every provider generates.
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.Property(x => x.ActorName).HasMaxLength(160).IsRequired();
            e.Property(x => x.ActorRole).HasMaxLength(80).IsRequired();
            e.Property(x => x.BranchName).HasMaxLength(160);
            e.Property(x => x.Category).HasMaxLength(16).IsRequired();
            e.Property(x => x.Title).HasMaxLength(300).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(500);
            e.Property(x => x.OldValue).HasMaxLength(120);
            e.Property(x => x.NewValue).HasMaxLength(120);
            e.Property(x => x.TargetKind).HasMaxLength(16).IsRequired();
            e.Property(x => x.TargetQuery).HasMaxLength(160);
            e.Property(x => x.Seq).ValueGeneratedOnAdd();
            e.HasIndex(x => new { x.TenantId, x.Seq });
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.OccurredAtUtc });
        });
        b.Entity<CatalogMenuActivitySeen>(e =>
        {
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("CAT_MenuActivitySeen"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
        });
        b.Entity<CatalogAuditLog>(e =>
        {
            // The explicit CurrentTenantId != null term keeps the audit set fail-closed
            // exactly like Store's and Subscription's (D-035): no resolved tenant, no rows.
            e.HasQueryFilter(x => CurrentTenantId != null && x.TenantId == CurrentTenantId);
            e.ToTable("CAT_AuditLogs"); e.HasKey(x => x.Id);
            e.Property(x => x.Operation).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(80).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OccurredAtUtc });
        });
    }
}
