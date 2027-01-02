namespace CoreKit.Catalog.Contracts;

// ---------------------------------------------------------------------------
// Prices smart batch (2027-01-02): one atomic operation over a branch's
// DIFFERENCES from the menu — copy another branch's differences, bulk-adjust
// this branch's prices, reset the branch to the menu, or restore an exact
// earlier difference state (the Undo leg). The frontend previews and
// confirms; this contract is the single apply call, never a loop of
// single-price writes.
//
// SCOPE of a batch (the state Previous/Current always carry in full):
//   • item differences: branch item overrides on THIS menu's placements;
//   • variant differences: branch size prices for variants of products
//     placed on this menu;
//   • modifier differences: branch choice prices tenant-wide for the
//     branch (choices are store-level, so their branch prices are too).
// Previous is that full state before the batch and Current after it, so
// Undo is exactly Restore(Previous) — no client-side reconstruction.
// ---------------------------------------------------------------------------

/// <summary>Which smart operation one batch applies. Wire values are the
/// enum integers (0 Copy, 1 Bulk, 2 Reset, 3 Restore).</summary>
public enum BranchDifferenceOperation
{
    /// <summary>Replace the target branch's differences with the source
    /// branch's (items + variants + modifiers). Menu prices unchanged.</summary>
    Copy = 0,
    /// <summary>Adjust this branch's current prices (all foods on the menu,
    /// or one section/group) by percent or rupees, rounded to the nearest
    /// Rs. 10. A result equal to the menu leg clears the difference.</summary>
    Bulk = 1,
    /// <summary>Clear every difference in scope: menu price + sold here.</summary>
    Reset = 2,
    /// <summary>Set the exact difference state carried in the request
    /// (absent legs are cleared). The Undo leg.</summary>
    Restore = 3
}

/// <summary>How a bulk adjustment is expressed (0 Percent, 1 Rupees).</summary>
public enum BranchDifferenceBulkKind
{
    Percent = 0,
    Rupees = 1
}

/// <summary>One item difference: the branch price leg (null = menu price,
/// the availability leg alone differs), the sold-here leg, and the exact
/// sold-out-today expiry when the leg is not sold here in "today" mode
/// (null = until turned on / sold here). The expiry rides the state so
/// Copy carries it, Reset's Previous keeps it, and Restore (Undo) puts
/// back the EXACT instant — never a recomputed tomorrow-midnight.</summary>
public sealed record BranchDifferenceItemState(
    Guid MenuItemId, decimal? Price, bool IsAvailable,
    DateTime? SoldOutUntilUtc = null);

/// <summary>One size difference: the branch's absolute price for the size.</summary>
public sealed record BranchDifferenceVariantState(Guid VariantId, decimal Price);

/// <summary>One choice difference: the branch's delta for the choice.</summary>
public sealed record BranchDifferenceModifierState(Guid ModifierId, decimal PriceDelta);

/// <summary>The full difference state of one branch in batch scope.
/// Absence of a leg means "same as menu" (menu price, sold here).</summary>
public sealed record BranchDifferenceState(
    IReadOnlyList<BranchDifferenceItemState> Items,
    IReadOnlyList<BranchDifferenceVariantState> Variants,
    IReadOnlyList<BranchDifferenceModifierState> Modifiers);

/// <summary>
/// One smart batch. TargetBranchId is always required; SourceBranchId for
/// Copy (and must differ from the target); SectionId optionally narrows
/// Bulk to one group (null = all foods on the menu); BulkKind/BulkValue
/// for Bulk (percent in (-100, 1000], rupees within ±1,000,000); Restore
/// carries the exact state for Restore. IdempotencyKey is required
/// (1–120 chars): the same key with the same payload replays the original
/// result without re-applying; the same key with a different payload is
/// catalog.idempotency_conflict (409).
/// </summary>
public sealed record BranchDifferencesBatchRequest(
    Guid TargetBranchId,
    BranchDifferenceOperation Operation,
    Guid? SourceBranchId = null,
    Guid? SectionId = null,
    BranchDifferenceBulkKind? BulkKind = null,
    decimal? BulkValue = null,
    BranchDifferenceState? Restore = null,
    string IdempotencyKey = "");

/// <summary>The batch outcome: how many difference legs changed
/// (created/updated/cleared across items, variants and modifiers), the
/// menu items whose item or size legs changed, and the full difference
/// state before and after (Undo = Restore with Previous).</summary>
public sealed record BranchDifferencesBatchResultDto(
    int Changed,
    IReadOnlyList<Guid> ChangedMenuItemIds,
    BranchDifferenceState Previous,
    BranchDifferenceState Current);
