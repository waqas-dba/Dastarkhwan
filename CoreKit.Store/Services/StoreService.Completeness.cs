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
///    whose payment intent is disabled);
///  - OB-07 per-channel prerequisites: dine-in needs an active table,
///    WhatsApp ordering needs the branch WhatsApp number, delivery
///    needs cash on delivery, takeaway/dine-in need cash at the
///    counter — a shown channel must be orderable.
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
///
/// OB-01: the evaluation returns structured missing items (stable code +
/// the plain phrase). The activation funnels render the phrases into the
/// unchanged refusal sentence; the readiness reader
/// (<see cref="IStoreReadinessReader"/>) projects the same items — one
/// implementation, so gate and readiness can never disagree.
/// </summary>
public sealed partial class StoreService
{
    /// <summary>Structured list of everything a branch still needs before
    /// it may open; empty means complete.</summary>
    private async Task<IReadOnlyList<StoreMissingItem>> BranchMissingAsync(
        Domain.Store store, StoreBranch branch, CancellationToken ct)
    {
        var hasHours = await _db.BranchHours.AnyAsync(x => x.BranchId == branch.Id, ct);
        // OB-07: dine-in needs at least one active table (scan-and-order
        // still seats the guest at a table QR).
        var hasActiveTable = await _db.BranchTables
            .AnyAsync(x => x.BranchId == branch.Id && x.IsActive, ct);
        // Delivery configuration is Delivery-owned; read it through the
        // system settings reader (absent reader/settings = not enabled).
        var delivery = _delivery is null
            ? null
            : await _delivery.GetSettingsForBranchSystemAsync(branch.TenantId, branch.Id, ct);
        return StoreCompleteness.BranchMissing(branch, hasHours, delivery, hasActiveTable);
    }

    /// <summary>Structured list of everything the store still needs before
    /// it may open; empty means complete.</summary>
    private Task<IReadOnlyList<StoreMissingItem>> StoreMissingAsync(Domain.Store store, CancellationToken ct)
        => Task.FromResult(StoreCompleteness.StoreMissing(store));

    private static string IncompleteMessage(string subject, IReadOnlyList<StoreMissingItem> missing)
        => $"{subject} cannot open yet — still needed: {string.Join("; ", missing.Select(m => m.Message))}.";
}

/// <summary>
/// The ONE completeness evaluation (OB-01), shared by the activation gate
/// (StoreService) and the readiness reader (StoreResolver): pure over the
/// rows/facts the caller loaded, so both surfaces name identical legs in
/// identical order with identical words. Callers own loading (hours
/// existence, Delivery settings) on their own tenant terms.
/// </summary>
internal static class StoreCompleteness
{
    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IReadOnlyList<StoreMissingItem> StoreMissing(Domain.Store store)
    {
        var missing = new List<StoreMissingItem>();
        if (Clean(store.Phone) is null && Clean(store.WhatsAppNumber) is null)
            missing.Add(new StoreMissingItem(StoreMissingCodes.StoreContact,
                "a phone or WhatsApp number customers can reach"));
        return missing;
    }

    public static IReadOnlyList<StoreMissingItem> BranchMissing(
        StoreBranch branch, bool hasHours, BranchDeliverySettingsDto? delivery,
        bool hasActiveTable = false)
    {
        var missing = new List<StoreMissingItem>();
        if (Clean(branch.Province) is null || Clean(branch.District) is null
            || Clean(branch.City) is null || Clean(branch.Street) is null)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchAddress,
                "the branch address (province, district, city and street)"));
        if (branch.Latitude is null || branch.Longitude is null)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchPin,
                "the branch place on the map (the pin)"));
        if (Clean(branch.Phone) is null && Clean(branch.WhatsAppNumber) is null)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchContact,
                "a phone or WhatsApp number customers can reach"));
        if (!hasHours)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchHours,
                "opening hours (at least one day with open times)"));
        var deliveryEnabled = delivery?.Enabled ?? false;
        if (!branch.DineInEnabled && !branch.TakeawayEnabled
            && !branch.WhatsAppOrderingEnabled && !deliveryEnabled)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchChannel,
                "at least one way for customers to order (takeaway, delivery, dine-in or WhatsApp)"));
        if (deliveryEnabled && delivery is not null)
        {
            if (delivery.Zones is { Count: > 0 } zones)
            {
                if (!zones.Any(z => z.IsActive))
                    missing.Add(new StoreMissingItem(StoreMissingCodes.BranchDeliveryCoverage,
                        "at least one delivery area turned on (your saved areas are all off)"));
            }
            else if (delivery.DeliveryAreaType == DeliveryAreaTypes.Polygon)
            {
                if (delivery.DeliveryPolygon is null || delivery.DeliveryPolygon.Count < 3
                    || delivery.DeliveryPolygon.Any(p => p.Latitude is < -90m or > 90m
                        || p.Longitude is < -180m or > 180m))
                    missing.Add(new StoreMissingItem(StoreMissingCodes.BranchDeliveryCoverage,
                        "your drawn delivery area on the map"));
            }
            else if (delivery.DeliveryRadiusKm is null)
            {
                missing.Add(new StoreMissingItem(StoreMissingCodes.BranchDeliveryCoverage,
                    "how far you deliver (a distance around the branch, or draw your delivery area)"));
            }
        }
        // OB-07 channel-orderability legs: each configured channel must
        // carry its own prerequisite, or the branch would publicly show
        // a channel placement must refuse. Dine-in seats guests at
        // table QRs; WhatsApp ordering hands off to the branch's own
        // WhatsApp number; delivery orders pay cash on delivery;
        // takeaway/dine-in pay cash at the counter (D-149).
        if (branch.DineInEnabled && !hasActiveTable)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchDineInTables,
                "at least one table for dine-in customers (add a table, or turn dine-in off)"));
        if (branch.WhatsAppOrderingEnabled && Clean(branch.WhatsAppNumber) is null)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchWhatsAppNumber,
                "this branch's WhatsApp number for WhatsApp orders (or turn WhatsApp ordering off)"));
        var paymentLegNamed = false;
        if (deliveryEnabled && !branch.CashOnDeliveryEnabled)
        {
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchDeliveryPayment,
                "cash on delivery turned on for delivery orders (or turn delivery off)"));
            paymentLegNamed = true;
        }
        if ((branch.TakeawayEnabled || branch.DineInEnabled) && !branch.CashAtCounterEnabled)
        {
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchCounterPayment,
                "cash at the counter turned on for takeaway and dine-in orders"));
            paymentLegNamed = true;
        }
        // The generic leg remains for channels with no specific payment
        // prerequisite (e.g. WhatsApp-only): some way to pay must exist.
        // When a specific leg already named the remedy, repeating the
        // generic phrase would only confuse.
        if (!paymentLegNamed && !branch.CashAtCounterEnabled && !branch.CashOnDeliveryEnabled)
            missing.Add(new StoreMissingItem(StoreMissingCodes.BranchPaymentMethod,
                "at least one way for customers to pay"));
        return missing;
    }
}
