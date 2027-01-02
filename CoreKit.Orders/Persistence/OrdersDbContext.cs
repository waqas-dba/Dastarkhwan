using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Tenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Persistence;

/// <summary>Orders owns every table in this context and persists it in the orders schema.</summary>
public sealed class OrdersDbContext : DbContext
{
    public const string Schema = "orders";
    public const string MigrationsHistoryTable = "__OrdersMigrationsHistory";

    private readonly ICurrentTenant? _currentTenant;

    // The tenant is optional so design-time tooling and tests that never resolve a tenant keep
    // constructing the context exactly as before; a missing tenant makes the tenant query
    // filter below match nothing (fail closed), never everything.
    public OrdersDbContext(DbContextOptions<OrdersDbContext> options, ICurrentTenant? currentTenant = null)
        : base(options)
    {
        _currentTenant = currentTenant;
    }

    /// <summary>
    /// Read by the tenant query filter on every query, so it follows the tenant of the moment.
    /// Null when no tenant is resolved: tenant-scoped queries then return no rows (fail closed),
    /// the same contract as the Catalog, Store and Subscription contexts (D-030). Deliberate
    /// cross-tenant work (the public plane) opts out per query with IgnoreQueryFilters() and
    /// always names its tenant explicitly. Public because the context is sealed and EF binds
    /// the filter to this property.
    /// </summary>
    public Guid? CurrentTenantId => _currentTenant?.Id;

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<OrderItemModifier> OrderItemModifiers => Set<OrderItemModifier>();
    public DbSet<OrderItemDealComponent> OrderItemDealComponents => Set<OrderItemDealComponent>();
    public DbSet<OrderStatusHistory> OrderStatusHistory => Set<OrderStatusHistory>();
    public DbSet<OrderPayment> OrderPayments => Set<OrderPayment>();
    public DbSet<OrderCounter> OrderCounters => Set<OrderCounter>();
    public DbSet<OrderNotification> OrderNotifications => Set<OrderNotification>();
    public DbSet<OrderNotificationRead> OrderNotificationReads => Set<OrderNotificationRead>();
    public DbSet<TableSession> TableSessions => Set<TableSession>();
    public DbSet<OrderDataErasureLog> DataErasureLogs => Set<OrderDataErasureLog>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<CustomerAddress> CustomerAddresses => Set<CustomerAddress>();
    public DbSet<OrderSuspiciousReview> SuspiciousReviews => Set<OrderSuspiciousReview>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<Order>(e =>
        {
            // Classification (a) tenant-direct (design §9): the fail-closed filter.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_Orders", t =>
            {
                // F-07 money/geo/enum backstops (CAST numeric: provider-safe).
                t.HasCheckConstraint("CK_ORD_Orders_Money",
                    "CAST(\"Subtotal\" AS NUMERIC) >= 0 AND CAST(\"Total\" AS NUMERIC) >= 0 "
                    + "AND CAST(\"AmountPaid\" AS NUMERIC) >= 0 AND CAST(\"AmountRefunded\" AS NUMERIC) >= 0 "
                    + "AND CAST(\"AmountRefunded\" AS NUMERIC) <= CAST(\"AmountPaid\" AS NUMERIC) "
                    + "AND CAST(\"DeliveryCharge\" AS NUMERIC) >= 0 AND CAST(\"DiscountAmount\" AS NUMERIC) >= 0 "
                    + "AND CAST(\"TaxAmount\" AS NUMERIC) >= 0 AND CAST(\"ServiceChargeAmount\" AS NUMERIC) >= 0");
                t.HasCheckConstraint("CK_ORD_Orders_Geo",
                    "(\"DeliveryLatitude\" IS NULL OR (CAST(\"DeliveryLatitude\" AS NUMERIC) >= -90 AND CAST(\"DeliveryLatitude\" AS NUMERIC) <= 90)) "
                    + "AND (\"DeliveryLongitude\" IS NULL OR (CAST(\"DeliveryLongitude\" AS NUMERIC) >= -180 AND CAST(\"DeliveryLongitude\" AS NUMERIC) <= 180))");
                t.HasCheckConstraint("CK_ORD_Orders_OrderType",
                    "\"OrderType\" IN ('Takeaway','WalkIn','Delivery','DineIn')");
                t.HasCheckConstraint("CK_ORD_Orders_OrderStatus",
                    "\"OrderStatus\" IN ('PendingConfirmation','Confirmed','Preparing','Ready','Completed','Rejected','Cancelled')");
                t.HasCheckConstraint("CK_ORD_Orders_PaymentStatus",
                    "\"PaymentStatus\" IN ('Unpaid','Pending','Paid','Failed','Refunded')");
                // S-01 (L4-01): the public access token hash, when present,
                // is exactly the 64-char lowercase hex SHA-256 digest —
                // never a plaintext token, never a truncated hash.
                t.HasCheckConstraint("CK_ORD_Orders_PublicAccessTokenHashLength",
                    "\"PublicAccessTokenHash\" IS NULL OR length(\"PublicAccessTokenHash\") = 64");
                t.HasCheckConstraint("CK_ORD_Orders_OrderingTermsSnapshot",
                    "(\"AcceptedOrderingTermsVersionId\" IS NULL AND \"AcceptedOrderingTermsVersion\" IS NULL AND \"AcceptedOrderingTermsContentSha256\" IS NULL AND \"AcceptedOrderingTermsContent\" IS NULL AND \"AcceptedOrderingTermsAtUtc\" IS NULL) OR (\"AcceptedOrderingTermsVersionId\" IS NOT NULL AND \"AcceptedOrderingTermsVersion\" IS NOT NULL AND \"AcceptedOrderingTermsContentSha256\" IS NOT NULL AND \"AcceptedOrderingTermsContent\" IS NOT NULL AND \"AcceptedOrderingTermsAtUtc\" IS NOT NULL)");
            });
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.TenantId, x.Id });
            // D-115 (N-10): 128, not 40 — the number format is
            // DK-{branchCode}-{yyyyMMdd}-{seq:D4} and branch codes run to
            // 80 chars, so a legal number needs code + 17 = 97 characters;
            // 40 truncated real branches at insert time.
            e.Property(x => x.OrderNumber).HasMaxLength(128).IsRequired();
            // Enum storage follows the house pattern (string conversion). The
            // length is 24, not the usual 16: "PendingConfirmation" is 17
            // characters and a varchar(16) column would reject it at insert.
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.OrderType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.OrderStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.PaymentStatus).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.FulfillmentStatus).HasConversion<string>().HasMaxLength(16);
            // Payment intent (D-125, B-07): string-stored like every Orders
            // enum, nullable — most orders state no intent. The longest
            // member ("CashAtCounter"/"CashOnDelivery"/"ManualTransfer")
            // fits the standard 16.
            e.Property(x => x.PaymentIntent).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.CustomerName).HasMaxLength(160).IsRequired();
            e.Property(x => x.CustomerPhone).HasMaxLength(20).IsRequired();
            e.Property(x => x.DeliveryAddress).HasMaxLength(1000);
            e.Property(x => x.DeliveryInstructions).HasMaxLength(1000);
            e.Property(x => x.Notes).HasMaxLength(1000);
            // Money (D-100): numeric(18,2); validity is enforced by the module
            // money validator (reject, never round) — no range check constraint
            // on a decimal column (the Catalog/Store provider lesson).
            e.Property(x => x.Subtotal).HasPrecision(18, 2);
            e.Property(x => x.DeliveryCharge).HasPrecision(18, 2);
            // Money snapshots (D-118): the discount/tax money columns are
            // numeric(18,2) like every money column; the tax rate is a
            // percentage, numeric(5,2); the discount type is string-stored
            // like every Orders enum ("FixedAmount" is the longest member).
            e.Property(x => x.DiscountType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.DiscountValue).HasPrecision(18, 2);
            e.Property(x => x.DiscountAmount).HasPrecision(18, 2);
            e.Property(x => x.DiscountReason).HasMaxLength(500);
            e.Property(x => x.TaxRatePercent).HasPrecision(5, 2);
            e.Property(x => x.TaxAmount).HasPrecision(18, 2);
            // Service-charge snapshots (D-133, A-05): the rate is a
            // percentage, numeric(5,2) like the tax rate; the amount is
            // numeric(18,2) like every money column.
            e.Property(x => x.ServiceChargeRatePercent).HasPrecision(5, 2);
            e.Property(x => x.ServiceChargeAmount).HasPrecision(18, 2);
            // Discount-approval snapshot (D-124, B-03): the threshold is a
            // nullable percentage, numeric(5,2) like the tax rate.
            e.Property(x => x.DiscountApprovalThresholdPercent).HasPrecision(5, 2);
            // Delivery completion (D-120): the geo snapshots mirror Store's
            // branch-marker precisions (latitude numeric(8,6), longitude
            // numeric(9,6)); the computed distance is a numeric(18,2) figure
            // like the money columns (it is not money — no D-100 validation
            // applies to it, the precision is storage shape only).
            e.Property(x => x.DeliveryLatitude).HasPrecision(8, 6);
            e.Property(x => x.DeliveryLongitude).HasPrecision(9, 6);
            e.Property(x => x.DeliveryDistanceKm).HasPrecision(18, 2);
            e.Property(x => x.DeliveryZoneName).HasMaxLength(80);
            // Table + verification snapshots (2026-12-16): names match
            // the Store name length; outcome/policy are closed
            // vocabularies (longest: "not_required" / "qr_only").
            e.Property(x => x.TableNameSnapshot).HasMaxLength(160);
            e.Property(x => x.SectionNameSnapshot).HasMaxLength(160);
            // Q-03 (L12-11): identity snapshots, Store name lengths.
            e.Property(x => x.BranchNameSnapshot).HasMaxLength(160);
            e.Property(x => x.StoreNameSnapshot).HasMaxLength(160);
            e.Property(x => x.DineInVerificationOutcome).HasMaxLength(16);
            e.Property(x => x.DineInVerificationPolicy).HasMaxLength(16);
            e.Property(x => x.AcceptedOrderingTermsContentSha256).HasMaxLength(64);
            e.Property(x => x.AcceptedOrderingTermsContent).HasMaxLength(40000);
            e.Property(x => x.Total).HasPrecision(18, 2);
            e.Property(x => x.AmountPaid).HasPrecision(18, 2);
            e.Property(x => x.AmountRefunded).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(120).IsRequired();
            e.Property(x => x.IdempotencyFingerprint).HasMaxLength(200).IsRequired();
            // Duplicate detection (D-126, B-15): the line-set hash the
            // 10-minute window probe matches on, indexed with branch+time.
            e.Property(x => x.DuplicateLineHash).HasMaxLength(64);
            // MVP-04 suspicious queue: reason codes + matched order, and
            // the queue index (tenant + reasons present is filtered in
            // the service; branch/status narrow it further).
            e.Property(x => x.SuspiciousReasons).HasMaxLength(120);
            e.Property(x => x.SuspiciousMatchedOrderNumber).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.OrderStatus, x.CreatedAtUtc });
            // S-01 (L4-01): hash-only public access credential (see the
            // entity). Unique where present — one live token per order,
            // and a hash collision across orders is structurally refused
            // rather than silently cross-authorizing. Lookup itself is by
            // (TenantId, OrderNumber) + constant-time hash comparison in
            // the service; this index is the integrity backstop.
            e.Property(x => x.PublicAccessTokenHash).HasMaxLength(64);
            e.HasIndex(x => x.PublicAccessTokenHash).IsUnique()
                .HasFilter("\"PublicAccessTokenHash\" IS NOT NULL");
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.DuplicateLineHash, x.CreatedAtUtc });
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // Idempotency (§14): one order per (tenant, key); the service's
            // pre-insert lookup is the friendly path, this is the arbitrator.
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.OrderNumber }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.CreatedAtUtc });
            e.HasIndex(x => new { x.TenantId, x.OrderStatus, x.CreatedAtUtc });
            // PERF-5 (MVP-06): tenant-wide order lists/reports filter and
            // sort by (TenantId, CreatedAtUtc) with no branch/status leg;
            // neither composite above serves that ordering. Additive
            // index only, owner-applied migration.
            e.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            // Incremental polling feed: changes since cursor, per tenant.
            e.HasIndex(x => new { x.TenantId, x.UpdatedAtUtc, x.Id });
            // Dine-in (D-121): a session's orders are read through the
            // session link (the running bill), never by scanning the table.
            e.HasIndex(x => new { x.TenantId, x.TableSessionId });
            // Customer link (A-01, D-131): a customer's order history is
            // read through this plain-value link (no FK — see the entity).
            e.HasIndex(x => new { x.TenantId, x.CustomerId });
            e.HasMany(x => x.Items).WithOne(x => x.Order).HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.History).WithOne(x => x.Order).HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Payments).WithOne(x => x.Order).HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<OrderItem>(e =>
        {
            // No tenant filter: children are reached through the tenant-filtered
            // parent (the grandchild discipline; RLS template (c), design §9).
            e.ToTable("ORD_OrderItems", t =>
                t.HasCheckConstraint("CK_ORD_OrderItems_QuantityPrice",
                    "\"Quantity\" > 0 AND CAST(\"UnitPrice\" AS NUMERIC) >= 0 AND CAST(\"LineTotal\" AS NUMERIC) >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.ProductName).HasMaxLength(160).IsRequired();
            e.Property(x => x.VariantName).HasMaxLength(120);
            e.Property(x => x.UnitPrice).HasPrecision(18, 2);
            e.Property(x => x.LineTotal).HasPrecision(18, 2);
            e.Property(x => x.Notes).HasMaxLength(500);
            e.Property(x => x.PrepNotes).HasMaxLength(1000);
            // Q-03 (L12-05): price-history snapshot money columns;
            // discount kind string-stored like every Orders enum.
            e.Property(x => x.OriginalUnitPrice).HasPrecision(18, 2);
            e.Property(x => x.DiscountType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.DiscountValue).HasPrecision(18, 2);
            e.Property(x => x.SavingsAmount).HasPrecision(18, 2);
            e.HasIndex(x => x.OrderId);
            e.HasMany(x => x.Modifiers).WithOne(x => x.OrderItem).HasForeignKey(x => x.OrderItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.DealComponents).WithOne(x => x.OrderItem).HasForeignKey(x => x.OrderItemId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<OrderItemDealComponent>(e =>
        {
            // No tenant filter — child via parent (template (c), two hops,
            // the OrderItemModifier discipline; RLS chains the same way).
            e.ToTable("ORD_OrderItemDealComponents", t =>
                t.HasCheckConstraint("CK_ORD_OrderItemDealComponents_Quantity",
                    "\"Quantity\" >= 1 AND \"Quantity\" <= 20"));
            e.HasKey(x => x.Id);
            e.Property(x => x.ComponentName).HasMaxLength(160).IsRequired();
            e.HasIndex(x => x.OrderItemId);
        });
        b.Entity<OrderItemModifier>(e =>
        {
            // No tenant filter — child via parent (template (c), two hops).
            e.ToTable("ORD_OrderItemModifiers"); e.HasKey(x => x.Id);
            e.Property(x => x.ModifierName).HasMaxLength(120).IsRequired();
            e.Property(x => x.PriceDelta).HasPrecision(18, 2);
            e.HasIndex(x => x.OrderItemId);
        });
        b.Entity<OrderStatusHistory>(e =>
        {
            // No tenant filter — child via parent (template (c)).
            e.ToTable("ORD_OrderStatusHistory"); e.HasKey(x => x.Id);
            // Kind + fulfillment move (D-124, B-05): string-stored like
            // every Orders enum ("Fulfillment" is the longest kind member;
            // "AwaitingDispatch" the longest fulfillment member).
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.FromFulfillmentStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.ToFulfillmentStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.ActorKind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => x.OrderId);
            // BILL-04 commission sweep stream: completion rows by
            // (ToStatus, CreatedAtUtc, OrderId) keyset. Additive
            // index only; no column or behaviour change.
            e.HasIndex(x => new { x.ToStatus, x.CreatedAtUtc, x.OrderId })
                .HasDatabaseName("IX_ORD_OrderStatusHistory_CommissionSweep");
        });
        b.Entity<OrderPayment>(e =>
        {
            // No tenant filter — child via parent (template (c)).
            e.ToTable("ORD_OrderPayments", t =>
                t.HasCheckConstraint("CK_ORD_OrderPayments_Amount",
                    "CAST(\"Amount\" AS NUMERIC) > 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Method).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Reference).HasMaxLength(120);
            e.Property(x => x.IdempotencyKey).HasMaxLength(120).IsRequired();
            e.Property(x => x.IdempotencyFingerprint).HasMaxLength(64);
            // Payment idempotency (§14): one payment per (order, key).
            e.HasIndex(x => new { x.OrderId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => x.OrderId);
            // BILL-04/05 commission refund sweep projection:
            // refund rows by (Status, CreatedAtUtc, Id) keyset.
            e.HasIndex(x => new { x.Status, x.CreatedAtUtc, x.Id })
                .HasDatabaseName("IX_ORD_OrderPayments_CommissionSweep");
        });
        b.Entity<OrderNotification>(e =>
        {
            // Classification (a) tenant-direct (D-119): the staff inbox is a
            // tenant-owned set like ORD_Orders, so it carries the same
            // fail-closed filter. Facts are placement/cancel snapshots; the
            // (TenantId, ReadAtUtc, CreatedAtUtc) index serves the unread
            // count and the newest-first inbox list.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_OrderNotifications"); e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.OrderNumber).HasMaxLength(128).IsRequired();
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.OrderType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Total).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(x => x.TableNameSnapshot).HasMaxLength(160);
            e.HasIndex(x => new { x.TenantId, x.ReadAtUtc, x.CreatedAtUtc });
        });
        b.Entity<OrderNotificationRead>(e =>
        {
            // No tenant filter — child via parent (template (c), D-124
            // B-06): reached only through the tenant-filtered notification.
            // The composite key IS the idempotency rule: one read row per
            // (notification, user), so re-marking can never duplicate.
            e.ToTable("ORD_OrderNotificationReads");
            e.HasKey(x => new { x.NotificationId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.Notification).WithMany()
                .HasForeignKey(x => x.NotificationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TableSession>(e =>
        {
            // Classification (a) tenant-direct (D-121): a session is a
            // tenant-owned root like ORD_Orders, so it carries the same
            // fail-closed filter. The public QR path has no ambient tenant
            // and opts out per query with IgnoreQueryFilters() + an explicit
            // tenant from the resolved table context (the public-plane
            // discipline).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_TableSessions"); e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.CustomerName).HasMaxLength(160);
            e.Property(x => x.CustomerPhone).HasMaxLength(20);
            e.Property(x => x.TableNameSnapshot).HasMaxLength(160);
            e.Property(x => x.LastMovedFromTableName).HasMaxLength(160);
            e.Property(x => x.CancelReason).HasMaxLength(500);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.BranchId, x.Status });
            e.HasIndex(x => new { x.TenantId, x.TableId, x.Status });
            // At most one LIVE session per table (D-121): the partial
            // unique index is the race backstop for the service's
            // orders.session_already_open pre-check — the STO_Branches
            // IsMain partial-index precedent. The filter names the stored
            // (string-converted) status values.
            e.HasIndex(x => new { x.TenantId, x.TableId }).IsUnique()
                .HasFilter("\"Status\" IN ('Open', 'BillRequested')");
        });
        b.Entity<OrderDataErasureLog>(e =>
        {
            // Classification (a) tenant-direct (B-21(a), D-128): the erasure
            // audit is a tenant-owned root like ORD_Orders, with the same
            // fail-closed filter; the platform execution names its tenant
            // explicitly with IgnoreQueryFilters() (the public-plane
            // discipline), because a platform actor has no ambient tenant.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_DataErasureLogs"); e.HasKey(x => x.Id);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.ErasedAtUtc });
        });
        b.Entity<Customer>(e =>
        {
            // Classification (a) tenant-direct (A-01, D-131): a customer
            // record is a tenant-owned root like ORD_Orders, so it carries
            // the same fail-closed filter. The placement upsert runs on
            // planes with and without an ambient tenant, so it opts out
            // per query with IgnoreQueryFilters() + an explicit TenantId
            // (the public-plane discipline).
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_Customers"); e.HasKey(x => x.Id);
            e.Property(x => x.NormalizedPhone).HasMaxLength(20).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(160).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.Preferences).HasMaxLength(1000);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            // The upsert arbitrator (A-01, D-131): one customer per
            // (tenant, normalized phone). The index name is PINNED here
            // so the placement catch can identify a violation on it by
            // the PostgreSQL constraint name.
            e.HasIndex(x => new { x.TenantId, x.NormalizedPhone }).IsUnique()
                .HasDatabaseName("IX_ORD_Customers_TenantId_NormalizedPhone");
            // The recent-customers list ordering (LastOrderAtUtc desc).
            e.HasIndex(x => new { x.TenantId, x.LastOrderAtUtc });
            e.HasMany(x => x.Addresses).WithOne(x => x.Customer).HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CustomerAddress>(e =>
        {
            // No tenant filter — child via parent (classification (b),
            // template (c)): reached only through the tenant-filtered
            // customer.
            e.ToTable("ORD_CustomerAddresses"); e.HasKey(x => x.Id);
            e.Property(x => x.AddressText).HasMaxLength(1000).IsRequired();
            e.Property(x => x.DeliveryInstructions).HasMaxLength(1000);
            e.Property(x => x.Latitude).HasPrecision(9, 6);
            e.Property(x => x.Longitude).HasPrecision(9, 6);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.HasIndex(x => x.CustomerId);
            e.HasIndex(x => new { x.CustomerId, x.LastUsedAtUtc });
        });
        b.Entity<OrderSuspiciousReview>(e =>
        {
            // Classification (a) tenant-direct (MVP-04): the check audit
            // is a tenant-owned root like ORD_Orders, fail-closed filter.
            // Append-only; (TenantId, OrderId) serves detail history and
            // the queue's NOT EXISTS probe.
            e.HasQueryFilter(x => x.TenantId == CurrentTenantId);
            e.ToTable("ORD_OrderSuspiciousReviews", t =>
                t.HasCheckConstraint("CK_ORD_OrderSuspiciousReviews_Outcome",
                    "\"Outcome\" IN ('Genuine','CancelledAsDuplicate','CustomerContacted')"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.TenantId, x.OrderId, x.CreatedAtUtc });
        });
        b.Entity<OrderCounter>(e =>
        {
            // Classification (a) tenant-direct (design §9). No query filter: the
            // counter is reached only inside the creation transaction with an
            // explicit tenant (the public plane has no ambient tenant), and its
            // PK is the tenant+branch+date triple itself.
            e.ToTable("ORD_OrderCounters");
            e.HasKey(x => new { x.TenantId, x.BranchId, x.BusinessDate });
        });
    }
}
