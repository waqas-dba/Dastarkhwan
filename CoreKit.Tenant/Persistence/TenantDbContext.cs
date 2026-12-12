using System.Reflection.Emit;
using CoreKit.Tenant.Entities;

namespace CoreKit.Tenant.Persistence;

/// <summary>
/// The tenant registry: tenants, their settings and members, and the audit trail.
/// The registry row itself (<see cref="Tenants"/>) is platform-level and unfiltered. The four
/// tenant-owned sets carry the D-030 fail-closed query filters (audit F-07, D-081): a query that
/// reaches them without a resolved tenant — or for another tenant — sees nothing. Tenant's own
/// repositories are registry primitives authorized by <c>TenantAccessGuard</c> on an explicit
/// tenant id (a platform administrator legitimately acts with no tenant resolved), so they bypass
/// the filters explicitly with <c>IgnoreQueryFilters()</c> and their own predicates; the filters
/// are the backstop for every other, un-parameterized path (direct set access, navigations,
/// future code), exactly as in Subscription, Store and Catalog.
/// </summary>
public sealed class TenantDbContext : DbContext
{
    private readonly ICurrentTenant? _currentTenant;

    public TenantDbContext(DbContextOptions<TenantDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<TenantEntity> Tenants => Set<TenantEntity>();

    public DbSet<TenantSetting> Settings => Set<TenantSetting>();

    public DbSet<TenantMember> Members => Set<TenantMember>();

    public DbSet<TenantAuditEntry> AuditEntries => Set<TenantAuditEntry>();

    public DbSet<TenantOutboxMessage> OutboxMessages => Set<TenantOutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(TenantDbContextConfigurator.Schema);
        
        modelBuilder.Entity<TenantEntity>(b =>
        {
            b.ToTable("TENANT_Tenants");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Name).IsRequired().HasMaxLength(200);
            b.Property(x => x.NormalizedName).HasMaxLength(200);
            // Audit B-01: business name is a display name, not an identifier
            // (the store slug is). Non-unique index for search only.
            b.HasIndex(x => x.NormalizedName);
            b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            b.Property(x => x.StatusReason).HasMaxLength(500);
            b.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            b.Property(x => x.LastEventSequence).IsRequired();

            b.HasIndex(x => x.Status);

            b.HasMany(x => x.Settings).WithOne(x => x.Tenant)
                .HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);

            b.HasMany(x => x.Members).WithOne(x => x.Tenant)
                .HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantSetting>(b =>
        {
            b.ToTable("TENANT_Settings");
            b.HasKey(x => new { x.TenantId, x.Key });
            b.Property(x => x.Key).IsRequired().HasMaxLength(100);
            b.Property(x => x.Value).IsRequired().HasMaxLength(4000);
            b.HasQueryFilter(x => x.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<TenantMember>(b =>
        {
            b.ToTable("TENANT_Members");
            b.HasKey(x => new { x.TenantId, x.UserId });
            b.HasIndex(x => x.UserId);

            // Soft-deleted members are excluded from every query: a removal must end membership
            // even though the row (and its generation) is kept for Access generation enforcement.
            // The tenant leg is combined into this single filter (a second HasQueryFilter call
            // would replace the soft-delete leg, not add to it).
            // EF Core does not serialize query filters into migration snapshots (verified by
            // scaffold probes, D-083), so this filter lives only here and in the live model -
            // do not hand-restore a HasQueryFilter line into the snapshot as a04b927 once did;
            // MigrationSnapshotTests pins both legs on the live model instead.
            b.HasQueryFilter(m => m.RemovedAt == null && m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<TenantAuditEntry>(b =>
        {
            b.ToTable("TENANT_AuditEntries");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Action).IsRequired().HasMaxLength(100);
            b.Property(x => x.Details).HasMaxLength(2000);
            b.HasIndex(x => new { x.TenantId, x.OccurredAt });
            b.HasQueryFilter(x => x.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<TenantOutboxMessage>(b =>
        {
            b.ToTable("TENANT_OutboxMessages");
            b.HasKey(x => x.EventId);
            b.Property(x => x.EventId).ValueGeneratedNever();
            b.Property(x => x.EventType).IsRequired().HasMaxLength(100);
            b.Property(x => x.PayloadJson).IsRequired().HasMaxLength(4000);
            b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            b.Property(x => x.LeaseOwner).HasMaxLength(100);
            b.Property(x => x.LastError).HasMaxLength(2000);

            // Backstop for the per-tenant ordering guarantee: two events can never share a sequence.
            b.HasIndex(x => new { x.TenantId, x.Sequence })
                .IsUnique().HasDatabaseName("UX_TENANT_OutboxMessages_Tenant_Sequence");

            // The publisher's claim scan.
            b.HasIndex(x => new { x.Status, x.NextAttemptAt })
                .HasDatabaseName("IX_TENANT_OutboxMessages_Status_NextAttempt");

            b.HasQueryFilter(x => x.TenantId == CurrentTenantId);
        });
    }
}