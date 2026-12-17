using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// Completeness-before-public gate (owner directive 2026-12-10): a store is
/// created IsPublic=true, so ACTIVATION is the publish act — and until now
/// activation checked almost nothing at store level and nothing at all for
/// a branch. A Draft shop with no address, no map pin, no hours, no ordering
/// channel and no delivery area could go "open" and then refuse every order
/// for reasons invisible to the owner. This partial enumerates, from the
/// backend's own rules, what must be complete before a branch or the store
/// may enter Active, and both lifecycle funnels refuse with
/// store.incomplete listing every missing piece in plain words.
///
/// Branch requirements (each mirrors an existing backend rule):
///  - address asserted with the STR-FR-010 required set (province, district,
///    city, street);
///  - the location marker (point) set — STR-FR-011 shape, required here
///    because delivery distance and customer directions measure from it;
///  - a reachable contact: the branch's OWN phone/WhatsApp (per-level
///    copies, never store fallback, C-A07);
///  - opening hours: at least one weekly interval (availability is computed
///    from hours; no hours = never open = every order refused);
///  - at least one ordering channel enabled (enabling already proved the
///    plan entitlement at write time, ST-07);
///  - when delivery is enabled, a defined delivery area: polygon mode needs
///    its drawn ring, radius mode needs a radius (the pin above is its
///    centre). "No radius = unlimited" stays a legal STORED state for a
///    Draft, but it is not a completed delivery setup — placement would
///    accept orders from anywhere;
///  - at least one payment method enabled (Orders refuses every placement
///    whose payment intent is disabled).
///
/// Store requirements: a public contact (phone or WhatsApp). Business type
/// is deliberately NOT required (owner ruling 2026-12-13, superseding
/// STR-FR-001): the field stays descriptive-only and optional in every
/// lifecycle state. An Active store with no Active branch still
/// resolves its public profile with an empty branch list (STR-FR-008, a
/// recorded spec decision this gate does not overturn) — but it can take no
/// order, so the workspace checklist blocks Start until a branch is open.
/// Menu publication and plan
/// status deliberately stay out of this gate: the menu is Catalog's surface
/// (Store holds no menu data) and entitlements already fail closed at
/// channel-enable / branch-create / order-placement time; the workspace
/// checklist shows both to the owner before opening.
/// </summary>
public sealed partial class StoreService
{
    /// <summary>Plain-words list of everything a branch still needs before
    /// it may open; empty means complete.</summary>
    private async Task<IReadOnlyList<string>> BranchMissingAsync(
        Domain.Store store, StoreBranch branch, CancellationToken ct)
    {
        var missing = new List<string>();
        if (CleanText(branch.Province) is null || CleanText(branch.District) is null
            || CleanText(branch.City) is null || CleanText(branch.Street) is null)
            missing.Add("the branch address (province, district, city and street)");
        if (branch.Latitude is null || branch.Longitude is null)
            missing.Add("the branch place on the map (the pin)");
        if (CleanText(branch.Phone) is null && CleanText(branch.WhatsAppNumber) is null)
            missing.Add("a phone or WhatsApp number customers can reach");
        if (!await _db.BranchHours.AnyAsync(x => x.BranchId == branch.Id, ct))
            missing.Add("opening hours (at least one day with open times)");
        // Delivery configuration is Delivery-owned; read it through the
        // system settings reader (absent reader/settings = not enabled).
        var delivery = _delivery is null
            ? null
            : await _delivery.GetSettingsForBranchSystemAsync(branch.TenantId, branch.Id, ct);
        var deliveryEnabled = delivery?.Enabled ?? false;
        if (!branch.DineInEnabled && !branch.TakeawayEnabled
            && !branch.WhatsAppOrderingEnabled && !deliveryEnabled)
            missing.Add("at least one way for customers to order (takeaway, delivery, dine-in or WhatsApp)");
        if (deliveryEnabled && delivery is not null)
        {
            if (delivery.Zones is { Count: > 0 } zones)
            {
                if (!zones.Any(z => z.IsActive))
                    missing.Add("at least one delivery area turned on (your saved areas are all off)");
            }
            else if (delivery.DeliveryAreaType == DeliveryAreaTypes.Polygon)
            {
                if (delivery.DeliveryPolygon is null || delivery.DeliveryPolygon.Count < 3
                    || delivery.DeliveryPolygon.Any(p => p.Latitude is < -90m or > 90m
                        || p.Longitude is < -180m or > 180m))
                    missing.Add("your drawn delivery area on the map");
            }
            else if (delivery.DeliveryRadiusKm is null)
            {
                missing.Add("how far you deliver (a distance around the branch, or draw your delivery area)");
            }
        }
        if (!branch.CashAtCounterEnabled && !branch.CashOnDeliveryEnabled)
            missing.Add("at least one way for customers to pay");
        // E-03: cash on delivery is the only delivery payment — delivery
        // on with COD off can never be fulfilled, so it cannot open.
        else if (deliveryEnabled && !branch.CashOnDeliveryEnabled)
            missing.Add("cash on delivery turned on (delivery orders are paid when they arrive)");
        return missing;
    }

    /// <summary>Plain-words list of everything the store still needs before
    /// it may open; empty means complete.</summary>
    private Task<IReadOnlyList<string>> StoreMissingAsync(Domain.Store store, CancellationToken ct)
    {
        var missing = new List<string>();
        if (CleanText(store.Phone) is null && CleanText(store.WhatsAppNumber) is null)
            missing.Add("a phone or WhatsApp number customers can reach");
        return Task.FromResult<IReadOnlyList<string>>(missing);
    }

    private static string IncompleteMessage(string subject, IReadOnlyList<string> missing)
        => $"{subject} cannot open yet — still needed: {string.Join("; ", missing)}.";
}
