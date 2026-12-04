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
