using CoreKit.Notifications.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Notifications.Persistence;

/// <summary>
/// Notifications owns every table in this context (schema
/// "notifications", NOT_ prefix).
///
/// Scope discipline (Lane D F-04): every row carries Scope
/// ("tenant" | "platform") and a NON-NULL TenantId — platform rows
/// carry the fixed platform scope id as sentinel. The tenant query
/// filter (TenantId == CurrentTenantId) therefore fails closed for
/// platform rows under any tenant context and for tenant rows under
/// no context; trusted cross-scope paths (worker, platform plane,
/// shared-device rebind, purge) opt out per query with
/// IgnoreQueryFilters() and name their scope/tenant explicitly.
///
/// RLS mirrors this in the first migration: tenant_isolation admits
/// the system leg, the DB-confirmed platform-admin leg, or the
/// matching tenant leg for tenant-scope rows; a separate SELECT-only
/// platform leg admits platform-scope rows under app.platform_scope.
/// Named GUC per path: tenant endpoints ride app.current_tenant_id
/// (ambient), the shared-device rebind leg and the worker enter
/// app.is_system after their authorization checks, platform
/// endpoints enter app.is_system after the platform membership
/// check passes (FA-DB-01 check-then-scope), purge enters system.
/// </summary>
public sealed class NotificationsDbContext : DbContext
{
    public const string Schema = "notifications";
    public const string MigrationsHistoryTable = "__NotificationsMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    public NotificationsDbContext(DbContextOptions<NotificationsDbContext> options,
        ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>Bound by the tenant query filters; null matches
    /// nothing (fail closed).</summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<DeviceRegistration> Devices => Set<DeviceRegistration>();
    public DbSet<NotificationEvent> Events => Set<NotificationEvent>();
    public DbSet<NotificationEventRead> EventReads => Set<NotificationEventRead>();
    public DbSet<PushDelivery> Deliveries => Set<PushDelivery>();
    public DbSet<NotificationPreference> Preferences => Set<NotificationPreference>();
    public DbSet<PushSourceCursor> Cursors => Set<PushSourceCursor>();
    public DbSet<PlatformNotificationRead> PlatformReads => Set<PlatformNotificationRead>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);

        b.Entity<DeviceRegistration>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_DeviceRegistrations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.Property(x => x.Identifier).HasMaxLength(1024).IsRequired();
            e.Property(x => x.IdentifierKind).HasMaxLength(16).IsRequired();
            e.Property(x => x.PlatformHint).HasMaxLength(32);
            e.Property(x => x.RevokeReason).HasMaxLength(32);
            // One ACTIVE binding per identifier across both planes —
            // the shared-device rule as a database fact, not only a
            // service promise. Revoked history rows are exempt.
            e.HasIndex(x => x.Identifier).IsUnique()
                .HasFilter("\"RevokedAtUtc\" IS NULL")
                .HasDatabaseName("UX_NOT_DeviceRegistrations_ActiveIdentifier");
            e.HasIndex(x => new { x.Scope, x.TenantId, x.UserId, x.RevokedAtUtc });
        });

        b.Entity<NotificationEvent>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_NotificationEvents");
            e.HasKey(x => x.Id);
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.Property(x => x.BranchNameSnapshot).HasMaxLength(160);
            e.Property(x => x.Source).HasMaxLength(32).IsRequired();
            e.Property(x => x.DedupeKey).HasMaxLength(200);
            e.Property(x => x.Kind).HasMaxLength(64).IsRequired();
            e.Property(x => x.Category).HasMaxLength(32).IsRequired();
            e.Property(x => x.OrderNumber).HasMaxLength(128);
            // Scan-derived dedupe: one ledger row per inbox row.
            e.HasIndex(x => new { x.Source, x.SourceEventId }).IsUnique()
                .HasFilter("\"SourceEventId\" IS NOT NULL")
                .HasDatabaseName("UX_NOT_NotificationEvents_SourceEvent");
            // Raised-event dedupe: one ledger row per dedupe key.
            e.HasIndex(x => new { x.Source, x.DedupeKey }).IsUnique()
                .HasFilter("\"DedupeKey\" IS NOT NULL")
                .HasDatabaseName("UX_NOT_NotificationEvents_DedupeKey");
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
        });

        b.Entity<NotificationEventRead>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_NotificationEventReads");
            e.HasKey(x => new { x.EventId, x.UserId });
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.HasIndex(x => new { x.TenantId, x.UserId });
            e.HasOne<NotificationEvent>().WithMany()
                .HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PushDelivery>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_PushDeliveries");
            e.HasKey(x => x.Id);
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.Property(x => x.SuppressionReason).HasMaxLength(48);
            e.Property(x => x.LeaseOwner).HasMaxLength(64);
            e.Property(x => x.LastErrorKind).HasMaxLength(64);
            e.Property(x => x.ProviderMessageId).HasMaxLength(256);
            // The idempotency key: one delivery per event × device.
            e.HasIndex(x => new { x.EventId, x.DeviceRegistrationId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            e.HasOne<NotificationEvent>().WithMany()
                .HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<DeviceRegistration>().WithMany()
                .HasForeignKey(x => x.DeviceRegistrationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<NotificationPreference>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_NotificationPreferences");
            // Sentinel TenantId keeps every PK column non-null,
            // platform rows included.
            e.HasKey(x => new { x.Scope, x.TenantId, x.UserId, x.Category });
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.Property(x => x.Category).HasMaxLength(32).IsRequired();
        });

        b.Entity<PlatformNotificationRead>(e =>
        {
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("NOT_PlatformNotificationReads");
            // PK is the unique (UserId, NotificationKey) key:
            // marking the same request read twice is one row.
            e.HasKey(x => new { x.UserId, x.NotificationKey });
            e.Property(x => x.NotificationKey).HasMaxLength(64).IsRequired();
            e.Property(x => x.Scope).HasMaxLength(16).IsRequired();
            e.HasIndex(x => new { x.Scope, x.TenantId, x.UserId });
        });

        b.Entity<PushSourceCursor>(e =>
        {
            // System-only table (no tenant): no query filter; RLS
            // admits only the system/platform-admin legs.
            e.ToTable("NOT_PushSourceCursors");
            e.HasKey(x => x.Source);
            e.Property(x => x.Source).HasMaxLength(32).IsRequired();
        });
    }
}
