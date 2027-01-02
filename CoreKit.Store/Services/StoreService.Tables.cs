using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch sections, tables and table QR codes (ST-08, STR-FR-020/021/022), split
/// from StoreService following the established partial-class pattern. The three
/// surfaces share the module's disciplines — fresh tables.manage (or the
/// broader store.manage) on writes, tables.view (or store.view) on reads
/// (D-146A: tables.* were catalogue-only and enforced by no endpoint, so a
/// Manager holding tables.manage still could not set up a table), the
/// T-3 suspended-tenant check, store-scoped branch resolution, branch-scoped
/// section/table resolution (a foreign id is indistinguishable from a missing
/// one, STR-SEC-002/003), one staged audit row per actual mutation, and the
/// concurrency/unique-violation → 409 mappings on every save — and three
/// deliberate non-rules, each recorded in D-052:
///
///  - Sections are DUMB LABELS (name, display order, active flag): nothing in
///    this file lets a section gate, group-validate or otherwise behave.
///    Deactivating one touches nothing — its tables keep the reference and
///    their QR codes are unaffected.
///  - Tables are FURNITURE: no occupancy, no reservations, no hard delete, and
///    NO entitlement gate on their management (store.max_tables is not an
///    adopted key, §D.7; a takeaway-only branch may hold tables harmlessly).
///  - QR entitlement bites at VALIDATION time (the resolver), never at issue:
///    printing codes ahead of a plan upgrade is legitimate, and revocation is
///    never blocked by entitlement or capability — the kill switch always works.
///  - Stable QR (2027-01-02): the print operation NEVER rotates — a live
///    stable card reprints byte-identical, a live legacy card answers a plain
///    409 (it still works; the owner Changes QR once for a reprintable card).
///    Replace and Revoke are OWNER ONLY (fresh store.manage — a tables.manage
///    manager can print and pause, never kill or change a card). Deactivating
///    a table no longer revokes its QR. Pause is the staff lever that stops
///    NEW guest orders at one table while menu/bill stay visible.
///
/// Freeze matrix (the branch-write precedent, composed per surface): a Closed
/// STORE freezes every write here (BranchStoreAsync forWrite); a Closed BRANCH
/// freezes every section/table/QR write, and the freeze precedes even the
/// no-change shortcut (the ST-07 channels precedent); an INACTIVE TABLE
/// additionally freezes QR print/issue/replace only — printing a code for a
/// dead table is the one nonsense state — while revocation and pause stay
/// available on it.
/// </summary>
public sealed partial class StoreService
{
    // ---------------------------------------------------------------------------
    // Sections — dumb labels (STR-FR-020)
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<IReadOnlyList<BranchSectionDto>>> ListSectionsAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<IReadOnlyList<BranchSectionDto>>(fresh: false, ct, StorePermissionNames.TablesView, StorePermissionNames.View);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IReadOnlyList<BranchSectionDto>>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<IReadOnlyList<BranchSectionDto>>();
        if (await GuardTablesBranchAsync<IReadOnlyList<BranchSectionDto>>(branch.Id, write: false, ct) is { } branchGuard) return branchGuard;

        var rows = await _db.BranchSections.Where(x => x.BranchId == branch.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .ToListAsync(ct);
        return StoreResult<IReadOnlyList<BranchSectionDto>>.Success(rows.Select(ToSectionDto).ToArray());
    }

    public async Task<StoreResult<BranchSectionDto>> CreateSectionAsync(
        Guid branchId, CreateBranchSectionRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchSectionDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchSectionDto>("store.validation", "Section details are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchSectionDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchSectionDto>();
        if (await GuardTablesBranchAsync<BranchSectionDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchSectionDto>("store.invalid_transition", "A Closed branch's sections can no longer be changed.", 409);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateSection call ran: CreateBranchSectionRequestValidator lifts it verbatim.
        if (await FirstValidationErrorAsync(_createSectionValidator, request, ct) is { } error)
            return Fail<BranchSectionDto>("store.validation", error);
        var name = CleanText(request.Name)!;
        // The sections unique is NOT active-only (STR-DB-004): a deactivated
        // section's name stays taken until the section is renamed.
        var normalizedName = NormalizeName(name);
        if (await _db.BranchSections.AnyAsync(x => x.BranchId == branch.Id && x.NormalizedName == normalizedName, ct))
            return SectionNameTaken<BranchSectionDto>(name);

        var row = new BranchSection
        {
            Id = Guid.NewGuid(), BranchId = branch.Id, Name = name, NormalizedName = normalizedName,
            DisplayOrder = request.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.BranchSections.Add(row);
        StageBranchChildAudit(store!, branch, "section.created", "section", row.Id, null);
        if (await TrySaveTablesAsync<BranchSectionDto>(ct, async () =>
                await _db.BranchSections.AnyAsync(x => x.BranchId == branch.Id && x.NormalizedName == normalizedName, ct)
                    ? SectionNameTaken<BranchSectionDto>(name) : null) is { } saveFailure)
            return saveFailure;
        return StoreResult<BranchSectionDto>.Success(ToSectionDto(row));
    }

    public async Task<StoreResult<BranchSectionDto>> UpdateSectionAsync(
        Guid branchId, Guid sectionId, UpdateBranchSectionRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchSectionDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchSectionDto>("store.validation", "Section details are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchSectionDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchSectionDto>();
        if (await GuardTablesBranchAsync<BranchSectionDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchSectionDto>("store.invalid_transition", "A Closed branch's sections can no longer be changed.", 409);
        var row = await SectionRowAsync(branch, sectionId, ct);
        if (row is null) return SectionNotFound<BranchSectionDto>();
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateSection call ran: UpdateBranchSectionRequestValidator lifts it verbatim.
        if (await FirstValidationErrorAsync(_updateSectionValidator, request, ct) is { } error)
            return Fail<BranchSectionDto>("store.validation", error);
        var name = CleanText(request.Name)!;
        if (name == row.Name && request.DisplayOrder == row.DisplayOrder)
            return StoreResult<BranchSectionDto>.Success(ToSectionDto(row)); // no change: no save, no audit
        var normalizedName = NormalizeName(name);
        if (await _db.BranchSections.AnyAsync(x => x.BranchId == branch.Id && x.NormalizedName == normalizedName && x.Id != row.Id, ct))
            return SectionNameTaken<BranchSectionDto>(name);

        row.Name = name;
        row.NormalizedName = normalizedName;
        row.DisplayOrder = request.DisplayOrder;
        Touch(row);
        StageBranchChildAudit(store!, branch, "section.updated", "section", row.Id, null);
        if (await TrySaveTablesAsync<BranchSectionDto>(ct, async () =>
                await _db.BranchSections.AnyAsync(x => x.BranchId == branch.Id && x.NormalizedName == normalizedName && x.Id != row.Id, ct)
                    ? SectionNameTaken<BranchSectionDto>(name) : null) is { } saveFailure)
            return saveFailure;
        return StoreResult<BranchSectionDto>.Success(ToSectionDto(row));
    }

    public Task<StoreResult<BranchSectionDto>> DeactivateSectionAsync(Guid branchId, Guid sectionId, CancellationToken ct = default)
        => SetSectionActiveAsync(branchId, sectionId, active: false, ct);

    public Task<StoreResult<BranchSectionDto>> ActivateSectionAsync(Guid branchId, Guid sectionId, CancellationToken ct = default)
        => SetSectionActiveAsync(branchId, sectionId, active: true, ct);

    /// <summary>Flag flips, not lifecycle transitions: already-in-state is a
    /// success with no save and no audit row (the channels no-change precedent).
    /// Deactivation deliberately does NOT look at the section's tables — the
    /// label going inactive changes nothing about them (STR-FR-020).</summary>
    private async Task<StoreResult<BranchSectionDto>> SetSectionActiveAsync(
        Guid branchId, Guid sectionId, bool active, CancellationToken ct)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchSectionDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchSectionDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchSectionDto>();
        if (await GuardTablesBranchAsync<BranchSectionDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchSectionDto>("store.invalid_transition", "A Closed branch's sections can no longer be changed.", 409);
        var row = await SectionRowAsync(branch, sectionId, ct);
        if (row is null) return SectionNotFound<BranchSectionDto>();
        if (row.IsActive == active) return StoreResult<BranchSectionDto>.Success(ToSectionDto(row));

        row.IsActive = active;
        Touch(row);
        StageBranchChildAudit(store!, branch, active ? "section.activated" : "section.deactivated", "section", row.Id, null);
        if (await TrySaveTablesAsync<BranchSectionDto>(ct) is { } saveFailure) return saveFailure;
        return StoreResult<BranchSectionDto>.Success(ToSectionDto(row));
    }

    // ---------------------------------------------------------------------------
    // Tables — furniture (STR-FR-021)
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<IReadOnlyList<BranchTableDto>>> ListTablesAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<IReadOnlyList<BranchTableDto>>(fresh: false, ct, StorePermissionNames.TablesView, StorePermissionNames.View);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IReadOnlyList<BranchTableDto>>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<IReadOnlyList<BranchTableDto>>();
        if (await GuardTablesBranchAsync<IReadOnlyList<BranchTableDto>>(branch.Id, write: false, ct) is { } branchGuard) return branchGuard;

        var rows = await _db.BranchTables.Where(x => x.BranchId == branch.Id)
            .Include(x => x.Section)
            .ToListAsync(ct);
        // Live QR per table with its stable version (null version on a
        // live row = legacy card — the FE distinguishes via HasActiveQr).
        var liveQrRows = await _db.BranchTableQrs
            .Where(x => x.BranchId == branch.Id && x.Status == BranchTableQrStatus.Active)
            .Select(x => new { x.TableId, x.QrVersion })
            .ToListAsync(ct);
        var liveVersionByTable = liveQrRows.ToDictionary(x => x.TableId, x => x.QrVersion);
        // D-126 (B-15): failed QR attempts per table, summed over the
        // table's QR rows (current and rotated/revoked alike — probing a
        // dead code is exactly what staff need to see), in ONE grouped
        // query for the whole list.
        var failedRows = await _db.BranchTableQrs
            .Where(x => x.BranchId == branch.Id && x.FailedAttemptCount > 0)
            .GroupBy(x => x.TableId)
            .Select(g => new
            {
                TableId = g.Key,
                Count = g.Sum(x => x.FailedAttemptCount),
                LastAtUtc = g.Max(x => x.LastFailedAttemptAtUtc),
            })
            .ToListAsync(ct);
        var failedByTable = failedRows.ToDictionary(x => x.TableId, x => (x.Count, x.LastAtUtc));
        // Unsectioned tables lead (they are the default floor), then sections in
        // display order, tables by name inside each group — a stable, explainable
        // order for the owner's phone screen.
        var ordered = rows
            .OrderBy(x => x.Section is null ? 0 : 1)
            .ThenBy(x => x.Section?.DisplayOrder ?? 0)
            .ThenBy(x => x.Name).ThenBy(x => x.Id);
        return StoreResult<IReadOnlyList<BranchTableDto>>.Success(
            ordered.Select(x => ToTableDto(x, liveVersionByTable.ContainsKey(x.Id),
                failedByTable.TryGetValue(x.Id, out var failed) ? failed.Count : 0,
                failedByTable.TryGetValue(x.Id, out var last) ? last.LastAtUtc : null,
                liveVersionByTable.GetValueOrDefault(x.Id))).ToArray());
    }

    public async Task<StoreResult<BranchTableDto>> CreateTableAsync(
        Guid branchId, CreateBranchTableRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchTableDto>("store.validation", "Table details are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableDto>("store.invalid_transition", "A Closed branch's tables can no longer be changed.", 409);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateTable call ran: CreateBranchTableRequestValidator lifts it verbatim.
        // The same-branch section resolution below stays (foreign ≡ missing, STR-SEC-003).
        if (await FirstValidationErrorAsync(_createTableValidator, request, ct) is { } error)
            return Fail<BranchTableDto>("store.validation", error);
        BranchSection? section = null;
        if (request.SectionId is { } sectionId)
        {
            section = await SectionRowAsync(branch, sectionId, ct);
            if (section is null) return SectionNotFound<BranchTableDto>();
        }
        var name = CleanText(request.Name)!;
        if (await ActiveTableNameTakenAsync(branch.Id, name, excludingTableId: null, ct))
            return TableNameTaken<BranchTableDto>(name);

        var row = new BranchTable
        {
            Id = Guid.NewGuid(), BranchId = branch.Id, SectionId = section?.Id, Name = name,
            NormalizedName = NormalizeName(name),
            Capacity = request.Capacity, Notes = CleanText(request.Notes), IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.BranchTables.Add(row);
        StageBranchChildAudit(store!, branch, "table.created", "table", row.Id, null);
        if (await TrySaveTablesAsync<BranchTableDto>(ct, async () =>
                await ActiveTableNameTakenAsync(branch.Id, name, excludingTableId: null, ct)
                    ? TableNameTaken<BranchTableDto>(name) : null) is { } saveFailure)
            return saveFailure;
        row.Section = section;
        return StoreResult<BranchTableDto>.Success(ToTableDto(row, hasActiveQr: false));
    }

    public async Task<StoreResult<BranchTableDto>> UpdateTableAsync(
        Guid branchId, Guid tableId, UpdateBranchTableRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchTableDto>("store.validation", "Table details are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableDto>("store.invalid_transition", "A Closed branch's tables can no longer be changed.", 409);
        var row = await TableRowAsync(branch, tableId, ct);
        if (row is null) return TableNotFound<BranchTableDto>();
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateTable call ran: UpdateBranchTableRequestValidator lifts it verbatim.
        if (await FirstValidationErrorAsync(_updateTableValidator, request, ct) is { } error)
            return Fail<BranchTableDto>("store.validation", error);
        BranchSection? section = null;
        if (request.SectionId is { } sectionId)
        {
            section = await SectionRowAsync(branch, sectionId, ct);
            if (section is null) return SectionNotFound<BranchTableDto>();
        }
        var name = CleanText(request.Name)!;
        var notes = CleanText(request.Notes);
        if (name == row.Name && request.SectionId == row.SectionId
            && request.Capacity == row.Capacity && notes == row.Notes)
        {
            row.Section = await LoadSectionAsync(row.SectionId, ct);
            return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
        }
        // The active-name rule binds only while THIS table is active: an inactive
        // table's name is unconstrained by the partial unique index (renaming it
        // onto a live sibling's name is permitted — the conflict then surfaces
        // at reactivation, which checks before flipping).
        if (row.IsActive && await ActiveTableNameTakenAsync(branch.Id, name, row.Id, ct))
            return TableNameTaken<BranchTableDto>(name);

        row.Name = name;
        row.NormalizedName = NormalizeName(name);
        row.SectionId = section?.Id;
        row.Capacity = request.Capacity;
        row.Notes = notes;
        Touch(row);
        StageBranchChildAudit(store!, branch, "table.updated", "table", row.Id, null);
        if (await TrySaveTablesAsync<BranchTableDto>(ct, async () =>
                row.IsActive && await ActiveTableNameTakenAsync(branch.Id, name, row.Id, ct)
                    ? TableNameTaken<BranchTableDto>(name) : null) is { } saveFailure)
            return saveFailure;
        row.Section = section;
        return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
    }

    public async Task<StoreResult<BranchTableDto>> DeactivateTableAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableDto>("store.invalid_transition", "A Closed branch's tables can no longer be changed.", 409);
        var row = await TableRowAsync(branch, tableId, ct);
        if (row is null) return TableNotFound<BranchTableDto>();
        if (!row.IsActive)
        {
            row.Section = await LoadSectionAsync(row.SectionId, ct);
            return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
        }
        // OB-07 keep-complete: an open branch with dine-in on must keep
        // at least one active table, or dine-in shows with nowhere to
        // sit/order from. Turn dine-in off (or suspend) first.
        if (branch.Status == StoreBranchStatus.Active && branch.DineInEnabled
            && !await _db.BranchTables.AnyAsync(
                x => x.BranchId == branch.Id && x.IsActive && x.Id != row.Id, ct))
            return Fail<BranchTableDto>("store.incomplete",
                "This is the only table left and dine-in is on for this open branch. Turn dine-in off first, or suspend the branch.", 409);

        // Deactivation stays in the QR lifecycle's serialization domain: it
        // runs under the same per-table advisory lock as print/replace/revoke,
        // so a deactivation racing a print is ordered — the print either
        // completes first or sees the inactive table and refuses (ST-08
        // P2-2). The table row is reloaded under the lock — the pre-check
        // state is never trusted inside.
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeTableQrLockAsync(row.Id, ct);
                var fresh = await TableRowAsync(branch, row.Id, ct);
                if (fresh is null) return TableNotFound<BranchTableDto>();
                if (!fresh.IsActive)
                {
                    fresh.Section = await LoadSectionAsync(fresh.SectionId, ct);
                    return StoreResult<BranchTableDto>.Success(await TableDtoAsync(fresh, ct));
                }

                fresh.IsActive = false;
                Touch(fresh);
                // Stable-QR contract (2027-01-02): deactivation does NOT
                // revoke the table's QR. The printed card simply stops
                // resolving while the table is inactive (the resolver's
                // table-active leg) and works again on reactivation — no
                // reprint, no new card. Killing a card is the owner's
                // explicit Replace/Revoke, never a side effect here.
                StageBranchChildAudit(store!, branch, "table.deactivated", "table", fresh.Id, null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation(
                    "Table {TableId} of tenant {TenantId} deactivated; its QR code is kept and stops resolving while inactive.",
                    fresh.Id, tenantId);
                fresh.Section = await LoadSectionAsync(fresh.SectionId, ct);
                return StoreResult<BranchTableDto>.Success(await TableDtoAsync(fresh, ct));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<BranchTableDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<BranchTableDto>();
        }
    }

    public async Task<StoreResult<BranchTableDto>> ActivateTableAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableDto>("store.invalid_transition", "A Closed branch's tables can no longer be changed.", 409);
        var row = await TableRowAsync(branch, tableId, ct);
        if (row is null) return TableNotFound<BranchTableDto>();
        if (row.IsActive)
        {
            row.Section = await LoadSectionAsync(row.SectionId, ct);
            return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
        }
        // Reactivation is where a name an inactive table was renamed onto gets
        // arbitrated: the partial unique index would reject the flip, so the
        // service answers first with the same 409 the index would backstop.
        if (await ActiveTableNameTakenAsync(branch.Id, row.Name, row.Id, ct))
            return TableNameTaken<BranchTableDto>(row.Name);

        row.IsActive = true;
        Touch(row);
        StageBranchChildAudit(store!, branch, "table.activated", "table", row.Id, null);
        if (await TrySaveTablesAsync<BranchTableDto>(ct, async () =>
                await ActiveTableNameTakenAsync(branch.Id, row.Name, row.Id, ct)
                    ? TableNameTaken<BranchTableDto>(row.Name) : null) is { } saveFailure)
            return saveFailure;
        row.Section = await LoadSectionAsync(row.SectionId, ct);
        // Real QR state (2027-01-02): deactivation kept the card, so a
        // reactivated table may already have a live QR again.
        return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
    }

    // ---------------------------------------------------------------------------
    // Table QR codes — print-same/issue, owner replace/revoke (STR-FR-022)
    // ---------------------------------------------------------------------------

    /// <summary>MVP-04 (L5-20): staff checked the failed-QR signal and
    /// clear it. Zeroes the counter + last-try time on every QR row of
    /// the table (current and rotated alike, matching the summed read)
    /// and audits the reset. The QR codes themselves are untouched.</summary>
    public async Task<StoreResult<BranchTableDto>> ResetFailedQrAttemptsAsync(
        Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        var row = await TableRowAsync(branch, tableId, ct);
        if (row is null) return TableNotFound<BranchTableDto>();
        var qrRows = await _db.BranchTableQrs
            .Where(x => x.TableId == row.Id && x.FailedAttemptCount > 0)
            .ToListAsync(ct);
        foreach (var qr in qrRows)
        {
            qr.FailedAttemptCount = 0;
            qr.LastFailedAttemptAtUtc = null;
        }
        StageBranchChildAudit(store!, branch, "table.failed_qr_reset", "table", row.Id,
            qrRows.Count == 0 ? "No failed QR tries to clear." : "Failed QR tries cleared after staff check.");
        if (await TrySaveTablesAsync<BranchTableDto>(ct) is { } saveFailure) return saveFailure;
        row.Section = await LoadSectionAsync(row.SectionId, ct);
        return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
    }

    public async Task<StoreResult<BranchTableQrDto?>> GetTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableQrDto?>(fresh: false, ct, StorePermissionNames.TablesView, StorePermissionNames.View);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableQrDto?>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableQrDto?>();
        if (await GuardTablesBranchAsync<BranchTableQrDto?>(branch.Id, write: false, ct) is { } branchGuard) return branchGuard;
        var table = await TableRowAsync(branch, tableId, ct);
        if (table is null) return TableNotFound<BranchTableQrDto?>();
        // Metadata only — the token and its hash are never readable back
        // here (print/replace responses carry the token). Null means
        // "no live code"; QrVersion null on a live row means legacy.
        var live = await LiveQrAsync(table.Id, ct);
        return StoreResult<BranchTableQrDto?>.Success(live is null ? null : ToQrDto(live));
    }

    /// <summary>
    /// Print-same/issue (stable-QR contract, 2027-01-02; STR-API-003's
    /// single POST): this operation NEVER rotates a live card.
    ///  - No live code ⇒ issue a stable code at version
    ///    (max QrVersion for the table ?? 0) + 1.
    ///  - Live stable code ⇒ re-derive its token and verify the hash
    ///    against the stored TokenHash; on match return the SAME token
    ///    (audit table.qr_printed, no rotation — reprinting a tent card
    ///    can never kill the cards already on tables).
    ///  - Live stable code but the derivation key changed (hash
    ///    mismatch) ⇒ 409 store.qr_key_changed; nothing is rotated —
    ///    the printed card keeps validating (hash-only), and the owner
    ///    Changes QR (Replace) when a reprint is needed.
    ///  - Live legacy code (QrVersion null, random token) ⇒ 409
    ///    store.qr_legacy_reprint_unavailable; the old card still works,
    ///    the owner Changes QR once to get a reprintable card.
    ///  - Derivation key missing/short ⇒ 503
    ///    store.qr_key_not_configured (fail closed; legacy validation
    ///    is unaffected — it never needs the key).
    /// The per-table advisory lock serializes concurrent submits; the
    /// partial unique (TableId) WHERE Active is the structural backstop,
    /// and any 23505 escaping the lock maps to
    /// store.concurrency_conflict, never a 500. The raw token is never
    /// staged into an audit row, a reason field, or a log line
    /// (STR-SEC-016); the derivation key is never logged either.
    /// </summary>
    public async Task<StoreResult<IssueBranchTableQrResult>> IssueTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<IssueBranchTableQrResult>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IssueBranchTableQrResult>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<IssueBranchTableQrResult>();
        if (await GuardTablesBranchAsync<IssueBranchTableQrResult>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<IssueBranchTableQrResult>("store.invalid_transition", "A Closed branch's table QR codes can no longer be changed.", 409);
        var table = await TableRowAsync(branch, tableId, ct);
        if (table is null) return TableNotFound<IssueBranchTableQrResult>();
        if (!table.IsActive)
            return Fail<IssueBranchTableQrResult>("store.invalid_transition",
                "A QR code cannot be printed for an inactive table; reactivate the table first.", 409);

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                // Cleared per attempt so an execution-strategy retry restages
                // from a clean tracker instead of double-inserting the previous
                // attempt's rows (independent review, ST-08 P3-2).
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeTableQrLockAsync(table.Id, ct);
                // Re-read under the lock: the pre-check state may be stale by the
                // time this transaction owns the table's QR landscape. The
                // table's active flag is re-checked HERE, not only at the
                // pre-check — a deactivation racing this print takes the same
                // lock, and whichever of the two commits second must see the
                // other's outcome (independent review, ST-08 P2-2).
                var freshTable = await _db.BranchTables.FirstOrDefaultAsync(x => x.Id == table.Id, ct);
                if (freshTable is null) return TableNotFound<IssueBranchTableQrResult>();
                if (!freshTable.IsActive)
                    return Fail<IssueBranchTableQrResult>("store.invalid_transition",
                        "A QR code cannot be printed for an inactive table; reactivate the table first.", 409);
                var live = await LiveQrAsync(table.Id, ct);
                if (live is not null && live.QrVersion is null)
                    return Fail<IssueBranchTableQrResult>("store.qr_legacy_reprint_unavailable",
                        "This table's QR card is an old-style card and cannot be reprinted. The card on the table still works. The owner must use Change QR once to get a card that can be reprinted.", 409);
                var key = _tableQrOptions.KeyBytesOrNull();
                if (key is null) return QrKeyNotConfigured<IssueBranchTableQrResult>();
                if (live is not null)
                {
                    // Reprint: re-derive and prove it is the same card
                    // before handing the token back. A mismatch means
                    // the server key changed under this card — refuse
                    // plainly, rotate nothing.
                    var derived = TableQrToken.DeriveStable(key, tenantId, store!.Id,
                        branch.Id, table.Id, live.QrVersion!.Value);
                    if (!string.Equals(TableQrToken.Hash(derived), live.TokenHash, StringComparison.Ordinal))
                        return Fail<IssueBranchTableQrResult>("store.qr_key_changed",
                            "This QR card cannot be reprinted because the shop's QR key has changed. The card on the table still works. The owner can use Change QR to make a new card.", 409);
                    StageBranchChildAudit(store!, branch, "table.qr_printed", "table_qr", live.Id, null);
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    _logger?.LogInformation("Table QR printed (same card) for table {TableId} of tenant {TenantId}.",
                        table.Id, tenantId);
                    return StoreResult<IssueBranchTableQrResult>.Success(
                        new IssueBranchTableQrResult(ToQrDto(live), derived));
                }
                var version = await NextQrVersionAsync(table.Id, ct);
                var rawToken = TableQrToken.DeriveStable(key, tenantId, store!.Id,
                    branch.Id, table.Id, version);
                var row = new BranchTableQr
                {
                    Id = Guid.NewGuid(), TableId = table.Id, BranchId = branch.Id,
                    TokenHash = TableQrToken.Hash(rawToken), QrVersion = version,
                    Status = BranchTableQrStatus.Active,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchTableQrs.Add(row);
                StageBranchChildAudit(store!, branch, "table.qr_issued", "table_qr", row.Id, null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                // Operation + table id ONLY (D-060): the raw token, its hash
                // and the derivation key are secrets for log purposes
                // exactly as they are for the audit rows.
                _logger?.LogInformation("Table QR issued for table {TableId} of tenant {TenantId}.",
                    table.Id, tenantId);
                return StoreResult<IssueBranchTableQrResult>.Success(
                    new IssueBranchTableQrResult(ToQrDto(row), rawToken));
            });
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The lock was bypassed (non-PostgreSQL provider) or a hash collision
            // occurred: either way a live code now exists that this call did not
            // create — the honest answer is the module's concurrency 409
            // (STR-DB-002: a 23505 surfaces as its 409, never a 500).
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<IssueBranchTableQrResult>();
        }
    }

    /// <summary>
    /// Owner-only Replace ("Change QR", 2027-01-02): the ONE operation
    /// that kills the live card — fresh store.manage only (endpoint and
    /// this preamble), so a tables.manage manager can print and pause
    /// but never change a card. Revokes the live code (closed reason
    /// "replaced"; a legacy card is replaced exactly the same way) and
    /// issues the next stable version in the same save, so the old
    /// token is invalid the moment this commits — no grace window.
    /// With no live code it simply issues the next version. A missing/
    /// short derivation key answers 503 BEFORE anything is revoked:
    /// a failed Replace must never kill the card on the table.
    /// </summary>
    public async Task<StoreResult<IssueBranchTableQrResult>> ReplaceTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<IssueBranchTableQrResult>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IssueBranchTableQrResult>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<IssueBranchTableQrResult>();
        if (await GuardTablesBranchAsync<IssueBranchTableQrResult>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<IssueBranchTableQrResult>("store.invalid_transition", "A Closed branch's table QR codes can no longer be changed.", 409);
        var table = await TableRowAsync(branch, tableId, ct);
        if (table is null) return TableNotFound<IssueBranchTableQrResult>();
        if (!table.IsActive)
            return Fail<IssueBranchTableQrResult>("store.invalid_transition",
                "A QR code cannot be changed for an inactive table; reactivate the table first.", 409);
        var key = _tableQrOptions.KeyBytesOrNull();
        if (key is null) return QrKeyNotConfigured<IssueBranchTableQrResult>();

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeTableQrLockAsync(table.Id, ct);
                var freshTable = await _db.BranchTables.FirstOrDefaultAsync(x => x.Id == table.Id, ct);
                if (freshTable is null) return TableNotFound<IssueBranchTableQrResult>();
                if (!freshTable.IsActive)
                    return Fail<IssueBranchTableQrResult>("store.invalid_transition",
                        "A QR code cannot be changed for an inactive table; reactivate the table first.", 409);
                var live = await LiveQrAsync(table.Id, ct);
                if (live is not null)
                {
                    live.Status = BranchTableQrStatus.Revoked;
                    live.RevokedAtUtc = UtcNow;
                    live.RevocationReason = "replaced";
                }
                var version = await NextQrVersionAsync(table.Id, ct);
                var rawToken = TableQrToken.DeriveStable(key, tenantId, store!.Id,
                    branch.Id, table.Id, version);
                var row = new BranchTableQr
                {
                    Id = Guid.NewGuid(), TableId = table.Id, BranchId = branch.Id,
                    TokenHash = TableQrToken.Hash(rawToken), QrVersion = version,
                    Status = BranchTableQrStatus.Active,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchTableQrs.Add(row);
                StageBranchChildAudit(store!, branch, "table.qr_replaced", "table_qr", row.Id, null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Table QR replaced for table {TableId} of tenant {TenantId}.",
                    table.Id, tenantId);
                return StoreResult<IssueBranchTableQrResult>.Success(
                    new IssueBranchTableQrResult(ToQrDto(row), rawToken));
            });
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<IssueBranchTableQrResult>();
        }
    }

    /// <summary>
    /// Pause/resume guest ordering at one table (2027-01-02): the staff
    /// lever (tables.manage | store.manage, fresh). Idempotent —
    /// already-in-state succeeds with no save and no audit row (the
    /// channels no-change precedent). Pausing never touches the QR,
    /// the session or the bill: the card still resolves (menu/bill
    /// visible) and Orders refuses only NEW guest order/session
    /// creation while paused.
    /// </summary>
    public async Task<StoreResult<BranchTableDto>> SetTableOrderingPausedAsync(
        Guid branchId, Guid tableId, bool paused, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchTableDto>(fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableDto>();
        if (await GuardTablesBranchAsync<BranchTableDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableDto>("store.invalid_transition", "A Closed branch's tables can no longer be changed.", 409);
        var row = await TableRowAsync(branch, tableId, ct);
        if (row is null) return TableNotFound<BranchTableDto>();
        if (row.OrderingPaused == paused)
        {
            row.Section = await LoadSectionAsync(row.SectionId, ct);
            return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
        }
        row.OrderingPaused = paused;
        Touch(row);
        StageBranchChildAudit(store!, branch,
            paused ? "table.ordering_paused" : "table.ordering_resumed", "table", row.Id, null);
        if (await TrySaveTablesAsync<BranchTableDto>(ct) is { } saveFailure) return saveFailure;
        _logger?.LogInformation("Table {TableId} of tenant {TenantId} guest ordering {State}.",
            row.Id, tenantId, paused ? "paused" : "resumed");
        row.Section = await LoadSectionAsync(row.SectionId, ct);
        return StoreResult<BranchTableDto>.Success(await TableDtoAsync(row, ct));
    }

    /// <summary>
    /// Revokes the table's live code — OWNER ONLY (2027-01-02: fresh
    /// store.manage in this preamble and at the endpoint; a tables.manage
    /// manager is refused). Revocation is the kill switch and is never
    /// blocked by entitlement or capability (neither is consulted here); the
    /// standard freezes still apply (Closed store/branch), and an inactive table
    /// may still have its code revoked — revocation only removes function. A
    /// table with no live code answers store.not_found: a success here must mean
    /// a live code actually died. The row's RevocationReason is the closed
    /// server value "revoked"; the caller's free-text reason goes to the audit
    /// row only.
    /// </summary>
    public async Task<StoreResult<BranchTableQrDto>> RevokeTableQrAsync(
        Guid branchId, Guid tableId, RevokeBranchTableQrRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<BranchTableQrDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchTableQrDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchTableQrDto>();
        if (await GuardTablesBranchAsync<BranchTableQrDto>(branch.Id, write: true, ct) is { } branchGuard) return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchTableQrDto>("store.invalid_transition", "A Closed branch's table QR codes can no longer be changed.", 409);
        var table = await TableRowAsync(branch, tableId, ct);
        if (table is null) return TableNotFound<BranchTableQrDto>();

        // Shape validation (FluentValidation Stage 4): RevokeBranchTableQrRequestValidator
        // is deliberately rule-free by the ST-08 oracle-free design (the optional reason
        // is truncated onto the audit row, never rejected, and no distinguishable
        // per-field QR failure may exist), so this execution point can never fail today.
        if (await FirstValidationErrorAsync(_revokeTableQrValidator, request ?? new RevokeBranchTableQrRequest(), ct) is { } qrValidation)
            return Fail<BranchTableQrDto>("store.validation", qrValidation);

        // Revocation takes the same per-table lock as print/replace and
        // deactivation (ST-08 P2-2): a revoke racing a replace must revoke
        // the code that is live when the lock is held — never stamp
        // "revoked" over a row the replace already closed, or miss the
        // successor it just issued. The
        // live row is therefore re-read inside the lock, and the no-live-code
        // 404 is answered from that re-read.
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeTableQrLockAsync(table.Id, ct);
                var live = await LiveQrAsync(table.Id, ct);
                if (live is null)
                    return Fail<BranchTableQrDto>("store.not_found", "The table has no active QR code.", 404);

                live.Status = BranchTableQrStatus.Revoked;
                live.RevokedAtUtc = UtcNow;
                live.RevocationReason = "revoked";
                StageBranchChildAudit(store!, branch, "table.qr_revoked", "table_qr", live.Id, request?.Reason);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Table QR revoked for table {TableId} of tenant {TenantId}.", table.Id, tenantId);
                return StoreResult<BranchTableQrDto>.Success(ToQrDto(live));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<BranchTableQrDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<BranchTableQrDto>();
        }
    }

    // ---------------------------------------------------------------------------
    // Tables/QR helpers
    // ---------------------------------------------------------------------------

    /// <summary>Branch-scoped section resolution (STR-SEC-002/003): loaded by
    /// (BranchId, SectionId) with BranchId taken from the caller's own branch —
    /// a section of another branch (or tenant) is indistinguishable from a
    /// missing one.</summary>
    private Task<BranchSection?> SectionRowAsync(StoreBranch branch, Guid sectionId, CancellationToken ct)
        => _db.BranchSections.FirstOrDefaultAsync(x => x.Id == sectionId && x.BranchId == branch.Id, ct);

    /// <summary>Branch-scoped table resolution — same discipline as sections.</summary>
    private Task<BranchTable?> TableRowAsync(StoreBranch branch, Guid tableId, CancellationToken ct)
        => _db.BranchTables.FirstOrDefaultAsync(x => x.Id == tableId && x.BranchId == branch.Id, ct);

    private Task<BranchSection?> LoadSectionAsync(Guid? sectionId, CancellationToken ct)
        => sectionId is { } id
            ? _db.BranchSections.FirstOrDefaultAsync(x => x.Id == id, ct)
            : Task.FromResult<BranchSection?>(null);

    /// <summary>The table's one live QR code, if any (the partial unique index
    /// guarantees there can never be two).</summary>
    private Task<BranchTableQr?> LiveQrAsync(Guid tableId, CancellationToken ct)
        => _db.BranchTableQrs.FirstOrDefaultAsync(
            x => x.TableId == tableId && x.Status == BranchTableQrStatus.Active, ct);

    /// <summary>One table DTO with its real live-QR state (presence +
    /// stable version; version null on a live row = legacy card).</summary>
    private async Task<BranchTableDto> TableDtoAsync(BranchTable row, CancellationToken ct)
    {
        var live = await _db.BranchTableQrs.AsNoTracking()
            .Where(x => x.TableId == row.Id && x.Status == BranchTableQrStatus.Active)
            .Select(x => new { x.QrVersion })
            .FirstOrDefaultAsync(ct);
        return ToTableDto(row, live is not null, qrVersion: live?.QrVersion);
    }

    /// <summary>The next stable QR version for a table: max issued
    /// version + 1 (legacy rows carry no version and do not count).
    /// Callers hold the per-table lock, so versions never repeat.</summary>
    private async Task<int> NextQrVersionAsync(Guid tableId, CancellationToken ct)
        => (await _db.BranchTableQrs
            .Where(x => x.TableId == tableId && x.QrVersion != null)
            .MaxAsync(x => x.QrVersion, ct) ?? 0) + 1;

    /// <summary>The fail-closed derivation-key refusal (2027-01-02):
    /// plain words, no key material, nothing rotated or revoked.</summary>
    private static StoreResult<T> QrKeyNotConfigured<T>()
        => Fail<T>("store.qr_key_not_configured",
            "Table QR cards cannot be printed right now because the shop's QR key is not set up. Please ask the owner to set it up, then try again.", 503);

    /// <summary>The duplicate-arbitration form of a section/table
    /// name (2026-12-16): trimmed, every internal whitespace run
    /// collapsed to one space, upper-invariant. The migration
    /// backfill applies the same rule in SQL; the unique indexes on
    /// (BranchId, NormalizedName) make the rule structural.</summary>
    internal static string NormalizeName(string name)
        => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();

    /// <summary>The active-name rule (STR-FR-021): a name is taken when another
    /// ACTIVE table in the branch already carries it (normalized form).</summary>
    private Task<bool> ActiveTableNameTakenAsync(Guid branchId, string name, Guid? excludingTableId, CancellationToken ct)
    {
        var normalized = NormalizeName(name);
        return _db.BranchTables.AnyAsync(x => x.BranchId == branchId && x.IsActive
            && x.NormalizedName == normalized
            && x.Id != (excludingTableId ?? Guid.Empty), ct);
    }

    /// <summary>The per-table advisory lock serializing the table's whole QR
    /// lifecycle — print/issue, replace, revoke, and table deactivation —
    /// for one table. Callers must already hold a transaction; on non-PostgreSQL
    /// providers the call is skipped and the partial unique index arbitrates
    /// (the TakeBranchLockAsync precedent).</summary>
    private async Task TakeTableQrLockAsync(Guid tableId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"store:table-qr:{tableId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    /// <summary>
    /// The tables save (modelled on TrySaveHoursAsync): TrySaveAsync's
    /// concurrency mapping PLUS the unique-violation mapping (STR-DB-002). On a
    /// 23505 the caller's re-read decides whether the loss was one of the named
    /// name-uniqueness rules (its specific 409) or an unnamed race (the
    /// concurrency 409) — either way a 409, never a 500.
    /// </summary>
    private async Task<StoreResult<T>?> TrySaveTablesAsync<T>(CancellationToken ct,
        Func<Task<StoreResult<T>?>>? onUniqueViolation = null)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<T>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            if (onUniqueViolation is not null && await onUniqueViolation() is { } specific) return specific;
            return ConcurrencyConflict<T>();
        }
    }

    private void StageBranchChildAudit(Domain.Store store, StoreBranch branch, string operation,
        string entityType, Guid entityId, string? reason)
    {
        _db.AuditLogs.Add(new StoreAuditLog
        {
            Id = Guid.NewGuid(), TenantId = store.TenantId, StoreId = store.Id, BranchId = branch.Id,
            Operation = operation, EntityType = entityType, EntityId = entityId.ToString("N"),
            ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private void Touch(BranchSection row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void Touch(BranchTable row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    // Internal since FluentValidation Stage 4: the section validators delegate to it verbatim.
    internal static string? ValidateSection(string? name, int displayOrder)
    {
        var clean = CleanText(name);
        if (clean is null || clean.Length > 160) return "A section name of at most 160 characters is required.";
        if (displayOrder < 0) return "The section display order cannot be negative.";
        return null;
    }

    // Internal since FluentValidation Stage 4: the table validators delegate to it verbatim.
    internal static string? ValidateTable(string? name, int? capacity, string? notes)
    {
        var clean = CleanText(name);
        if (clean is null || clean.Length > 160) return "A table name of at most 160 characters is required.";
        if (capacity is < 1 or > 100) return "The table capacity, when given, must be between 1 and 100 seats.";
        if (CleanText(notes) is { Length: > 500 }) return "The table notes must be at most 500 characters.";
        return null;
    }

    private static StoreResult<T> SectionNameTaken<T>(string name)
        => Fail<T>("store.section_name_taken", $"A section named '{name}' already exists in this branch.", 409);

    private static StoreResult<T> TableNameTaken<T>(string name)
        => Fail<T>("store.table_name_taken", $"An active table named '{name}' already exists in this branch.", 409);

    private static StoreResult<T> SectionNotFound<T>()
        => Fail<T>("store.not_found", "Section was not found.", 404);

    private static StoreResult<T> TableNotFound<T>()
        => Fail<T>("store.not_found", "Table was not found.", 404);

    private static BranchSectionDto ToSectionDto(BranchSection row) => new(
        row.Id, row.BranchId, row.Name, row.DisplayOrder, row.IsActive, row.CreatedAtUtc, row.UpdatedAtUtc);

    private static BranchTableDto ToTableDto(BranchTable row, bool hasActiveQr,
        int failedQrAttemptCount = 0, DateTime? lastFailedQrAttemptAtUtc = null,
        int? qrVersion = null) => new(
        row.Id, row.BranchId, row.SectionId, row.Section?.Name, row.Name, row.Capacity, row.Notes,
        row.IsActive, hasActiveQr, row.CreatedAtUtc, row.UpdatedAtUtc, failedQrAttemptCount,
        lastFailedQrAttemptAtUtc, row.OrderingPaused, qrVersion);

    private static BranchTableQrDto ToQrDto(BranchTableQr row) => new(
        row.Id, row.TableId, row.Status, row.CreatedAtUtc, row.RevokedAtUtc, row.RevocationReason,
        row.QrVersion);
}
