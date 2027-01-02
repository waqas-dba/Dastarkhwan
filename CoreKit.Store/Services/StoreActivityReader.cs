using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// Trusted shop-activity feed read (Business tab unified activity):
/// Store audit rows enriched into plain structured rows. Titles and
/// targets come from the operation vocabulary; branch/table/section
/// names are the CURRENT names of rows that still exist (a deleted
/// entity keeps its operation title, never an invented name). Detail
/// is the audit reason only where writers record a plain descriptive
/// reason; old/new values do not exist on audit rows and stay absent.
/// Explicit tenant predicate everywhere; the composer authorizes the
/// owner first (the StoreBranchFactsReader posture).
/// </summary>
public sealed class StoreActivityReader : IStoreActivityReader
{
    private readonly StoreDbContext _db;
    public StoreActivityReader(StoreDbContext db) => _db = db;

    private sealed record Shape(
        string Title, string TargetKind, bool? IsLive = true,
        bool Risk = false, bool IsDeleted = false);

    private static readonly Dictionary<string, Shape> Shapes = new(StringComparer.Ordinal)
    {
        ["branch.created"] = new("Branch added", "branches"),
        ["branch.updated"] = new("Branch details changed", "branches"),
        ["branch.address_updated"] = new("Branch address changed", "branches"),
        ["branch.location_updated"] = new("Branch location changed", "branches"),
        ["branch.main_changed"] = new("Main branch changed", "branches"),
        ["branch.channels_updated"] = new("Ordering channels changed", "branches"),
        ["branch.hours_updated"] = new("Branch hours changed", "branches"),
        ["branch.special_hours_updated"] = new("Special hours changed", "branches"),
        ["branch.payment_methods_updated"] = new("Payment methods changed", "branches"),
        ["branch.session_settings_updated"] = new("Table session settings changed", "tables"),
        ["branch.dine_in_verification_saved"] = new("Dine-in verification changed", "tables"),
        ["branch.activated"] = new("Branch opened", "branches"),
        ["branch.suspended"] = new("Branch suspended", "branches", Risk: true),
        ["branch.reactivated"] = new("Branch reopened", "branches"),
        ["branch.closed"] = new("Branch closed", "branches", Risk: true, IsDeleted: true),
        ["branch.paused"] = new("Orders paused at branch", "branches"),
        ["branch.resumed"] = new("Orders resumed at branch", "branches"),
        ["branch.delivery_paused"] = new("Delivery paused", "delivery"),
        ["branch.delivery_resumed"] = new("Delivery resumed", "delivery"),
        ["branch.qr_issued"] = new("Branch QR issued", "tables"),
        ["branch.qr_rotated"] = new("Branch QR replaced", "tables"),
        ["branch.qr_revoked"] = new("Branch QR revoked", "tables", IsDeleted: true),
        ["store.created"] = new("Shop created", "business"),
        ["store.profile_updated"] = new("Shop details changed", "details"),
        ["store.branding_updated"] = new("Shop look changed", "look"),
        ["store.slug_changed"] = new("Shop web address changed", "online"),
        ["store.activated"] = new("Shop opened", "business"),
        ["store.suspended"] = new("Shop suspended", "business", Risk: true),
        ["store.reactivated"] = new("Shop reopened", "business"),
        ["store.closed"] = new("Shop closed", "business", Risk: true, IsDeleted: true),
        ["store.location_updated"] = new("Shop location changed", "details"),
        ["store.boundary_saved"] = new("Building area saved", "details"),
        ["store.boundary_deleted"] = new("Building area removed", "details", IsDeleted: true),
        ["store.tax_updated"] = new("Tax changed", "business"),
        ["store.service_charge_updated"] = new("Service charge changed", "business"),
        ["store.discount_threshold_updated"] = new("Discount approval changed", "business"),
        ["store.domain_created"] = new("Domain added", "online"),
        ["store.domain_verified"] = new("Domain verified", "online"),
        ["store.domain_primary_set"] = new("Main domain changed", "online"),
        ["store.domain_deleted"] = new("Domain removed", "online", IsDeleted: true),
        ["store.domain_ownership_lapsed"] = new("Domain ownership lapsed", "online", Risk: true),
        ["store.storefront_draft_saved"] = new("Shop look draft saved", "look", IsLive: false),
        ["store.storefront_published"] = new("Shop look put live", "look"),
        ["store.customer_policy_draft_saved"] = new("Policy draft saved", "policies", IsLive: false),
        ["store.customer_policy_published"] = new("Policy published", "policies"),
        ["store.customer_policy_unpublished"] = new("Policy unpublished", "policies"),
        ["store.customer_policy_restored"] = new("Policy version restored", "policies"),
        ["store.qr_issued"] = new("Shop QR issued", "online"),
        ["store.qr_rotated"] = new("Shop QR replaced", "online"),
        ["store.qr_revoked"] = new("Shop QR revoked", "online", IsDeleted: true),
        ["store.qr_key_changed"] = new("Table QR key changed", "tables", Risk: true),
        ["section.created"] = new("Table section added", "tables"),
        ["section.updated"] = new("Table section changed", "tables"),
        ["section.activated"] = new("Table section turned on", "tables"),
        ["section.deactivated"] = new("Table section turned off", "tables", IsDeleted: true),
        ["table.created"] = new("Table added", "tables"),
        ["table.updated"] = new("Table changed", "tables"),
        ["table.activated"] = new("Table turned on", "tables"),
        ["table.deactivated"] = new("Table turned off", "tables", IsDeleted: true),
        ["table.qr_printed"] = new("Table QR printed", "tables"),
        ["table.qr_issued"] = new("Table QR issued", "tables"),
        ["table.qr_replaced"] = new("Table QR replaced", "tables"),
        ["table.qr_revoked"] = new("Table QR revoked", "tables", IsDeleted: true),
        ["table.ordering_paused"] = new("Table ordering paused", "tables"),
        ["table.ordering_resumed"] = new("Table ordering resumed", "tables"),
        ["table.failed_qr_reset"] = new("Table QR attempts reset", "tables"),
    };

    private static bool IsDeletedOperation(string operation)
        => Shapes.TryGetValue(operation, out var shape) && shape.IsDeleted;

    public async Task<StoreActivityFeedPage> QueryStoreActivityAsync(
        StoreActivityFeedQuery query, CancellationToken ct = default)
    {
        var scoped = _db.AuditLogs.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == query.TenantId);
        if (query.SinceUtc is { } since)
            scoped = scoped.Where(x => x.OccurredAtUtc >= since);
        if (query.BranchId is { } branchId)
            scoped = scoped.Where(x => x.BranchId == null || x.BranchId == branchId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var needle = query.Search.Trim().ToLower();
            var branchIds = await _db.Branches.AsPlatformAdmin().AsNoTracking()
                .Where(b => b.TenantId == query.TenantId
                    && b.Name.ToLower().Contains(needle))
                .Select(b => b.Id).ToListAsync(ct);
            scoped = scoped.Where(x =>
                x.Operation.ToLower().Contains(needle)
                || (x.Reason != null && x.Reason.ToLower().Contains(needle))
                || (x.BranchId != null && branchIds.Contains(x.BranchId.Value)));
        }

        // Deleted is an operation-vocabulary fact; counts/filter ride
        // the same list the titles come from (small, closed set).
        var deletedOps = Shapes.Where(kv => kv.Value.IsDeleted)
            .Select(kv => kv.Key).ToArray();
        var deletedCount = await scoped.CountAsync(
            x => deletedOps.Contains(x.Operation), ct);
        var total = await scoped.CountAsync(ct);

        var filtered = query.Kind switch
        {
            "shop" => scoped.Where(x => !deletedOps.Contains(x.Operation)),
            "deleted" => scoped.Where(x => deletedOps.Contains(x.Operation)),
            "menu" or "price" => scoped.Where(x => false),
            _ => scoped,
        };
        if (query.CursorOccurredAtUtc is { } cursorAt && query.CursorId is { } cursorId)
            filtered = filtered.Where(x =>
                x.OccurredAtUtc < cursorAt
                || (x.OccurredAtUtc == cursorAt && x.Id.CompareTo(cursorId) < 0));

        var audit = await filtered
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(query.Limit, 1, 200))
            .ToListAsync(ct);

        var branchNames = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(b => b.TenantId == query.TenantId)
            .Select(b => new { b.Id, b.Name })
            .ToDictionaryAsync(b => b.Id, b => b.Name, ct);
        var tenantBranchIds = branchNames.Keys.ToArray();
        var tableNames = await _db.BranchTables.AsPlatformAdmin().AsNoTracking()
            .Where(t => tenantBranchIds.Contains(t.BranchId))
            .Select(t => new { t.Id, t.Name })
            .ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var sectionNames = await _db.BranchSections.AsPlatformAdmin().AsNoTracking()
            .Where(s => tenantBranchIds.Contains(s.BranchId))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var rows = audit.Select(x =>
        {
            var shape = Shapes.TryGetValue(x.Operation, out var known)
                ? known
                : new Shape(Humanize(x.Operation), "shop", IsLive: null);
            var branchName = x.BranchId is { } bid
                ? branchNames.GetValueOrDefault(bid) : null;
            string? entityName = null;
            if (Guid.TryParse(x.EntityId, out var entityId))
            {
                entityName = x.EntityType switch
                {
                    "table" or "table_qr" => tableNames.GetValueOrDefault(entityId),
                    "section" => sectionNames.GetValueOrDefault(entityId),
                    "branch" => branchNames.GetValueOrDefault(entityId),
                    _ => null,
                };
            }
            var title = entityName is null ? shape.Title : $"{shape.Title} — {entityName}";
            return new StoreActivityFeedRow(
                x.Id, x.OccurredAtUtc, x.ActorId, x.BranchId, branchName,
                shape.IsDeleted ? "deleted" : "shop",
                x.Operation, title, DetailOf(x), shape.IsLive, shape.Risk,
                shape.IsDeleted, shape.TargetKind, x.BranchId,
                entityName ?? branchName);
        }).ToArray();

        return new StoreActivityFeedPage(rows, total - deletedCount, deletedCount);
    }

    private static string? DetailOf(StoreAuditLog row)
    {
        if (string.IsNullOrWhiteSpace(row.Reason)) return null;
        // Boundary reason is the shape code, not a sentence.
        if (row.Operation == "store.boundary_saved")
            return row.Reason switch
            {
                "circle" => "Circle area",
                "polygon" => "Drawn area",
                _ => null,
            };
        return row.Reason.Trim();
    }

    private static string Humanize(string operation)
    {
        var words = operation.Replace('.', ' ').Replace('_', ' ').Trim();
        return words.Length == 0 ? "Shop changed"
            : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
