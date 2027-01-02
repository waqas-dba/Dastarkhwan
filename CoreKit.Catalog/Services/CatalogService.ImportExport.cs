using System.Globalization;
using System.Text;
using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — CSV import/export (CAT-13/CAT-14). Import is a STAGED
/// workflow: the CSV file is bounded, decoded as UTF-8 text and parsed into staged rows the
/// merchant reviews and edits; confirm applies the rows THROUGH the module's
/// own service operations (products, variants, sections, placements — with
/// their validations and audit) into a DRAFT menu, exactly once and ATOMICALLY:
/// the claim, every row's application and the session's Confirmed close-out
/// commit in ONE transaction or not at all (D-078/F-2 + F-3), so a failed
/// confirm applies nothing and leaves the session staged for a retry. Nothing
/// here publishes, and duplicates are never silently overwritten: a name match
/// is a visible UpdateMatched resolution the merchant can change to Skip.
/// </summary>
public sealed partial class CatalogService
{
    private const long MaxImportBytes = 1L * 1024 * 1024;

    /// <summary>
    /// Abandoned staged import sessions are pruned after this window. A Staged
    /// session with no confirm claim can never be applied (the claim is written
    /// atomically at confirm start), so past the window it is dead weight holding
    /// its parsed rows. Confirmed and Discarded sessions are the merchant's
    /// history and are never pruned.
    /// </summary>
    private static readonly TimeSpan ImportSessionRetention = TimeSpan.FromHours(24);

    /// <summary>The staged-row cap the import contract advertises (10,000 rows
    /// per session) — enforced by the parser (ERR-3: the claim previously had
    /// no code behind it; ParseCsv could never produce the failure).</summary>
    // Internal since FluentValidation Stage 4: StageCatalogImportRowsRequestValidator
    // mirrors this lifted cap verbatim for the stage-request envelope.
    internal const int MaxStagedRows = 10_000;
    private const string CsvContentType = "text/csv";

    /// <summary>CTO-03 session cap: staged (not yet confirmed/discarded)
    /// import lists per store. Each staged list holds up to 10,000 rows;
    /// without a cap, abandoned lists accumulate unboundedly inside the
    /// 24h retention window and two open lists can be confirmed over each
    /// other. Five is generous for a merchant mid-setup (one list being
    /// checked, a retry, a second sheet) and small enough to bound the
    /// staged-row storage. Confirmed/discarded history never counts.</summary>
    internal const int MaxStagedSessionsPerStore = 5;

    // CTO-03 per-row caps: the counts one staged row may carry. Beyond
    // these the row stages with a plain error the merchant fixes or skips
    // in review (never a wholesale rejection, never a silent truncation).
    // Generous for a real menu — a food with more than 20 sizes or an
    // extras group with more than 50 choices is a data accident, not a
    // menu — and they bound what one row can make confirm write.
    internal const int MaxVariantCandidatesPerRow = 20;
    internal const int MaxModifierGroupsPerRow = 20;
    internal const int MaxModifiersPerGroup = 50;
    internal const int MaxDealComponentsPerRow = 20;
    /// <summary>Serialized-size cap for one row's entity payload (CTO-02):
    /// the payload is a handful of names/numbers; anything larger is not
    /// a menu row.</summary>
    internal const int MaxEntityPayloadBytes = 32 * 1024;

    // ---------------------------------------------------------------------------
    // Staging
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogImportSessionDetailDto>> StageImportAsync(
        Stream content, string? fileName, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportSessionDetailDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        ArgumentNullException.ThrowIfNull(content);
        var name = CleanText(fileName) ?? "import.csv";
        if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return Fail<CatalogImportSessionDetailDto>("catalog.import_unsupported_file",
                "Only .csv files are supported.", 400);

        // Bounded read: one byte past the limit is enough to reject the file.
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxImportBytes)
                return Fail<CatalogImportSessionDetailDto>("catalog.import_too_large",
                    "The CSV file is larger than the 1 MB import limit.", 400);
        }
var bytes = buffer.ToArray();
var text = Encoding.UTF8.GetString(bytes);
// Strip a leading UTF-8 BOM (Excel's "CSV UTF-8" adds one) so the first
// header isn't corrupted into "\uFEFFSection".
if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);

        // Parse CSV: header row + data rows
        var parsed = ParseCsv(text);
        if (parsed.FailureCode is not null)
            return Fail<CatalogImportSessionDetailDto>(parsed.FailureCode,
                parsed.FailureCode == "catalog.import_too_large"
                    ? "The CSV file exceeds the import limits (10,000 staged rows)."
                    : "The CSV file could not be read.", 400);

        return await StageParsedRowsAsync(scope!, parsed.Rows!, name, ct);
    }

    /// <summary>
    /// Stages client-mapped rows (D-100): rows a client parsed and
    /// column-mapped itself — the future frontend's menu-editor mapper, Excel
    /// or CSV — arrive as structured data; the server never sees the file.
    /// The staged-row cap is a request-level rejection here (the CSV path
    /// enforces it inside the parser); everything after materialization is
    /// the shared staging tail, so a JSON-staged session is indistinguishable
    /// from a file-staged one in review, edit and confirm.
    /// </summary>
    public async Task<CatalogResult<CatalogImportSessionDetailDto>> StageImportRowsAsync(
        StageCatalogImportRowsRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportSessionDetailDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogImportSessionDetailDto>("catalog.validation", "Import rows are required.");
        // Envelope shape validation (FluentValidation Stage 4) at the position
        // the former inline envelope checks ran: StageCatalogImportRowsRequestValidator
        // lifts the no-rows, staged-row-cap and null-element rules verbatim, in
        // the same order, each carrying the failure code the service answered
        // with (import_unreadable / import_too_large / validation) — the first
        // error's code and message are mapped through unchanged. ROW CONTENT
        // is not validated here: it stays staged per-row by ValidateImportRow
        // below, by design (a bad row stages with a visible error).
        var envelope = await _stageImportRowsValidator.ValidateAsync(request, ct);
        if (!envelope.IsValid)
        {
            var first = envelope.Errors[0];
            return Fail<CatalogImportSessionDetailDto>(
                string.IsNullOrWhiteSpace(first.ErrorCode) ? "catalog.validation" : first.ErrorCode,
                ToValidationFailure(envelope));
        }
        var name = CleanText(request.SourceLabel) ?? "client-import";
        if (CleanPartKey(request.PartKey) is { } keyError)
            return Fail<CatalogImportSessionDetailDto>("catalog.validation", keyError);
        var rows = MaterializeImportRows(request.Rows, rowNumberOffset: 0, scope!.TenantId);
        return await StageParsedRowsAsync(scope!, rows, name, ct,
            stageKey: CleanText(request.PartKey));
    }

    /// <summary>CTO-03: an idempotency key, when supplied, must fit its
    /// column — an over-long key is refused plainly instead of truncating
    /// into a key that would never match its own retry.</summary>
    private static string? CleanPartKey(string? partKey)
        => CleanText(partKey) is { Length: > 64 }
            ? "The import send key is too long. Please send the list again from the import page."
            : null;

    /// <summary>Materializes client-mapped rows into the parser's internal
    /// row shape (shared by first-part staging and chunk append, CTO-01, so a
    /// row stages identically whichever part it arrived in). Row numbers are
    /// offset by the rows already in the session.</summary>
    private static List<ParsedImportRow> MaterializeImportRows(
        IReadOnlyList<StageCatalogImportRowDto> input, int rowNumberOffset, Guid tenantId)
    {
        var rows = new List<ParsedImportRow>(input.Count);
        for (var i = 0; i < input.Count; i++)
        {
            var row = input[i];
            // BE-11: a client that parsed our own export carries the
            // formula-neutralization prefix on EVERY text cell (section,
            // product, description, variant-column headers) — reverse
            // it on all of them, not just the product name.
            var candidates = (row.VariantCandidates ?? Array.Empty<CatalogImportVariantCandidateDto>())
                .Select(c => c is null
                    ? new CatalogImportVariantCandidateDto(string.Empty, null)
                    : c with
                {
                    ColumnName = DenormalizeSpreadsheetFormula(CleanText(c.ColumnName) ?? string.Empty)
                })
                .ToArray();
            var productName = DenormalizeSpreadsheetFormula(CleanText(row.ProductName) ?? string.Empty);
            var sheetName = CleanText(row.SheetName) ?? "Sheet1";
            var sectionName = CleanText(row.SectionName) is { } rawSection
                ? DenormalizeSpreadsheetFormula(rawSection) : null;
            var description = CleanText(row.Description) is { } rawDescription
                ? DenormalizeSpreadsheetFormula(rawDescription) : null;
            // B-22: the richer fields stage through the same row validation —
            // a bad image URL, over-length prep notes or an invalid modifier
            // spec become the row's review error, never a confirm-time loss.
            var imageUrl = CleanText(row.ImageUrl);
            var prepNotes = CleanText(row.PrepNotes);
            // CTO-02: the row's kind decides its validation. A product row
            // takes the original rules; every other kind takes its own
            // (ValidateEntityRow) — a category row has no price to check,
            // a discount row must not be refused for a missing group.
            var entity = CleanEntityPayload(row.Entity);
            var error = (row.EntityKind == CatalogImportEntityKind.Product
                    ? ValidateImportRow(sectionName, productName, description,
                        row.Price, candidates, imageUrl, prepNotes, row.ModifierGroups, tenantId)
                      ?? (entity?.DiscountEnabled is { } discountEnabled
                          ? ValidateDiscount(discountEnabled, entity.DiscountType, entity.DiscountValue)
                          : null)
                    : ValidateEntityRow(row.EntityKind, sectionName, productName, description,
                        row.Price, imageUrl, prepNotes, row.ModifierGroups, entity, tenantId))
                ?? ValidateSheetName(sheetName);
            rows.Add(new ParsedImportRow(
                sheetName, rowNumberOffset + i + 1, sectionName, productName, description,
                row.Price, row.PriceIsFormula, candidates, error,
                imageUrl, row.ModifierGroups, prepNotes,
                row.EntityKind, entity));
        }
        return rows;
    }

    /// <summary>
    /// Appends one bounded part of a chunked structured-rows import (CTO-01)
    /// to a still-Staged session: the client sends a large list in parts that
    /// each fit the host's 1 MB request-body ceiling instead of one body the
    /// transport rejects. The session-total cap is the same 10,000 rows —
    /// parts cannot stage past it — and row numbers continue where the
    /// previous part stopped. The conditional session-row update inside the
    /// transaction (the UpdateImportRowAsync BE-10 discipline) serializes
    /// appends against each other and against a confirm claim, so the cap
    /// check and the insert cannot interleave with either.
    /// </summary>
    public async Task<CatalogResult<CatalogImportSessionDto>> AppendImportRowsAsync(
        Guid sessionId, StageCatalogImportRowsRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportSessionDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogImportSessionDto>("catalog.validation", "Import rows are required.");
        var envelope = await _stageImportRowsValidator.ValidateAsync(request, ct);
        if (!envelope.IsValid)
        {
            var first = envelope.Errors[0];
            return Fail<CatalogImportSessionDto>(
                string.IsNullOrWhiteSpace(first.ErrorCode) ? "catalog.validation" : first.ErrorCode,
                ToValidationFailure(envelope));
        }
        if (CleanPartKey(request.PartKey) is { } keyError)
            return Fail<CatalogImportSessionDto>("catalog.validation", keyError);
        var partKey = CleanText(request.PartKey);
        var session = await _db.ImportSessions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == sessionId && x.StoreId == scope!.Store.StoreId, ct);
        if (session is null)
            return Fail<CatalogImportSessionDto>("catalog.not_found", "Import session was not found.", 404);
        if (session.Status != CatalogImportStatus.Staged)
            return Fail<CatalogImportSessionDto>("catalog.import_not_staged",
                "Only a staged import can receive more rows; this session is already closed.", 409);
        if (session.ConfirmationKey is not null)
            return Fail<CatalogImportSessionDto>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var stillStaged = await _db.ImportSessions
            .Where(x => x.Id == session.Id && x.StoreId == scope!.Store.StoreId
                && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.FileName, session.FileName), ct);
        if (stillStaged != 1)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportSessionDto>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        }
        var existingCount = await _db.ImportRows.CountAsync(x => x.SessionId == session.Id, ct);
        // CTO-03 append idempotency: this part already landed (its rows
        // carry the part key) — a retry after a lost response answers the
        // session as it stands and adds nothing. Checked INSIDE the
        // transaction under the session-row lock above, so two concurrent
        // retries of the same part cannot both pass.
        if (partKey is not null
            && await _db.ImportRows.AnyAsync(
                x => x.SessionId == session.Id && x.AppendPartKey == partKey, ct))
        {
            await tx.RollbackAsync(ct);
            return CatalogResult<CatalogImportSessionDto>.Success(new CatalogImportSessionDto(
                session.Id, session.FileName, session.Status, session.TargetMenuId,
                existingCount, session.AppliedCount, session.CreatedAtUtc, session.ConfirmedAtUtc));
        }
        if (existingCount + request.Rows.Count > MaxStagedRows)
        {
            await tx.RollbackAsync(ct);
            return Fail<CatalogImportSessionDto>("catalog.import_too_large",
                $"The import exceeds the import limits (10,000 staged rows): this list already has {existingCount} rows and this part adds {request.Rows.Count}. Nothing from this part was added.", 400);
        }
        var maxRowNumber = existingCount == 0 ? 0
            : await _db.ImportRows.Where(x => x.SessionId == session.Id).MaxAsync(x => x.RowNumber, ct);
        var rows = MaterializeImportRows(request.Rows, maxRowNumber, scope!.TenantId);
        var byName = await ImportMatchMapAsync(scope!.Store.StoreId, ct);
        foreach (var row in rows)
            _db.ImportRows.Add(BuildImportRow(session.Id, row, byName, partKey));
        StageAudit(scope!.Store.StoreId, "catalog.import_rows_appended", "import_session", session.Id,
            $"{rows.Count} rows appended; {existingCount + rows.Count} staged in total");
        if (await TrySaveAsync<CatalogImportSessionDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return CatalogResult<CatalogImportSessionDto>.Success(new CatalogImportSessionDto(
            session.Id, session.FileName, session.Status, session.TargetMenuId,
            existingCount + rows.Count, session.AppliedCount, session.CreatedAtUtc, session.ConfirmedAtUtc));
    }

    /// <summary>Name matching at staging time: a row whose product name
    /// already exists in the store is SUGGESTED UpdateMatched — visible to
    /// the merchant, never silently applied.</summary>
    private async Task<Dictionary<string, Guid>> ImportMatchMapAsync(Guid storeId, CancellationToken ct)
    {
        var existing = await _db.Products.AsNoTracking()
            .Where(x => x.StoreId == storeId)
            .Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        return existing.GroupBy(x => NormalizeMatchKey(x.Name))
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Builds one staged row entity in its storable shape — the one
    /// construction first-part staging and chunk append share.</summary>
    private static CatalogImportRow BuildImportRow(
        Guid sessionId, ParsedImportRow row, IReadOnlyDictionary<string, Guid> byName,
        string? appendPartKey = null)
    {
        // The tail is the last point every staged row passes before it is
        // written, whatever entry built it: a sheet name over the column
        // cap (120) is clamped for storage and flagged as the row's
        // error, so no present or future entry point can turn it into a
        // database failure on save.
        var sheetName = ClampToColumn(row.SheetName, 120)!;
        var error = row.Error ?? ValidateSheetName(row.SheetName);
        // The merchant-entered fields are written in their STORABLE shape
        // (ToStorableRowValues): ValidateImportRow has already flagged
        // anything unfaithful as the row's error — the stored row must
        // never carry a value its column cannot hold, or the session
        // save itself fails on PostgreSQL (22003 / 22001, CI #225).
        var storable = ToStorableRowValues(row.SectionName, row.ProductName,
            row.Description, row.Price);
        return new CatalogImportRow
        {
            Id = Guid.NewGuid(), SessionId = sessionId,
            SheetName = sheetName, RowNumber = row.RowNumber,
            SectionName = storable.SectionName, ProductName = storable.ProductName,
            Description = storable.Description,
            Price = storable.Price, PriceIsFormula = row.PriceIsFormula,
            VariantCandidatesJson = row.VariantCandidates.Count == 0 ? null
                : JsonSerializer.Serialize(row.VariantCandidates),
            // B-22: the richer fields persist in their storable shape —
            // strings clamped to their columns (the error is already
            // staged), the modifier spec as JSON like the candidates.
            ImageUrl = ClampToColumn(row.ImageUrl, 500),
            ModifierGroupsJson = row.ModifierGroups is null || row.ModifierGroups.Count == 0
                ? null : JsonSerializer.Serialize(row.ModifierGroups),
            PrepNotes = ClampToColumn(row.PrepNotes, 1000),
            // Only food-shaped rows (product/deal) carry a name match — the
            // UpdateMatched target. A discount/assignment/branch row NAMES
            // a food to act on; matching it here would invite the review
            // screen to offer "update the item with this name" for a row
            // that is not the item.
            MatchedProductId = row.EntityKind is CatalogImportEntityKind.Product
                    or CatalogImportEntityKind.Deal
                && row.ProductName.Length > 0
                && byName.TryGetValue(NormalizeMatchKey(row.ProductName), out var matched)
                ? matched : null,
            Error = error,
            EntityKind = Enum.IsDefined(row.EntityKind)
                ? row.EntityKind : CatalogImportEntityKind.Product,
            EntityPayloadJson = row.Entity is null
                ? null : JsonSerializer.Serialize(row.Entity),
            AppendPartKey = appendPartKey
        };
    }

    /// <summary>The staging tail both entry points share: name matching
    /// against the store's products, lazy retention pruning, the CTO-03
    /// staged-session cap and stage-key idempotency, session and row
    /// construction, audit, save — in ONE transaction under a per-store
    /// advisory lock (PostgreSQL; SQLite serializes writers itself), so
    /// two concurrent stagings cannot both pass the cap check or both
    /// stage the same keyed send.</summary>
    private async Task<CatalogResult<CatalogImportSessionDetailDto>> StageParsedRowsAsync(
        Scope scope, IReadOnlyList<ParsedImportRow> rows, string name, CancellationToken ct,
        string? stageKey = null)
    {
        var byName = await ImportMatchMapAsync(scope.Store.StoreId, ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await LockImportStoreAsync(scope.Store.StoreId, ct);

        // CTO-03 stage idempotency: this send already staged (a retried
        // first part after a lost response) — answer that session as it
        // stands instead of staging a second copy of the list. Checked
        // before the cap: a replay is not a new list and must not be
        // refused by the cap its own original counts toward.
        if (stageKey is not null)
        {
            var replay = await _db.ImportSessions.Include(x => x.Rows).AsNoTracking()
                .FirstOrDefaultAsync(x => x.StoreId == scope.Store.StoreId
                    && x.ClientStageKey == stageKey, ct);
            if (replay is not null)
            {
                await tx.RollbackAsync(ct);
                return CatalogResult<CatalogImportSessionDetailDto>.Success(
                    ToSessionDetailDto(replay));
            }
        }

        // Lazy retention: prune this tenant's abandoned staged sessions (no
        // confirm claim, older than the retention window) before staging a new
        // one, so abandoned uploads cannot accumulate unboundedly. Rows follow
        // by the cascade FK. Confirmed/Discarded sessions are history and stay.
        var pruneCutoff = UtcNow - ImportSessionRetention;
        await _db.ImportSessions
            .Where(x => x.Status == CatalogImportStatus.Staged
                && x.ConfirmationKey == null
                && x.CreatedAtUtc < pruneCutoff)
            .ExecuteDeleteAsync(ct);

        // CTO-03 session cap: bounded staged lists per store, refused in
        // plain words naming the way out. Counted after pruning, under
        // the store lock, so the count cannot race another staging.
        var stagedCount = await _db.ImportSessions.CountAsync(
            x => x.StoreId == scope.Store.StoreId
                && x.Status == CatalogImportStatus.Staged, ct);
        if (stagedCount >= MaxStagedSessionsPerStore)
        {
            await tx.RollbackAsync(ct);
            return Fail<CatalogImportSessionDetailDto>("catalog.import_too_many_sessions",
                $"You already have {stagedCount} import lists waiting to be checked. "
                + "Please finish one — add it to your menu or throw it away — "
                + "before sending another list. Nothing from this list was saved.", 409);
        }

        var session = new CatalogImportSession
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            FileName = name.Length <= 260 ? name : name[..260],
            Status = CatalogImportStatus.Staged,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId,
            ClientStageKey = stageKey
        };
        foreach (var row in rows)
            session.Rows.Add(BuildImportRow(session.Id, row, byName));
        _db.ImportSessions.Add(session);
        StageAudit(scope.Store.StoreId, "catalog.import_staged", "import_session", session.Id,
            $"{session.Rows.Count} rows from {name}");
        if (await TrySaveAsync<CatalogImportSessionDetailDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return conflict;
        }
        await tx.CommitAsync(ct);
        return CatalogResult<CatalogImportSessionDetailDto>.Success(ToSessionDetailDto(session));
    }

    /// <summary>Serializes import staging/confirming per store on
    /// PostgreSQL (the EnsureDefaultMenu advisory-lock discipline): the
    /// session-cap count, the stage-key check and confirm's fresh
    /// duplicate re-match all read state another import transaction may
    /// be changing, and the lock makes each read see the other's
    /// committed outcome. A no-op on other providers (SQLite tests
    /// serialize writers at the database level).</summary>
    private async Task LockImportStoreAsync(Guid storeId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"catalog:import:{storeId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    public async Task<CatalogResult<CatalogImportSessionDetailDto>> GetImportSessionAsync(
        Guid sessionId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportSessionDetailDto>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var session = await SessionRowAsync(scope!, sessionId, ct);
        if (session is null)
            return Fail<CatalogImportSessionDetailDto>("catalog.not_found", "Import session was not found.", 404);
        return CatalogResult<CatalogImportSessionDetailDto>.Success(ToSessionDetailDto(session));
    }

    public async Task<CatalogResult<CatalogImportRowDto>> UpdateImportRowAsync(
        Guid sessionId, Guid rowId, UpdateCatalogImportRowRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportRowDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogImportRowDto>("catalog.validation", "Row details are required.");
        // BE-19: an undefined Resolution enum value (a raw number the client
        // invented) is rejected, never stored to be misread at confirm.
        if (!Enum.IsDefined(request.Resolution))
            return Fail<CatalogImportRowDto>("catalog.validation",
                "The row resolution is not a known value.");
        var session = await SessionRowAsync(scope!, sessionId, ct);
        if (session is null)
            return Fail<CatalogImportRowDto>("catalog.not_found", "Import session was not found.", 404);
        if (session.Status != CatalogImportStatus.Staged)
            return Fail<CatalogImportRowDto>("catalog.import_not_staged",
                "Only a staged import can be edited; this session is already closed.", 409);
        if (session.ConfirmationKey is not null)
            // A confirm holds the claim (ERR-5): editing now would interleave
            // with the in-flight confirm transaction, which reads the rows as
            // they were when it claimed the session.
            return Fail<CatalogImportRowDto>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        var row = session.Rows.FirstOrDefault(x => x.Id == rowId);
        if (row is null)
            return Fail<CatalogImportRowDto>("catalog.not_found", "Import row was not found.", 404);
        // CTO-02: a row cannot change what it is in review — the kind was
        // decided by the sheet it came from. Delete and re-stage instead.
        if (request.EntityKind is { } requestedKind && requestedKind != row.EntityKind)
            return Fail<CatalogImportRowDto>("catalog.validation",
                "This row cannot be changed into a different kind of row. "
                + "Remove it and send the list again with the row on the right sheet.");

        var oldPrice = row.Price;
        var oldResolution = row.Resolution;
        var sectionName = CleanText(request.SectionName);
        var productName = CleanText(request.ProductName) ?? string.Empty;
        var description = CleanText(request.Description);
        if (request.Price != row.Price)
            // A merchant-entered price replaces the staged one: it is no longer
            // a formula's cached value, so the flag clears with it.
            row.PriceIsFormula = false;
        row.Resolution = request.Resolution;
        row.AcceptVariants = request.AcceptVariants;
        // The match follows the EDITED name: renaming the row re-resolves which
        // existing product (if any) an UpdateMatched would apply to. ONE
        // algorithm — the same normalized match staging used (ERR-8: the old
        // exact-name-first chain could silently re-point a row at a DIFFERENT
        // product than the one staging matched when case/whitespace variants
        // of a name coexisted in the store).
        row.MatchedProductId = row.EntityKind is CatalogImportEntityKind.Product
                or CatalogImportEntityKind.Deal && productName.Length > 0
            ? await MatchByNormalizedNameAsync(scope!.Store.StoreId, productName, ct)
            : null;
        // The merchant's edit re-validates the row: the error is recomputed
        // from the edited values, so fixing the row clears it. CTO-02: an
        // edit omitting Entity keeps the staged legs; supplying it
        // replaces them whole. Validation follows the row's kind.
        var imageUrl = CleanText(request.ImageUrl);
        var prepNotes = CleanText(request.PrepNotes);
        var entity = request.Entity is null
            ? ReadEntityPayload(row) : CleanEntityPayload(request.Entity);
        row.Error = row.EntityKind == CatalogImportEntityKind.Product
            ? ValidateImportRow(sectionName, productName, description, request.Price, ReadCandidates(row),
                imageUrl, prepNotes, request.ModifierGroups, scope!.TenantId)
            : ValidateEntityRow(row.EntityKind, sectionName, productName, description, request.Price,
                imageUrl, prepNotes, request.ModifierGroups, entity, scope!.TenantId);
        // Media lifecycle: an own-media picture in a row must be a real
        // stored public picture (existence + purpose) — shape alone
        // would let a payment proof or a deleted file become a food
        // photo at confirm. Unchanged picture of the matched food is
        // grandfathered (legacy file predating purpose sidecars).
        if (row.Error is null && imageUrl is not null
            && imageUrl.StartsWith("/media/files/", StringComparison.Ordinal)
            && !await IsStoredPublicPictureAsync(imageUrl, scope!.TenantId, ct))
        {
            var matchedImage = row.MatchedProductId is { } matchedId
                ? await _db.Products.AsNoTracking()
                    .Where(x => x.Id == matchedId && x.TenantId == scope.TenantId)
                    .Select(x => x.ImageUrl).FirstOrDefaultAsync(ct)
                : null;
            if (matchedImage != imageUrl)
                row.Error = "That picture is not in your saved photos. Please upload it or choose it from your saved photos.";
        }
        row.EntityPayloadJson = entity is null ? null : JsonSerializer.Serialize(entity);
        // What is WRITTEN is the storable shape of the edited values — the
        // same storage-faithfulness rule the staging tail applies
        // (ToStorableRowValues): an unfaithful price persists as null under
        // its error and over-length strings persist clamped, so this save
        // can never fail on a value the columns cannot hold (CI #225).
        var storable = ToStorableRowValues(sectionName, productName, description, request.Price);
        row.SectionName = storable.SectionName;
        row.ProductName = storable.ProductName;
        row.Description = storable.Description;
        row.Price = storable.Price;
        // B-22: the richer fields follow the same full-replace + clamp rule.
        row.ImageUrl = ClampToColumn(imageUrl, 500);
        row.ModifierGroupsJson = request.ModifierGroups is null || request.ModifierGroups.Count == 0
            ? null : JsonSerializer.Serialize(request.ModifierGroups);
        row.PrepNotes = ClampToColumn(prepNotes, 1000);
        // SEC-07: row edits are audited, with the price/resolution movement.
        StageAudit(scope!.Store.StoreId, "catalog.import_row_updated", "import_row", row.Id,
            $"price {FormatNullableMoney(oldPrice)} -> {FormatNullableMoney(row.Price)}; "
            + $"resolution {oldResolution} -> {row.Resolution}");
        // BE-10: the edit commits only while the session is still Staged and
        // unclaimed. The conditional update takes the session row lock for
        // the transaction, so a confirm claiming concurrently either blocks
        // until this edit commits (and then re-reads the edited rows) or
        // wins first and this edit matches nothing and refuses — an edit can
        // never commit against an in-flight confirm.
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var stillStaged = await _db.ImportSessions
            .Where(x => x.Id == session.Id && x.StoreId == scope.Store.StoreId
                && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.FileName, session.FileName), ct);
        if (stillStaged != 1)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportRowDto>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        }
        if (await TrySaveAsync<CatalogImportRowDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return CatalogResult<CatalogImportRowDto>.Success(ToRowDto(row));
    }

    // ---------------------------------------------------------------------------
    // Confirm / discard
    // ---------------------------------------------------------------------------

    /// <summary>Sentinel: the confirm's atomic claim matched nothing — another
    /// confirm owns (or owned) the session. The transaction rolls back and the
    /// caller answers from the session's committed state.</summary>
    private sealed class ImportClaimLostException : Exception { }

    /// <summary>Sentinel: a row failed mid-apply. The transaction rolls back so
    /// NOTHING is applied and the session stays Staged for a retry.</summary>
    private sealed class ImportApplyFailedException : Exception { }

    /// <summary>CTO-02: entity rows naming things this store does not have
    /// (a deal component, an assignment's group, a branch…) — collected
    /// BEFORE anything is applied inside the confirm transaction, so the
    /// refusal names every problem row in plain words and applies
    /// nothing, instead of a generic mid-apply failure.</summary>
    private sealed class ImportRowsInvalidException(IReadOnlyList<string> problems)
        : Exception
    {
        public IReadOnlyList<string> Problems { get; } = problems;
    }

    /// <summary>CTO-03: an explicit AddNew row whose food appeared after
    /// staging (another list confirmed first) — confirming would silently
    /// duplicate it. The confirm refuses; the merchant re-checks the list
    /// (the row now shows its match) and chooses update or skip.</summary>
    private sealed class ImportDuplicateConflictException(IReadOnlyList<string> names)
        : Exception
    {
        public IReadOnlyList<string> Names { get; } = names;
    }

    /// <summary>Confirm application order by kind (CTO-02): categories
    /// first, then the foods that sit in them, groups, assignments onto
    /// those foods, deals built from them, discounts on them, and branch
    /// overrides on their placements. Sheet/row order holds within a kind.</summary>
    private static int EntityApplyRank(CatalogImportEntityKind kind) => kind switch
    {
        CatalogImportEntityKind.Category => 0,
        CatalogImportEntityKind.Product => 1,
        CatalogImportEntityKind.AddOnGroup => 2,
        CatalogImportEntityKind.AddOnAssignment => 3,
        CatalogImportEntityKind.Deal => 4,
        CatalogImportEntityKind.Discount => 5,
        CatalogImportEntityKind.BranchOverride => 6,
        _ => 1
    };

    public async Task<CatalogResult<CatalogImportConfirmResultDto>> ConfirmImportAsync(
        Guid sessionId, ConfirmCatalogImportRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogImportConfirmResultDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var session = await SessionRowAsync(scope!, sessionId, ct);
        if (session is null)
            return Fail<CatalogImportConfirmResultDto>("catalog.not_found", "Import session was not found.", 404);
        if (session.Status == CatalogImportStatus.Confirmed)
            // Idempotent confirm: the recorded outcome, nothing re-applied.
            return CatalogResult<CatalogImportConfirmResultDto>.Success(
                new CatalogImportConfirmResultDto(session.Id, session.AppliedCount, session.SkippedCount, 0));
        if (session.Status == CatalogImportStatus.Discarded)
            return Fail<CatalogImportConfirmResultDto>("catalog.import_not_staged",
                "This import was discarded and cannot be confirmed.", 409);

        // The rows this confirm would apply, in application order. A row the
        // merchant resolved Skip never applies — a staged error on it is moot.
        // Every OTHER row carrying a staged error blocks the confirm up front:
        // confirm is all-or-nothing (below), so a row already known to be
        // unapplyable is answered before anything is written, not discovered
        // halfway through.
        // MVP-11: review order wins when sent; otherwise file order.
        var reviewRank = request?.OrderedRowIds is { Count: > 0 } ordered
            ? ordered.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i)
            : null;
        var rows = session.Rows
            .OrderBy(x => EntityApplyRank(x.EntityKind))
            .ThenBy(x => reviewRank is not null && reviewRank.TryGetValue(x.Id, out var rank)
                ? rank
                : int.MaxValue)
            .ThenBy(x => x.RowNumber).ToArray();
        if (rows.Any(row => !Enum.IsDefined(row.Resolution)))
            return Fail<CatalogImportConfirmResultDto>("catalog.validation",
                "A staged row carries an unknown resolution; edit it before confirming.", 422);
        var blocked = rows.Count(row => row.Error is not null
            && EffectiveResolution(row) != CatalogImportRowResolution.Skip);
        if (blocked > 0)
            return Fail<CatalogImportConfirmResultDto>("catalog.import_rows_invalid",
                $"{blocked} staged row{(blocked == 1 ? " has" : "s have")} errors; fix or skip "
                + "them before confirming — nothing was imported and the session is still staged.", 422);

        // Media lifecycle: confirm is a product write, so every
        // own-media picture it would apply must still be a stored
        // public picture at confirm time (it may have been deleted
        // after staging, or never have existed / be a payment proof).
        // A row keeping its matched food's current picture is
        // grandfathered. Refuse whole, before anything is written.
        var mediaRows = rows.Where(row =>
            EffectiveResolution(row) != CatalogImportRowResolution.Skip
            && row.ImageUrl is not null
            && row.ImageUrl.StartsWith("/media/files/", StringComparison.Ordinal)).ToArray();
        if (mediaRows.Length > 0)
        {
            var matchedIds = mediaRows.Where(r => r.MatchedProductId is not null)
                .Select(r => r.MatchedProductId!.Value).Distinct().ToArray();
            var matchedImages = matchedIds.Length == 0
                ? new Dictionary<Guid, string?>()
                : await _db.Products.AsNoTracking()
                    .Where(x => matchedIds.Contains(x.Id) && x.TenantId == scope!.TenantId)
                    .Select(x => new { x.Id, x.ImageUrl })
                    .ToDictionaryAsync(x => x.Id, x => x.ImageUrl, ct);
            var badMedia = new List<string>();
            foreach (var row in mediaRows)
            {
                if (row.MatchedProductId is { } matchedId
                    && matchedImages.GetValueOrDefault(matchedId) == row.ImageUrl) continue;
                if (!await IsStoredPublicPictureAsync(row.ImageUrl, scope!.TenantId, ct))
                    badMedia.Add($"Row {row.RowNumber} '{row.ProductName}'");
            }
            if (badMedia.Count > 0)
                return Fail<CatalogImportConfirmResultDto>("catalog.import_rows_invalid",
                    $"The picture is not in your saved photos for: {string.Join(", ", badMedia)}. "
                    + "Fix or skip those rows before confirming — nothing was imported and the session is still staged.", 422);
        }

        // CTO-03 concurrent-session guard, pre-transaction leg: a food row
        // the merchant explicitly set to "add as new" when NO food with
        // that name existed, whose name has since appeared (another list
        // confirmed first, or the food was created by hand), would now
        // silently duplicate it. Refuse before anything is written and
        // stamp the fresh match onto those rows, so the review list shows
        // the match and the merchant can choose update or skip. An
        // Undecided row needs no refusal — confirm re-matches it and
        // updates (inside the transaction below); an AddNew row that
        // ALREADY matched at staging was the merchant's visible choice
        // and is honoured.
        var freshMatches = await ImportMatchMapAsync(scope!.Store.StoreId, ct);
        var duplicateConflicts = rows.Where(row =>
                row.EntityKind is CatalogImportEntityKind.Product or CatalogImportEntityKind.Deal
                && row.Resolution == CatalogImportRowResolution.AddNew
                && row.MatchedProductId is null
                && freshMatches.ContainsKey(NormalizeMatchKey(row.ProductName)))
            .ToArray();
        if (duplicateConflicts.Length > 0)
        {
            foreach (var row in duplicateConflicts)
            {
                var tracked = await _db.ImportRows.FirstAsync(x => x.Id == row.Id, ct);
                tracked.MatchedProductId = freshMatches[NormalizeMatchKey(row.ProductName)];
            }
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportConfirmResultDto>("catalog.import_duplicate_conflict",
                DuplicateConflictMessage(duplicateConflicts.Select(r => r.ProductName).ToArray()), 409);
        }

        // Target menu: the named one, or the lazily ensured default. Draft only —
        // imports NEVER publish. Resolved BEFORE the confirm transaction:
        // EnsureDefaultMenuAsync runs its own strategy transaction (the two
        // must not nest), and a default menu created by a confirm that later
        // rolls back is harmless — it is the same infrastructure any first
        // Catalog call would create.
        CatalogMenu target;
        if (request?.TargetMenuId is { } targetId)
        {
            var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogImportConfirmResultDto>(scope!, targetId, ct);
            if (menuFailure is not null) return menuFailure;
            target = menu!;
        }
        else
        {
            target = await EnsureDefaultMenuAsync(scope!, ct);
            if (target.Status == CatalogMenuStatus.Archived)
                return Fail<CatalogImportConfirmResultDto>("catalog.menu_archived",
                    "The default menu is archived and cannot receive an import.", 409);
        }

        // THE CONFIRM TRANSACTION (D-078/F-2 + F-3 — design §8's "confirm
        // applies in one transaction", and exactly-once enforced): claim, apply
        // and close-out commit or roll back TOGETHER.
        //  - The CLAIM is a conditional update inside the transaction: it
        //    matches only a Staged session carrying no ConfirmationKey, so two
        //    concurrent confirms cannot both hold it — the second blocks on
        //    the row until the first transaction ends, then re-evaluates
        //    against the committed state and matches nothing.
        //  - Every nested service save joins this transaction (same context),
        //    so a row failing mid-apply aborts the whole confirm: nothing is
        //    applied, the claim rolls back with it, and the session is Staged
        //    and retryable — never half-applied, never closed over a failure.
        var claimKey = Guid.NewGuid();
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                // L-3: counters/details live INSIDE the execution-strategy
                // delegate and reset on every attempt — a transient-failure
                // retry re-runs the whole apply, and counts/details captured
                // outside would double-count the rolled-back attempt.
                var applied = 0; var skipped = 0;
                // BE-09: every skip/non-application inside an applied row,
                // in plain words, returned on the result instead of vanishing.
                var details = new List<string>();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                // CTO-03: serialize confirms per store BEFORE the claim —
                // the same lock order staging takes (advisory first), so a
                // staging prune and a confirm claim can never deadlock.
                // A second list confirming concurrently waits here, then
                // re-matches against the first list's committed foods
                // below instead of duplicating them.
                await LockImportStoreAsync(scope!.Store.StoreId, ct);
                var claimed = await _db.ImportSessions
                    .Where(x => x.Id == session.Id && x.StoreId == scope!.Store.StoreId
                        && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmationKey, claimKey), ct);
                if (claimed != 1) throw new ImportClaimLostException();

                // BE-10: re-read the rows AFTER the claim, inside the
                // transaction — a row edit that committed just before the
                // claim is what this confirm applies, never the stale copy
                // loaded before it. A fresh error row aborts the confirm.
                var freshRows = (await _db.ImportRows.AsNoTracking()
                    .Where(x => x.SessionId == session.Id)
                    .ToListAsync(ct))
                    .OrderBy(x => EntityApplyRank(x.EntityKind))
                    .ThenBy(x => x.SheetName, StringComparer.Ordinal)
                    .ThenBy(x => x.RowNumber)
                    .ToList();
                if (freshRows.Any(row => !Enum.IsDefined(row.Resolution)
                        || (row.Error is not null
                            && EffectiveResolution(row) != CatalogImportRowResolution.Skip)))
                    throw new ImportApplyFailedException();

                // CTO-03 fresh re-match: staging matched names as they were
                // THEN. A food/deal row still unmatched whose name exists
                // NOW (another list confirmed first) must not duplicate
                // it: Undecided ("decide for me") becomes an update of
                // that food, reported in details; explicit AddNew refuses
                // the whole confirm (the pre-transaction leg above stamps
                // the match for review on the next attempt).
                var confirmMatches = await ImportMatchMapAsync(scope!.Store.StoreId, ct);
                var lateConflicts = new List<string>();
                foreach (var row in freshRows)
                {
                    if (row.EntityKind is not (CatalogImportEntityKind.Product
                            or CatalogImportEntityKind.Deal)
                        || row.MatchedProductId is not null
                        || row.Resolution == CatalogImportRowResolution.Skip
                        || row.Resolution == CatalogImportRowResolution.UpdateMatched
                        || !confirmMatches.TryGetValue(
                            NormalizeMatchKey(row.ProductName), out var lateMatch))
                        continue;
                    if (row.Resolution == CatalogImportRowResolution.AddNew)
                        lateConflicts.Add(row.ProductName);
                    else
                    {
                        row.MatchedProductId = lateMatch;
                        details.Add($"Row {row.RowNumber} '{row.ProductName}': a food with this name was added after this list was sent, so this row updated that food instead of adding a second one.");
                    }
                }
                if (lateConflicts.Count > 0)
                    throw new ImportDuplicateConflictException(lateConflicts);

                // CTO-02: every entity reference resolves before anything
                // is applied — problems refuse the confirm whole, named.
                var problems = await ValidateEntityReferencesAsync(
                    scope!, target, freshRows, confirmMatches, ct);
                if (problems.Count > 0)
                    throw new ImportRowsInvalidException(problems);

                var sectionCache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
                // Products created by THIS confirm, by normalized name: a second
                // row in the same file naming the same new product applies as an
                // update of the product the first row just created — never as a
                // duplicate product.
                var createdByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in freshRows)
                {
                    var resolution = EffectiveResolution(row);
                    if (resolution == CatalogImportRowResolution.Skip) { skipped++; continue; }
                    bool ok;
                    if (row.EntityKind == CatalogImportEntityKind.Product)
                    {
                        if (resolution == CatalogImportRowResolution.AddNew
                            && createdByName.TryGetValue(NormalizeMatchKey(row.ProductName), out var createdId))
                        {
                            row.MatchedProductId = createdId;
                            resolution = CatalogImportRowResolution.UpdateMatched;
                        }
                        ok = resolution == CatalogImportRowResolution.UpdateMatched
                            ? await ApplyUpdateMatchedAsync(scope!, target, row, sectionCache, details, ct)
                            : await ApplyAddNewAsync(scope!, target, row, sectionCache, createdByName, details, ct);
                    }
                    else
                    {
                        ok = await ApplyEntityRowAsync(scope!, target, row, resolution,
                            sectionCache, createdByName, details, ct);
                    }
                    if (!ok) throw new ImportApplyFailedException();
                    applied++;
                }

                // Close-out, inside the same transaction: the session flips to
                // Confirmed with its outcome, under the claim that owns it.
                // Re-resolved through the context (the M-2 discipline), so the
                // Confirmed mark can never become a silent no-op save.
                var toClose = await _db.ImportSessions.SingleAsync(x => x.Id == session.Id, ct);
                toClose.Status = CatalogImportStatus.Confirmed;
                toClose.ConfirmedAtUtc = UtcNow;
                toClose.AppliedCount = applied;
                toClose.SkippedCount = skipped;
                toClose.TargetMenuId = target.Id;
                toClose.ConfirmationKey = claimKey;
                StageAudit(scope!.Store.StoreId, "catalog.import_confirmed", "import_session", session.Id,
                    $"applied {applied}, skipped {skipped}"
                    + (details.Count > 0 ? $", {details.Count} detail(s) not applied" : string.Empty));
                if (applied > 0)
                    await StageActivityAsync(scope!, "menu",
                        $"{applied} menu changes imported",
                        skipped > 0 ? $"{skipped} rows skipped" : "Import confirmed",
                        null, null, isLive: false, risk: applied >= LargeBulkRiskCount,
                        branchId: null, branchName: null,
                        targetKind: "menu", targetQuery: null, ct, batchCount: applied);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return CatalogResult<CatalogImportConfirmResultDto>.Success(
                    new CatalogImportConfirmResultDto(session.Id, applied, skipped, 0,
                        details.Count > 0 ? details.ToArray() : null));
            });
        }
        catch (ImportClaimLostException)
        {
            // Another confirm owns (or owned) this session. Answer from the
            // committed state, freshly read: confirmed → its recorded outcome
            // (the idempotent answer); discarded → the closed-session answer;
            // still staged under a live claim → the in-progress answer. Never
            // a second application.
            _db.ChangeTracker.Clear();
            var current = await _db.ImportSessions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == session.Id, ct);
            if (current?.Status == CatalogImportStatus.Confirmed)
                return CatalogResult<CatalogImportConfirmResultDto>.Success(
                    new CatalogImportConfirmResultDto(session.Id, current.AppliedCount, current.SkippedCount, 0));
            if (current?.Status == CatalogImportStatus.Discarded)
                return Fail<CatalogImportConfirmResultDto>("catalog.import_not_staged",
                    "This import was discarded and cannot be confirmed.", 409);
            return Fail<CatalogImportConfirmResultDto>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        }
        catch (ImportDuplicateConflictException ex)
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportConfirmResultDto>("catalog.import_duplicate_conflict",
                DuplicateConflictMessage(ex.Names), 409);
        }
        catch (ImportRowsInvalidException ex)
        {
            _db.ChangeTracker.Clear();
            var shown = string.Join(" ", ex.Problems.Take(5));
            var more = ex.Problems.Count > 5
                ? $" And {ex.Problems.Count - 5} more problem(s) like these." : string.Empty;
            return Fail<CatalogImportConfirmResultDto>("catalog.import_rows_invalid",
                $"Nothing was imported — please fix these rows and confirm again. {shown}{more}", 422);
        }
        catch (ImportApplyFailedException)
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportConfirmResultDto>("catalog.import_confirm_failed",
                "A row could not be applied, so the import was rolled back: nothing was "
                + "imported and the session is still staged — fix the problem and confirm again.", 409);
        }
        catch (DbUpdateException)
        {
            // A database failure inside the confirm transaction: the strategy
            // has already rolled everything back — the same retryable answer.
            _db.ChangeTracker.Clear();
            return Fail<CatalogImportConfirmResultDto>("catalog.import_confirm_failed",
                "The import could not be applied and was rolled back: nothing was "
                + "imported and the session is still staged — confirm again to retry.", 409);
        }
    }

    /// <summary>The resolution a row applies under: the merchant's explicit
    /// choice, or the staged suggestion for an undecided row (a name match
    /// updates the matched product; anything else is a new product).</summary>
    private static CatalogImportRowResolution EffectiveResolution(CatalogImportRow row)
        => row.Resolution == CatalogImportRowResolution.Undecided
            ? (row.MatchedProductId is not null
                ? CatalogImportRowResolution.UpdateMatched
                : CatalogImportRowResolution.AddNew)
            : row.Resolution;

    private async Task<bool> ApplyAddNewAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, Dictionary<string, Guid> createdByName,
        List<string> details, CancellationToken ct)
    {
        // B-22: the row's image URL and prep notes land on the new product
        // through the same create path every product takes. CTO-02: a
        // product row may also carry discount legs in its entity payload
        // (the export's discount columns) — they land on the new food.
        var payload = ReadEntityPayload(row);
        // F-01: the group resolves (created on first use) BEFORE the
        // product, and rides the create — the food is categorised in the
        // same save that creates it, never created-then-placed. A row
        // naming no group (staging already flags it) fails here.
        var sectionId = await ResolveImportSectionIdAsync(scope, target, row, sectionCache, ct);
        if (sectionId is null) return false;
        var created = await CreateProductCoreAsync(scope, new CreateCatalogProductRequest(
            row.ProductName, row.Description, row.ImageUrl, row.Price,
            PrepNotes: row.PrepNotes,
            DiscountEnabled: payload?.DiscountEnabled ?? false,
            DiscountType: payload?.DiscountType,
            DiscountValue: payload?.DiscountValue,
            SectionId: sectionId), ct);
        if (!created.IsSuccess) return false;
        var product = created.Value!;
        createdByName[NormalizeMatchKey(row.ProductName)] = product.Id;
        await ApplyVariantsAsync(scope, product.Id, row, details, ct);
        await ApplyModifierGroupsAsync(scope, product.Id, row, details, ct);
        return await PlaceOnMenuAsync(scope, target, product.Id, row, sectionCache,
            updatePlacementPrice: false, ct);
    }

    private async Task<bool> ApplyUpdateMatchedAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, List<string> details, CancellationToken ct)
    {
        if (row.MatchedProductId is not { } productId) return false;
        var current = await ProductRowAsync(scope, productId, ct);
        if (current is null) return false;
        // B-22: a matched update takes the row's image URL / prep notes when
        // the row carries them, and keeps the product's own when it does not
        // (the same ?? discipline as the name/description/price legs above).
        var updated = await UpdateProductCoreAsync(scope, productId, new UpdateCatalogProductRequest(
            row.ProductName,
            row.Description ?? current.Description,
            row.ImageUrl ?? current.ImageUrl,
            row.Price ?? current.BasePrice, current.Currency,
            row.PrepNotes ?? current.PrepNotes,
            // CTO-02: discount legs in the row's entity payload (the
            // export's discount columns) replace the product's discount;
            // a row carrying none keeps the product's own, never wiped.
            DiscountEnabled: ReadEntityPayload(row)?.DiscountEnabled
                ?? current.DiscountEnabled,
            DiscountType: ReadEntityPayload(row)?.DiscountEnabled is null
                ? current.DiscountType : ReadEntityPayload(row)?.DiscountType,
            DiscountValue: ReadEntityPayload(row)?.DiscountEnabled is null
                ? current.DiscountValue : ReadEntityPayload(row)?.DiscountValue,
            // Import carries no deal columns either: a matched deal keeps
            // its composition through the full replace, never silently
            // converted back to a regular food.
            IsDeal: current.IsDeal,
            DealComponents: current.IsDeal
                ? (await DealComponentDtosAsync(new[] { productId }, ct))
                    .GetValueOrDefault(productId)?
                    .Select(c => new CatalogDealComponentRequest(c.ComponentProductId, c.Quantity))
                    .ToArray()
                : null), ct);
        if (!updated.IsSuccess) return false;
        if (current.IsDeal)
        {
            // A deal has no sizes/add-on groups: imported variant/group
            // specs for a matched deal are skipped and reported, never
            // written onto the deal.
            if (ReadCandidates(row).Count > 0 || ReadModifierGroups(row).Count > 0)
                details.Add($"Row {row.RowNumber} '{row.ProductName}': this food is a deal, so its imported sizes/add-on groups were skipped — deals have none.");
        }
        else
        {
            await ApplyVariantsAsync(scope, productId, row, details, ct);
            await ApplyModifierGroupsAsync(scope, productId, row, details, ct);
        }
        return await PlaceOnMenuAsync(scope, target, productId, row, sectionCache,
            updatePlacementPrice: true, ct);
    }

    // ---------------------------------------------------------------------------
    // Universal importer entity rows (CTO-02)
    // ---------------------------------------------------------------------------

    private static string DuplicateConflictMessage(IReadOnlyList<string> names)
    {
        var shown = string.Join(", ", names.Take(5).Select(n => $"'{n}'"));
        var more = names.Count > 5 ? $" and {names.Count - 5} more" : string.Empty;
        return $"Nothing was imported. {shown}{more} already exist(s) on your menu now — "
            + "they were added after this list was sent, so adding them again would make duplicates. "
            + "Check the list again: those rows now show the food they match. "
            + "Choose “Update the item with this name” or “Skip this row” for them, then add the list again.";
    }

    /// <summary>Names of foods this confirm will create or update (product
    /// and deal rows not skipped) — the set entity references may resolve
    /// against in addition to foods already in the store.</summary>
    private static HashSet<string> ImportedFoodNames(IReadOnlyList<CatalogImportRow> rows)
        => rows.Where(r => r.EntityKind is CatalogImportEntityKind.Product
                or CatalogImportEntityKind.Deal
                && EffectiveResolution(r) != CatalogImportRowResolution.Skip)
            .Select(r => NormalizeMatchKey(r.ProductName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CTO-02 reference pre-check, inside the confirm transaction before
    /// anything is applied: every name an entity row references — a deal's
    /// components, an assignment's group and food, a discount's food, a
    /// branch override's branch/food/placement — must resolve in THIS
    /// store or in this file. Problems are collected whole (never
    /// fail-fast on the first) so one refusal names every row to fix.
    /// </summary>
    private async Task<List<string>> ValidateEntityReferencesAsync(
        Scope scope, CatalogMenu target, IReadOnlyList<CatalogImportRow> rows,
        IReadOnlyDictionary<string, Guid> existingByName, CancellationToken ct)
    {
        var problems = new List<string>();
        var entityRows = rows.Where(r => r.EntityKind != CatalogImportEntityKind.Product
            && EffectiveResolution(r) != CatalogImportRowResolution.Skip).ToArray();
        if (entityRows.Length == 0) return problems;

        var importedFoods = ImportedFoodNames(rows);
        bool FoodResolves(string name)
            => existingByName.ContainsKey(NormalizeMatchKey(name))
               || importedFoods.Contains(NormalizeMatchKey(name));

        var existingProducts = await _db.Products.AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId)
            .Select(x => new { x.Id, x.Name, x.IsDeal }).ToListAsync(ct);
        var dealNames = existingProducts.Where(p => p.IsDeal)
            .Select(p => NormalizeMatchKey(p.Name))
            .Concat(rows.Where(r => r.EntityKind == CatalogImportEntityKind.Deal
                    && EffectiveResolution(r) != CatalogImportRowResolution.Skip)
                .Select(r => NormalizeMatchKey(r.ProductName)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var groupNames = (await _db.ModifierGroups.AsNoTracking()
                .Where(x => x.StoreId == scope.Store.StoreId)
                .Select(x => x.Name).ToListAsync(ct))
            .Select(NormalizeMatchKey)
            .Concat(rows.Where(r => r.EntityKind == CatalogImportEntityKind.AddOnGroup
                    && EffectiveResolution(r) != CatalogImportRowResolution.Skip)
                .Select(r => NormalizeMatchKey(r.ProductName)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var branches = _branches is null
            ? Array.Empty<CoreKit.Store.Contracts.StoreBranchSummary>()
            : (await _branches.ListBranchesAsync(scope.TenantId, ct))
                .Where(b => b.StoreId == scope.Store.StoreId).ToArray();

        // Placements on the target menu now, plus foods this file places.
        var placedProductIds = (await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == target.Id).Select(x => x.ProductId).ToListAsync(ct))
            .ToHashSet();
        var placedNames = existingProducts.Where(p => placedProductIds.Contains(p.Id))
            .Select(p => NormalizeMatchKey(p.Name))
            .Concat(importedFoods)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var row in entityRows)
        {
            var payload = ReadEntityPayload(row);
            switch (row.EntityKind)
            {
                case CatalogImportEntityKind.Deal:
                    foreach (var component in payload?.Components
                                 ?? Array.Empty<CatalogImportDealComponentSpecDto>())
                    {
                        var componentName = CleanText(component.ProductName) ?? string.Empty;
                        if (!FoodResolves(componentName))
                            problems.Add($"Row {row.RowNumber} '{row.ProductName}': the deal includes '{componentName}', but no food with that name is on your menu or in this file.");
                        else if (dealNames.Contains(NormalizeMatchKey(componentName)))
                            problems.Add($"Row {row.RowNumber} '{row.ProductName}': '{componentName}' is itself a deal, and a deal cannot contain another deal.");
                    }
                    break;
                case CatalogImportEntityKind.AddOnAssignment:
                    if (!groupNames.Contains(NormalizeMatchKey(payload?.GroupName ?? string.Empty)))
                        problems.Add($"Row {row.RowNumber}: extras group '{payload?.GroupName}' was not found — it is not set up in your shop or on the extras sheet of this file.");
                    if (!FoodResolves(row.ProductName))
                        problems.Add($"Row {row.RowNumber}: no food named '{row.ProductName}' is on your menu or in this file, so the extras cannot be added to it.");
                    else if (dealNames.Contains(NormalizeMatchKey(row.ProductName)))
                        problems.Add($"Row {row.RowNumber}: '{row.ProductName}' is a deal, and deals do not take extras groups.");
                    break;
                case CatalogImportEntityKind.Discount:
                    if (!FoodResolves(row.ProductName))
                        problems.Add($"Row {row.RowNumber}: no food named '{row.ProductName}' is on your menu or in this file, so its discount cannot be set.");
                    break;
                case CatalogImportEntityKind.BranchOverride:
                {
                    var branch = ResolveImportBranch(branches, payload);
                    if (branch is null)
                        problems.Add($"Row {row.RowNumber} '{row.ProductName}': branch '{payload?.BranchName ?? payload?.BranchCode}' was not found in your shop. Write the branch name or code exactly as it is in branch settings.");
                    else if (_branchGuard is not null && !IsSystemCall
                             && !await _branchGuard.HasPermissionForBranchAsync(
                                 branch.BranchId, CatalogPermissionNames.Manage, fresh: true, ct))
                        problems.Add($"Row {row.RowNumber} '{row.ProductName}': you do not manage branch '{branch.Name}', so its price cannot be changed from this list.");
                    if (!FoodResolves(row.ProductName))
                        problems.Add($"Row {row.RowNumber}: no food named '{row.ProductName}' is on your menu or in this file, so its branch price cannot be set.");
                    else if (!placedNames.Contains(NormalizeMatchKey(row.ProductName)))
                        problems.Add($"Row {row.RowNumber} '{row.ProductName}': this food is not on the chosen menu, so a branch price has nothing to attach to. Add the food to the menu first, or include it in this file.");
                    else if (row.Price is not null)
                    {
                        // Mirror SetBranchOverrideAsync: a sized food has no
                        // single branch price leg.
                        var productId = existingByName.GetValueOrDefault(
                            NormalizeMatchKey(row.ProductName));
                        if (productId != Guid.Empty
                            && await _db.ProductVariants.AnyAsync(
                                x => x.ProductId == productId && x.IsActive, ct))
                            problems.Add($"Row {row.RowNumber} '{row.ProductName}': this food has sizes, and each size keeps its own price at every branch — a branch price cannot be set for it. You can still set whether the branch sells it (leave the price empty).");
                    }
                    break;
                }
            }
        }
        return problems;
    }

    private static CoreKit.Store.Contracts.StoreBranchSummary? ResolveImportBranch(
        IReadOnlyList<CoreKit.Store.Contracts.StoreBranchSummary> branches,
        CatalogImportEntityPayloadDto? payload)
    {
        if (payload is null) return null;
        var code = CleanText(payload.BranchCode);
        if (code is not null)
        {
            var byCode = branches.FirstOrDefault(b =>
                string.Equals(b.Code, code, StringComparison.OrdinalIgnoreCase));
            if (byCode is not null) return byCode;
        }
        var name = CleanText(payload.BranchName);
        return name is null ? null : branches.FirstOrDefault(b =>
            string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Applies one non-product entity row (CTO-02) inside the
    /// confirm transaction. False aborts the whole confirm (atomicity is
    /// unchanged); reference problems were already refused whole by
    /// <see cref="ValidateEntityReferencesAsync"/>, so a false here is a
    /// core-operation refusal, never an unresolved name.</summary>
    private async Task<bool> ApplyEntityRowAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        CatalogImportRowResolution resolution,
        Dictionary<string, Guid?> sectionCache, Dictionary<string, Guid> createdByName,
        List<string> details, CancellationToken ct)
    {
        var payload = ReadEntityPayload(row);
        return row.EntityKind switch
        {
            CatalogImportEntityKind.Category =>
                await ApplyCategoryRowAsync(scope, target, row, payload, sectionCache, details, ct),
            CatalogImportEntityKind.AddOnGroup =>
                await ApplyAddOnGroupRowAsync(scope, row, details, ct),
            CatalogImportEntityKind.AddOnAssignment =>
                await ApplyAssignmentRowAsync(scope, row, payload, createdByName, details, ct),
            CatalogImportEntityKind.Deal =>
                await ApplyDealRowAsync(scope, target, row, resolution, payload,
                    sectionCache, createdByName, details, ct),
            CatalogImportEntityKind.Discount =>
                await ApplyDiscountRowAsync(scope, row, payload, createdByName, details, ct),
            CatalogImportEntityKind.BranchOverride =>
                await ApplyBranchOverrideRowAsync(scope, target, row, payload, createdByName, details, ct),
            _ => false
        };
    }

    /// <summary>Resolves a food by name at apply time: created earlier in
    /// this confirm first, then the store's products (fresh query, so rows
    /// applied above are visible inside the transaction).</summary>
    private async Task<Guid?> ResolveImportFoodIdAsync(
        Scope scope, string productName, Dictionary<string, Guid> createdByName,
        CancellationToken ct)
    {
        if (createdByName.TryGetValue(NormalizeMatchKey(productName), out var createdId))
            return createdId;
        return await MatchByNormalizedNameAsync(scope.Store.StoreId, productName, ct);
    }

    private async Task<bool> ApplyCategoryRowAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        CatalogImportEntityPayloadDto? payload,
        Dictionary<string, Guid?> sectionCache, List<string> details, CancellationToken ct)
    {
        var name = CleanText(row.SectionName) ?? CleanText(row.ProductName);
        if (name is null) return false;
        var sections = await _db.MenuSections
            .Where(x => x.MenuId == target.Id).ToListAsync(ct);
        var existing = sections.FirstOrDefault(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var created = await CreateSectionCoreAsync(scope, target.Id,
                new CreateCatalogMenuSectionRequest(name, payload?.DisplayOrder ?? 0), ct);
            if (!created.IsSuccess) return false;
            sectionCache[name] = created.Value!.Id;
            if (payload?.IsActive == false)
            {
                var createdRow = await _db.MenuSections.FirstAsync(
                    x => x.Id == created.Value.Id, ct);
                createdRow.IsActive = false;
                Touch(createdRow);
                TouchMenu(target);
                await _db.SaveChangesAsync(ct);
                details.Add($"Row {row.RowNumber}: group '{name}' was added turned off — foods in it will not show until you turn it on.");
            }
            return true;
        }
        sectionCache[name] = existing.Id;
        var changed = false;
        if (payload?.DisplayOrder is { } order && existing.DisplayOrder != order)
        {
            existing.DisplayOrder = order;
            changed = true;
        }
        if (payload?.IsActive is { } active && existing.IsActive != active)
        {
            existing.IsActive = active;
            changed = true;
            details.Add(active
                ? $"Row {row.RowNumber}: group '{name}' was turned on."
                : $"Row {row.RowNumber}: group '{name}' was turned off — foods in it will not show until you turn it on.");
        }
        if (!changed)
        {
            details.Add($"Row {row.RowNumber}: group '{name}' already exists and was left as it is.");
            return true;
        }
        Touch(existing);
        TouchMenu(target);
        StageAudit(scope.Store.StoreId, "catalog.import_category_updated",
            "menu_section", existing.Id, name);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> ApplyAddOnGroupRowAsync(
        Scope scope, CatalogImportRow row, List<string> details, CancellationToken ct)
    {
        var spec = ReadModifierGroups(row).FirstOrDefault();
        if (spec is null) return false;
        var name = CleanText(row.ProductName) ?? CleanText(spec.Name);
        if (name is null) return false;
        var storeGroups = await _db.ModifierGroups
            .Where(x => x.StoreId == scope.Store.StoreId)
            .Include(x => x.Modifiers).ToListAsync(ct);
        var existing = storeGroups
            .Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.IsActive).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .FirstOrDefault();
        if (existing is not null)
        {
            // Shared-group discipline: an existing group is never silently
            // overwritten — missing choices are added, every other
            // difference is reported, and the merchant is told the group
            // is shared (editing it changes every food that uses it).
            var assignedCount = await _db.ProductModifierGroups
                .CountAsync(x => x.GroupId == existing.Id, ct);
            var addedChoices = 0;
            foreach (var modifier in spec.Modifiers ?? Array.Empty<CatalogImportModifierSpecDto>())
            {
                var modifierName = CleanText(modifier.Name);
                if (modifierName is null
                    || existing.Modifiers.Any(m => string.Equals(
                        m.Name, modifierName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _db.Modifiers.Add(new CatalogModifier
                {
                    Id = Guid.NewGuid(), GroupId = existing.Id, Name = modifierName,
                    PriceDelta = modifier.PriceDelta, DisplayOrder = modifier.DisplayOrder,
                    IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
                addedChoices++;
            }
            details.Add($"Row {row.RowNumber}: extras group '{name}' already exists"
                + (assignedCount > 0
                    ? $" and is shared by {assignedCount} food(s) — editing it changes every food that uses it."
                    : ".")
                + (addedChoices > 0
                    ? $" {addedChoices} missing choice(s) were added; existing choices and rules were not changed."
                    : " It was left as it is."));
            ReportImportedGroupDifferences(details, row, name, existing, spec,
                groupInactiveAlreadyReported: false);
            if (addedChoices > 0)
            {
                StageAudit(scope.Store.StoreId, "catalog.import_group_updated",
                    "modifier_group", existing.Id, $"{addedChoices} choice(s) added");
                await _db.SaveChangesAsync(ct);
            }
            return true;
        }
        var groupRow = new CatalogModifierGroup
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            ProductId = null, Name = name, IsRequired = spec.IsRequired,
            MinSelections = spec.MinSelections, MaxSelections = spec.MaxSelections,
            DisplayOrder = spec.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.ModifierGroups.Add(groupRow);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var modifier in spec.Modifiers ?? Array.Empty<CatalogImportModifierSpecDto>())
        {
            var modifierName = CleanText(modifier.Name);
            if (modifierName is null || !seen.Add(modifierName)) continue;
            _db.Modifiers.Add(new CatalogModifier
            {
                Id = Guid.NewGuid(), GroupId = groupRow.Id, Name = modifierName,
                PriceDelta = modifier.PriceDelta, DisplayOrder = modifier.DisplayOrder,
                IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        }
        StageAudit(scope.Store.StoreId, "catalog.import_group_created",
            "modifier_group", groupRow.Id, name);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> ApplyAssignmentRowAsync(
        Scope scope, CatalogImportRow row, CatalogImportEntityPayloadDto? payload,
        Dictionary<string, Guid> createdByName, List<string> details, CancellationToken ct)
    {
        var groupName = CleanText(payload?.GroupName);
        if (groupName is null) return false;
        var productId = await ResolveImportFoodIdAsync(scope, row.ProductName, createdByName, ct);
        if (productId is null) return false;
        var group = (await _db.ModifierGroups.AsNoTracking()
                .Where(x => x.StoreId == scope.Store.StoreId).ToListAsync(ct))
            .Where(x => string.Equals(x.Name, groupName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.IsActive).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .FirstOrDefault();
        if (group is null) return false;
        var already = await _db.ProductModifierGroups.AnyAsync(
            x => x.ProductId == productId.Value && x.GroupId == group.Id, ct);
        if (already)
        {
            details.Add($"Row {row.RowNumber}: '{row.ProductName}' already has extras group '{groupName}' — left as it is.");
            return true;
        }
        var nextOrder = await _db.ProductModifierGroups
            .Where(x => x.ProductId == productId.Value)
            .Select(x => (int?)x.DisplayOrder).MaxAsync(ct) ?? -1;
        _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
        {
            Id = Guid.NewGuid(), ProductId = productId.Value, GroupId = group.Id,
            DisplayOrder = nextOrder + 1, CreatedAtUtc = UtcNow, CreatedBy = ActorId
        });
        await BumpMenusContainingProductAsync(productId.Value, ct);
        StageAudit(scope.Store.StoreId, "catalog.import_group_assigned",
            "modifier_group", group.Id, row.ProductName);
        await _db.SaveChangesAsync(ct);
        var sharedCount = await _db.ProductModifierGroups
            .CountAsync(x => x.GroupId == group.Id, ct);
        if (sharedCount > 1)
            details.Add($"Row {row.RowNumber}: extras group '{groupName}' is now shared by {sharedCount} foods — editing it changes every food that uses it.");
        if (!group.IsActive)
            details.Add($"Row {row.RowNumber}: extras group '{groupName}' is turned off; it was added to '{row.ProductName}' and stays off until turned on.");
        return true;
    }

    private async Task<bool> ApplyDealRowAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        CatalogImportRowResolution resolution, CatalogImportEntityPayloadDto? payload,
        Dictionary<string, Guid?> sectionCache, Dictionary<string, Guid> createdByName,
        List<string> details, CancellationToken ct)
    {
        var components = new List<CatalogDealComponentRequest>();
        foreach (var component in payload?.Components
                     ?? Array.Empty<CatalogImportDealComponentSpecDto>())
        {
            var componentId = await ResolveImportFoodIdAsync(
                scope, component.ProductName, createdByName, ct);
            if (componentId is null) return false;
            components.Add(new CatalogDealComponentRequest(componentId.Value, component.Quantity));
        }
        if (components.Count == 0) return false;

        // A second deal row with the same name updates the first, exactly
        // like product rows (createdByName) — never a duplicate deal.
        if (resolution == CatalogImportRowResolution.AddNew
            && createdByName.TryGetValue(NormalizeMatchKey(row.ProductName), out var createdId))
        {
            row.MatchedProductId = createdId;
            resolution = CatalogImportRowResolution.UpdateMatched;
        }

        Guid dealId;
        if (resolution == CatalogImportRowResolution.UpdateMatched
            && row.MatchedProductId is { } matchedId)
        {
            var current = await ProductRowAsync(scope, matchedId, ct);
            if (current is null) return false;
            var updated = await UpdateProductCoreAsync(scope, matchedId,
                new UpdateCatalogProductRequest(
                    row.ProductName,
                    row.Description ?? current.Description,
                    row.ImageUrl ?? current.ImageUrl,
                    row.Price ?? current.BasePrice, current.Currency,
                    row.PrepNotes ?? current.PrepNotes,
                    DiscountEnabled: payload?.DiscountEnabled ?? current.DiscountEnabled,
                    DiscountType: payload?.DiscountEnabled is null
                        ? current.DiscountType : payload.DiscountType,
                    DiscountValue: payload?.DiscountEnabled is null
                        ? current.DiscountValue : payload.DiscountValue,
                    IsDeal: true, DealComponents: components), ct);
            if (!updated.IsSuccess)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': the deal could not be updated — {updated.Failure!.Message}");
                return false;
            }
            dealId = matchedId;
        }
        else
        {
            // F-01: as ApplyAddNewAsync — group first, categorised create.
            var sectionId = await ResolveImportSectionIdAsync(scope, target, row, sectionCache, ct);
            if (sectionId is null) return false;
            var created = await CreateProductCoreAsync(scope, new CreateCatalogProductRequest(
                row.ProductName, row.Description, row.ImageUrl, row.Price,
                PrepNotes: row.PrepNotes,
                DiscountEnabled: payload?.DiscountEnabled ?? false,
                DiscountType: payload?.DiscountType,
                DiscountValue: payload?.DiscountValue,
                IsDeal: true, DealComponents: components,
                SectionId: sectionId), ct);
            if (!created.IsSuccess)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': the deal could not be added — {created.Failure!.Message}");
                return false;
            }
            dealId = created.Value!.Id;
            createdByName[NormalizeMatchKey(row.ProductName)] = dealId;
        }
        if (ReadCandidates(row).Count > 0 || ReadModifierGroups(row).Count > 0)
            details.Add($"Row {row.RowNumber} '{row.ProductName}': this is a deal, so its imported sizes/add-on groups were skipped — deals have none.");
        return await PlaceOnMenuAsync(scope, target, dealId, row, sectionCache,
            updatePlacementPrice: resolution == CatalogImportRowResolution.UpdateMatched, ct);
    }

    private async Task<bool> ApplyDiscountRowAsync(
        Scope scope, CatalogImportRow row, CatalogImportEntityPayloadDto? payload,
        Dictionary<string, Guid> createdByName, List<string> details, CancellationToken ct)
    {
        var productId = await ResolveImportFoodIdAsync(scope, row.ProductName, createdByName, ct);
        if (productId is null) return false;
        var current = await ProductRowAsync(scope, productId.Value, ct);
        if (current is null) return false;
        var enabled = payload?.DiscountEnabled ?? true;
        var updated = await UpdateProductCoreAsync(scope, productId.Value,
            new UpdateCatalogProductRequest(
                current.Name, current.Description, current.ImageUrl,
                current.BasePrice, current.Currency, current.PrepNotes,
                DiscountEnabled: enabled,
                DiscountType: enabled ? payload?.DiscountType : payload?.DiscountType,
                DiscountValue: enabled ? payload?.DiscountValue : payload?.DiscountValue,
                IsDeal: current.IsDeal,
                DealComponents: current.IsDeal
                    ? (await DealComponentDtosAsync(new[] { productId.Value }, ct))
                        .GetValueOrDefault(productId.Value)?
                        .Select(c => new CatalogDealComponentRequest(c.ComponentProductId, c.Quantity))
                        .ToArray()
                    : null), ct);
        if (!updated.IsSuccess)
        {
            details.Add($"Row {row.RowNumber} '{row.ProductName}': the discount could not be set — {updated.Failure!.Message}");
            return false;
        }
        details.Add(enabled
            ? $"Row {row.RowNumber}: discount set on '{row.ProductName}'."
            : $"Row {row.RowNumber}: discount turned off on '{row.ProductName}'.");
        return true;
    }

    private async Task<bool> ApplyBranchOverrideRowAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        CatalogImportEntityPayloadDto? payload,
        Dictionary<string, Guid> createdByName, List<string> details, CancellationToken ct)
    {
        if (_branches is null) return false;
        var branches = (await _branches.ListBranchesAsync(scope.TenantId, ct))
            .Where(b => b.StoreId == scope.Store.StoreId).ToArray();
        var branch = ResolveImportBranch(branches, payload);
        if (branch is null) return false;
        var productId = await ResolveImportFoodIdAsync(scope, row.ProductName, createdByName, ct);
        if (productId is null) return false;
        var placements = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == target.Id && x.ProductId == productId.Value)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var placement = placements.FirstOrDefault();
        if (CleanText(row.SectionName) is { } sectionName)
        {
            var sectionIds = await _db.MenuSections.AsNoTracking()
                .Where(x => x.MenuId == target.Id).ToListAsync(ct);
            var section = sectionIds.FirstOrDefault(x =>
                string.Equals(x.Name, sectionName, StringComparison.OrdinalIgnoreCase));
            placement = placements.FirstOrDefault(x => x.SectionId == section?.Id) ?? placement;
        }
        if (placement is null) return false;

        var isAvailable = payload?.IsAvailable ?? true;
        var existing = await _db.BranchItemOverrides.FirstOrDefaultAsync(
            x => x.MenuItemId == placement.Id && x.BranchId == branch.BranchId, ct);
        if (existing is not null
            && existing.Price == row.Price && existing.IsAvailable == isAvailable)
        {
            details.Add($"Row {row.RowNumber}: '{row.ProductName}' at branch '{branch.Name}' already has these settings — left as it is.");
            return true;
        }
        if (existing is null)
        {
            existing = new CatalogBranchItemOverride
            {
                Id = Guid.NewGuid(), MenuItemId = placement.Id, BranchId = branch.BranchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.BranchItemOverrides.Add(existing);
        }
        else
        {
            existing.UpdatedAtUtc = UtcNow;
            existing.UpdatedBy = ActorId;
            existing.ConcurrencyStamp = Guid.NewGuid();
        }
        existing.Price = row.Price;
        existing.IsAvailable = isAvailable;
        TouchMenu(target);
        StageAudit(scope.Store.StoreId, "catalog.import_branch_override_set",
            "branch_item_override", existing.Id,
            $"{row.ProductName} @ {branch.Name}");
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The row's modifier-group spec (B-22) becomes the product's
    /// modifier groups and modifiers — best-effort per group, exactly like
    /// <see cref="ApplyVariantsAsync"/>: a group whose name the product
    /// already has is left unchanged, a same-name store group is shared,
    /// never duplicated, and every rule/choice difference not applied is
    /// reported in <paramref name="details"/>. The spec was validated at
    /// staging; the rules are re-checked here defensively BEFORE any
    /// reuse and an invalid group is skipped rather than written or
    /// satisfied by an existing group. Rows are written as entities
    /// inside the confirm transaction and flushed there, so the next row
    /// reuses what this row created — the menu-revision bumps follow the
    /// same discipline the group operations apply.</summary>
    private async Task ApplyModifierGroupsAsync(
        Scope scope, Guid productId, CatalogImportRow row, List<string> details, CancellationToken ct)
    {
        var spec = ReadModifierGroups(row);
        if (spec.Count == 0) return;
        var existingGroups = ((await GroupsByProductAsync(
            new[] { productId }, activeOnly: false, ct))
            .GetValueOrDefault(productId) ?? Array.Empty<CatalogModifierGroup>()).ToList();
        // Reusable groups (2026-12-16): a store group with the same name
        // is ASSIGNED instead of duplicated, so importing the same menu
        // twice — or a menu whose foods share "Extras" — converges on one
        // shared group. Loaded once for the row's specs.
        var storeGroups = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId)
            .Include(x => x.Modifiers).ToListAsync(ct);
        var taken = new HashSet<string>(
            existingGroups.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
        var applied = false;
        foreach (var group in spec)
        {
            if (group is null)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': a modifier group was missing and was skipped.");
                continue;
            }
            var name = CleanText(group.Name);
            if (name is null)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': a modifier group with no name was skipped.");
                continue;
            }
            // Validate the spec BEFORE any reuse (review M-4): an invalid
            // spec must be skipped and reported, never silently satisfied
            // by assigning an existing same-name group.
            if (ValidateGroup(group.Name, group.IsRequired,
                    group.MinSelections, group.MaxSelections) is { } groupError)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': modifier group '{name}' was skipped — {groupError}");
                continue;
            }
            if (taken.Contains(name))
            {
                // BE-09: an existing group is never overwritten by import —
                // report it, and every rule/choice difference not applied.
                var existing = existingGroups.FirstOrDefault(
                    x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                details.Add($"Row {row.RowNumber} '{row.ProductName}': modifier group '{name}' already exists and was not changed.");
                if (existing is not null)
                    ReportImportedGroupDifferences(details, row, name, existing, group,
                        groupInactiveAlreadyReported: false);
                continue;
            }
            var reusable = storeGroups
                .Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.IsActive).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .FirstOrDefault();
            if (reusable is not null)
            {
                _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
                {
                    Id = Guid.NewGuid(), ProductId = productId, GroupId = reusable.Id,
                    DisplayOrder = group.DisplayOrder,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
                taken.Add(name);
                applied = true;
                details.Add(reusable.IsActive
                    ? $"Row {row.RowNumber} '{row.ProductName}': add-on group '{name}' already exists in this store and was shared with this food — editing it changes every food that uses it."
                    : $"Row {row.RowNumber} '{row.ProductName}': add-on group '{name}' already exists in this store but is turned off; it was shared with this food and stays off until turned on.");
                // Reuse by name never overwrites: every rule/choice
                // difference between the spec and the shared group is
                // reported, never silent (review M-4).
                ReportImportedGroupDifferences(details, row, name, reusable, group,
                    groupInactiveAlreadyReported: true);
                continue;
            }
            var groupRow = new CatalogModifierGroup
            {
                Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
                ProductId = productId, Name = name, IsRequired = group.IsRequired,
                MinSelections = group.MinSelections, MaxSelections = group.MaxSelections,
                DisplayOrder = group.DisplayOrder, IsActive = true,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.ModifierGroups.Add(groupRow);
            _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
            {
                Id = Guid.NewGuid(), ProductId = productId, GroupId = groupRow.Id,
                DisplayOrder = group.DisplayOrder,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
            // A second spec in THIS row reuses the group just created via
            // the taken set; later rows see it through the flush below.
            storeGroups.Add(groupRow);
            taken.Add(name);
            applied = true;
            if (group.Modifiers is null) continue;
            var modifierNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var modifier in group.Modifiers)
            {
                if (modifier is null)
                {
                    details.Add($"Row {row.RowNumber} '{row.ProductName}': a modifier in group '{name}' was missing and was skipped.");
                    continue;
                }
                var modifierName = CleanText(modifier.Name);
                if (modifierName is null || !modifierNames.Add(modifierName))
                {
                    details.Add($"Row {row.RowNumber} '{row.ProductName}': modifier '{modifierName ?? "(no name)"}' in group '{name}' was a duplicate and was skipped.");
                    continue;
                }
                if (ValidateNamedPrice(modifier.Name, modifier.PriceDelta) is { } modifierError)
                {
                    details.Add($"Row {row.RowNumber} '{row.ProductName}': modifier '{modifierName}' in group '{name}' was skipped — {modifierError}");
                    continue;
                }
                _db.Modifiers.Add(new CatalogModifier
                {
                    Id = Guid.NewGuid(), GroupId = groupRow.Id, Name = modifierName, PriceDelta = modifier.PriceDelta,
                    DisplayOrder = modifier.DisplayOrder, IsActive = true,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            }
        }
        if (!applied) return;
        await BumpMenusContainingProductAsync(productId, ct);
        // Flush inside the confirm transaction (review M-3): a group
        // created or assigned by this row must be visible to the NEXT
        // row's store-group load, or two already-placed, price-less rows
        // sharing a new group name would each mint their own group when
        // no intervening save happens. Nested saves join the confirm
        // transaction, so atomicity is unchanged.
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Every difference between an imported group spec and the
    /// existing group import reuses by name, as plain row details (review
    /// M-4): selection rules, turned-off group/choices, choices missing
    /// from the existing group, extra choices it keeps, and choice price
    /// changes — none of them applied, none of them silent.</summary>
    private static void ReportImportedGroupDifferences(
        List<string> details, CatalogImportRow row, string name,
        CatalogModifierGroup existing, CatalogImportModifierGroupSpecDto spec,
        bool groupInactiveAlreadyReported)
    {
        var prefix = $"Row {row.RowNumber} '{row.ProductName}': ";
        if (!existing.IsActive && !groupInactiveAlreadyReported)
            details.Add(prefix
                + $"add-on group '{name}' is turned off and stays off until turned on.");
        if (existing.IsRequired != spec.IsRequired)
            details.Add(prefix
                + $"add-on group '{name}' stays {(existing.IsRequired ? "required" : "optional")}; "
                + $"the imported {(spec.IsRequired ? "required" : "optional")} rule was not applied.");
        if (existing.MinSelections != spec.MinSelections)
            details.Add(prefix
                + $"add-on group '{name}' keeps its minimum of {existing.MinSelections} selection(s); "
                + $"the imported minimum of {spec.MinSelections} was not applied.");
        if (existing.MaxSelections != spec.MaxSelections)
            details.Add(prefix
                + $"add-on group '{name}' keeps its maximum of {existing.MaxSelections} selection(s); "
                + $"the imported maximum of {spec.MaxSelections} was not applied.");

        var importedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (spec.Modifiers is not null)
            foreach (var modifier in spec.Modifiers)
            {
                if (modifier is null)
                {
                    details.Add(prefix + $"a modifier in group '{name}' was missing and was skipped.");
                    continue;
                }
                var modifierName = CleanText(modifier.Name);
                if (modifierName is null)
                {
                    details.Add(prefix + $"a modifier in group '{name}' with no name was skipped.");
                    continue;
                }
                if (!importedNames.Add(modifierName))
                {
                    details.Add(prefix
                        + $"modifier '{modifierName}' in group '{name}' was a duplicate and was skipped.");
                    continue;
                }
                if (ValidateNamedPrice(modifier.Name, modifier.PriceDelta) is { } modifierError)
                {
                    details.Add(prefix
                        + $"modifier '{modifierName}' in group '{name}' was skipped — {modifierError}");
                    continue;
                }
                var existingModifier = existing.Modifiers.FirstOrDefault(
                    m => string.Equals(m.Name, modifierName, StringComparison.OrdinalIgnoreCase));
                if (existingModifier is null)
                {
                    details.Add(prefix
                        + $"choice '{modifierName}' is not in add-on group '{name}' and was not added — "
                        + "the existing group was not changed.");
                    continue;
                }
                if (existingModifier.PriceDelta != modifier.PriceDelta)
                    details.Add(prefix
                        + $"modifier '{modifierName}' in group '{name}' keeps its price {FormatMoney(existingModifier.PriceDelta)}; "
                        + $"the imported {FormatMoney(modifier.PriceDelta)} was not applied.");
                if (!existingModifier.IsActive)
                    details.Add(prefix
                        + $"choice '{modifierName}' in add-on group '{name}' is turned off and stays off.");
            }
        foreach (var existingModifier in existing.Modifiers
                     .OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id))
            if (!importedNames.Contains(existingModifier.Name))
                details.Add(prefix
                    + $"choice '{existingModifier.Name}' is in add-on group '{name}' but was not in the import; "
                    + "it stays in the group.");
    }

    /// <summary>Accepted variant candidates become variants of the product —
    /// best-effort per candidate: a duplicate name is skipped, never fatal,
    /// and (BE-09) every skip is reported in <paramref name="details"/>,
    /// including a price change to an EXISTING variant that import
    /// deliberately does not overwrite.</summary>
    private async Task ApplyVariantsAsync(
        Scope scope, Guid productId, CatalogImportRow row, List<string> details, CancellationToken ct)
    {
        var candidates = ReadCandidates(row);
        if (candidates.Count == 0) return;
        if (!row.AcceptVariants)
        {
            var named = candidates
                .Select(c => CleanText(c.ColumnName) ?? "(no name)").ToArray();
            details.Add($"Row {row.RowNumber} '{row.ProductName}': variant columns ({string.Join(", ", named)}) were not accepted, so no sizes were created from them.");
            return;
        }
        var existingVariants = await _db.ProductVariants.AsNoTracking()
            .Where(x => x.ProductId == productId).ToListAsync(ct);
        var applied = false;
        foreach (var candidate in candidates)
        {
            var candidateName = CleanText(candidate.ColumnName);
            if (candidateName is null)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': a variant column with no name was skipped.");
                continue;
            }
            if (candidate.Price is null)
            {
                details.Add($"Row {row.RowNumber} '{row.ProductName}': variant '{candidateName}' had no price and was skipped.");
                continue;
            }
            var existing = existingVariants.FirstOrDefault(
                x => string.Equals(x.Name, candidateName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                details.Add(existing.Price != candidate.Price.Value
                    ? $"Row {row.RowNumber} '{row.ProductName}': size '{candidateName}' already exists at {FormatMoney(existing.Price)}; the imported price {FormatMoney(candidate.Price.Value)} was not applied."
                    : $"Row {row.RowNumber} '{row.ProductName}': size '{candidateName}' already exists and was left as it is.");
                continue;
            }
            var created = await CreateVariantCoreAsync(scope, productId,
                new CreateCatalogVariantRequest(candidateName, Price: candidate.Price.Value), ct);
            if (!created.IsSuccess)
                details.Add($"Row {row.RowNumber} '{row.ProductName}': variant '{candidateName}' was skipped — {created.Failure!.Message}");
            else
            {
                applied = true;
                existingVariants.Add(new CatalogProductVariant
                {
                    Id = created.Value!.Id, ProductId = productId,
                    Name = candidateName, Price = candidate.Price.Value
                });
            }
        }
        // Symmetric with ApplyModifierGroupsAsync (review M-3): flush
        // inside the confirm transaction so the next row reads this
        // row's variants from the database, not only from this cache.
        if (applied) await _db.SaveChangesAsync(ct);
    }

    /// <summary>Places the product on the target menu under the row's section —
    /// created on first use. An already-placed product is not an error and is
    /// never duplicated: for a matched update with a staged price, the existing
    /// placement's price is updated to the staged price; otherwise the existing
    /// placement is left exactly as it was.</summary>
    /// <summary>Resolves the row's group on the target menu — created on
    /// first use, case-insensitive identity, cached per confirm. Null
    /// when the row names no group or the group cannot be created: the
    /// row then fails whole (F-01) — a food is never created or placed
    /// unsectioned instead.</summary>
    private async Task<Guid?> ResolveImportSectionIdAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, CancellationToken ct)
    {
        var sectionName = CleanText(row.SectionName);
        if (sectionName is null) return null;
        if (sectionCache.TryGetValue(sectionName, out var cached)) return cached;
        // Section identity is case-insensitive for the merchant (the
        // cache already is); the lookup compares the same way, in
        // memory — a menu's section set is small.
        var menuSections = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == target.Id).ToListAsync(ct);
        var existingSection = menuSections.FirstOrDefault(
            x => string.Equals(x.Name, sectionName, StringComparison.OrdinalIgnoreCase));
        Guid? sectionId;
        if (existingSection is not null) sectionId = existingSection.Id;
        else
        {
            var createdSection = await CreateSectionCoreAsync(scope, target.Id,
                new CreateCatalogMenuSectionRequest(sectionName), ct);
            if (!createdSection.IsSuccess) return null;
            sectionId = createdSection.Value!.Id;
        }
        sectionCache[sectionName] = sectionId;
        return sectionId;
    }

    private async Task<bool> PlaceOnMenuAsync(
        Scope scope, CatalogMenu target, Guid productId, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, bool updatePlacementPrice, CancellationToken ct)
    {
        var sectionId = await ResolveImportSectionIdAsync(scope, target, row, sectionCache, ct);
        if (sectionId is null) return false;

        var existingItem = await _db.MenuItems.AsNoTracking().FirstOrDefaultAsync(
            x => x.MenuId == target.Id && x.ProductId == productId && x.SectionId == sectionId, ct);
        if (existingItem is not null)
        {
            if (updatePlacementPrice && row.Price is not null)
            {
                var item = await _db.MenuItems.FirstAsync(x => x.Id == existingItem.Id, ct);
                var updated = await UpdateMenuItemCoreAsync(scope, target.Id, item.Id, new UpdateCatalogMenuItemRequest(
                    item.SectionId, row.Price, item.Description, item.DisplayOrder, item.IsAvailable, item.DineIn, item.Takeaway,
                    item.WhatsAppOrdering, item.Delivery), ct);
                return updated.IsSuccess;
            }
            return true;
        }
        var added = await AddMenuItemCoreAsync(scope, target.Id,
            new CreateCatalogMenuItemRequest(productId, sectionId), ct);
        return added.IsSuccess;
    }

    public async Task<CatalogResult<bool>> DiscardImportAsync(Guid sessionId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct, requireMenuEntitlement: false);
        if (failure is not null) return failure;
        var session = await SessionRowAsync(scope!, sessionId, ct);
        if (session is null)
            return Fail<bool>("catalog.not_found", "Import session was not found.", 404);
        if (session.Status == CatalogImportStatus.Confirmed)
            return Fail<bool>("catalog.import_not_staged",
                "A confirmed import cannot be discarded; its changes are already in the draft.", 409);
        if (session.Status == CatalogImportStatus.Discarded)
            return CatalogResult<bool>.Success(true);
        if (session.ConfirmationKey is not null)
            // A confirm holds the claim (ERR-5): discarding now would close a
            // session whose confirm transaction is still applying its rows.
            return Fail<bool>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        // BE-10: conditional discard — the status flips only while the
        // session is still Staged and unclaimed, in the same transaction as
        // its audit row. A confirm that claimed first makes this match
        // nothing; a discard that wins makes the confirm's claim match
        // nothing. Neither can commit against the other.
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var discarded = await _db.ImportSessions
            .Where(x => x.Id == session.Id && x.StoreId == scope!.Store.StoreId
                && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, CatalogImportStatus.Discarded), ct);
        if (discarded != 1)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            var current = await _db.ImportSessions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == session.Id, ct);
            if (current?.Status == CatalogImportStatus.Discarded)
                return CatalogResult<bool>.Success(true);
            if (current?.Status == CatalogImportStatus.Confirmed)
                return Fail<bool>("catalog.import_not_staged",
                    "A confirmed import cannot be discarded; its changes are already in the draft.", 409);
            return Fail<bool>("catalog.import_confirm_in_progress",
                "Another confirm of this import is already in progress.", 409);
        }
        StageAudit(scope!.Store.StoreId, "catalog.import_discarded", "import_session", session.Id, null);
        if (await TrySaveAsync<bool>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------
    // Export
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogFileDto>> ExportMenuCsvAsync(
        Guid? menuId, CancellationToken ct = default)
    {
        // catalog.view, not manage (01 §4.4): the export projection
        // carries only view-readable legs (see BuildExportAsync's loss
        // register — prep notes/image/inactive rows are excluded), the
        // same data the menu/product reads already serve a viewer.
        // Fresh-checked because this is data egress with an audit row:
        // a just-revoked viewer must not take the menu out.
        var (failure, scope) = await ResolveScopeAsync<CatalogFileDto>(
            CatalogPermissionNames.View, fresh: true, ct, requireMenuEntitlement: false);
        if (failure is not null) return failure;
        var data = await BuildExportAsync(scope!, menuId, branchId: null, ct);
        if (!data.IsSuccess)
            return Fail<CatalogFileDto>(data.Failure!.Code, data.Failure.Message, data.Failure.HttpStatus);

        var (menuName, columns, rows, exportedMenuId) = data.Value;
        // SEC-07: exporting the menu is audited (who took the data out, how
        // much) — it was the one manage operation with no audit row.
        StageAudit(scope!.Store.StoreId, "catalog.menu_exported", "menu", exportedMenuId,
            $"{rows.Count} rows");
        await _db.SaveChangesAsync(ct);
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", columns.Select(EscapeCsv)));
        foreach (var row in rows)
            csv.AppendLine(string.Join(",", row.Select(v => EscapeCsv(FormatCsvValue(v)))));
        var csvBytes = new byte[3 + Encoding.UTF8.GetByteCount(csv.ToString())];
        // UTF-8 BOM so Excel renders non-ASCII content correctly.
        csvBytes[0] = 0xEF; csvBytes[1] = 0xBB; csvBytes[2] = 0xBF;
        Encoding.UTF8.GetBytes(csv.ToString(), 0, csv.Length, csvBytes, 3);
        return CatalogResult<CatalogFileDto>.Success(new CatalogFileDto(
    csvBytes, $"{menuName}-menu.csv", CsvContentType));
    }

    /// <summary>The shared export projection: one row per placement (section,
    /// product, description, base-leg price, currency, modifiers) plus one
    /// column per distinct active variant name. This is a partial round trip,
    /// not a full catalog backup. Exact loss register (C-A15): deal
    /// composition and deal identity (a deal exports as a plain food at its
    /// deal price) and product discounts (%/Rs. off and the struck original
    /// price) — re-import recreates plain full-price foods, which the FE
    /// export copy discloses; product image
    /// URL and prep notes; inactive variants/modifier groups/modifiers;
    /// variant/modifier display order beyond column/spec order; placement
    /// display order, channel flags, availability and placement description
    /// distinct from the effective description; section display order/active
    /// state; menu branch assignment; branch sold-here/price overrides (except
    /// a branch-scoped export folds that branch price into Price); product
    /// active state. Import therefore recreates active products/placements
    /// with active variants and modifier specs only.</summary>
    private async Task<CatalogResult<(string MenuName, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, Guid MenuId)>>
        BuildExportAsync(Scope scope, Guid? menuId, Guid? branchId, CancellationToken ct)
    {
        var menu = menuId is { } id
            ? await MenuRowAsync(scope, id, ct)
            : await EnsureDefaultMenuAsync(scope, ct);
        if (menu is null)
            return Fail<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>, Guid)>(
                "catalog.not_found", "Menu was not found.", 404);
        if (branchId is { } exportBranch
            && await ResolveOwnBranchAsync(scope, exportBranch, ct) is null)
            return Fail<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>, Guid)>(
                "catalog.not_found", "Branch was not found.", 404);
        var detail = await BuildDetailAsync(menu, ct);
        var productIds = detail.Items.Select(i => i.ProductId).Distinct().ToArray();
        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ToListAsync(ct);
        var variantNames = variants.Select(v => v.Name).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        // D-146B: active modifier groups (+ their active modifiers) per
        // product, in the import spec's own shape — the exact DTO the
        // staged-row JSON column already carries, so export and import can
        // never drift on the format.
        // Through assignments (+ legacy origin): a shared group exports
        // on every food that uses it, and re-import shares it again.
        var modifierGroupsByProduct = await GroupsByProductAsync(
            productIds, activeOnly: true, ct);
        var modifierSpecByProduct = modifierGroupsByProduct
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogImportModifierGroupSpecDto>)g.Value
                .Select(group => new CatalogImportModifierGroupSpecDto(
                    group.Name, group.IsRequired,
                    group.MinSelections, group.MaxSelections, group.DisplayOrder,
                    group.Modifiers.Where(m => m.IsActive)
                        .OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id)
                        .Select(m => new CatalogImportModifierSpecDto(
                            m.Name, m.PriceDelta, m.DisplayOrder)).ToArray()))
                .Where(spec => spec.Modifiers.Count > 0).ToArray());
        // B6: the product rows behind the placements — export carries the
        // EFFECTIVE description (placement override, else the product's own,
        // the publisher's composition). Carrying only the placement leg lost
        // the product description on every export -> import round trip,
        // because most placements have no override of their own.
        var products = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        var overrides = branchId is { } bid
            ? await _db.BranchItemOverrides.AsNoTracking()
                .Where(x => x.BranchId == bid).ToDictionaryAsync(x => x.MenuItemId, ct)
            : new Dictionary<Guid, CatalogBranchItemOverride>();
        var sectionNames = detail.Sections.ToDictionary(s => s.Id, s => s.Name);

        var columns = new List<string> { "Section", "Product", "Description", "Price", "Currency", "Modifiers" };
        columns.AddRange(variantNames);
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var item in detail.Items.OrderBy(i => i.DisplayOrder))
        {
            // The export is a DATA file, not a display surface: the Price
            // leg round-trips the BASE leg (item ?? product base; a branch
            // override outranks both) faithfully, and the variant columns
            // beside it carry each size's exact price. It reads the legs
            // themselves, never DisplayPrice (lowest variant + mandatory
            // extras) — writing that here would corrupt the base leg on
            // re-import. (ResolvedPrice is the same base leg since the
            // price-leg separation; the branch override still outranks it.)
            var baseLeg = item.Price
                ?? products.GetValueOrDefault(item.ProductId)?.BasePrice;
            var resolved = overrides.TryGetValue(item.Id, out var ov) && ov.Price is not null
                ? ov.Price : baseLeg;
            var cells = new List<object?>
            {
                item.SectionId is { } sid ? sectionNames.GetValueOrDefault(sid) : null,
                item.ProductName, item.Description ?? products.GetValueOrDefault(item.ProductId)?.Description,
                resolved, item.Currency,
                modifierSpecByProduct.TryGetValue(item.ProductId, out var spec) && spec.Count > 0
                    ? JsonSerializer.Serialize(spec) : null
            };
            var variantsByProduct = variants.GroupBy(v => v.ProductId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var variantName in variantNames)
                cells.Add(variantsByProduct.TryGetValue(item.ProductId, out var pv)
                    ? pv.FirstOrDefault(v => v.Name == variantName)?.Price : null);
            rows.Add(cells);
        }
        var slug = menu.Name.ToLowerInvariant().Replace(' ', '-');
        return CatalogResult<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>, Guid)>
            .Success((slug, columns, rows, menu.Id));
    }

    /// <summary>Spreadsheet formula-injection defense (CSV + XLSX): a cell whose
    /// first non-whitespace/control character is =, +, -, or @ is prefixed with
    /// a single quote so spreadsheet applications render it as text, never as
    /// a formula.</summary>
    private static string NeutralizeSpreadsheetFormula(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var probeStart = 0;
        while (probeStart < value.Length && (char.IsWhiteSpace(value[probeStart]) || char.IsControl(value[probeStart])))
            probeStart++;
        var probe = value[probeStart..];
        return probe.Length > 0 && probe[0] is '=' or '+' or '-' or '@'
            ? "'" + value
            : value;
    }

    /// <summary>Reverses <see cref="NeutralizeSpreadsheetFormula"/> on import.</summary>
    private static string DenormalizeSpreadsheetFormula(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 2 || value[0] != '\'') return value ?? string.Empty;
        return value[1] is '=' or '+' or '-' or '@' ? value.Substring(1) : value;
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var v = NeutralizeSpreadsheetFormula(value);
        if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
            v = "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    private static string? FormatCsvValue(object? value) => value switch
    {
        null => null,
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private async Task<CatalogImportSession?> SessionRowAsync(Scope scope, Guid sessionId, CancellationToken ct)
        => await _db.ImportSessions.Include(x => x.Rows)
            .FirstOrDefaultAsync(x => x.Id == sessionId && x.StoreId == scope.Store.StoreId, ct);

    private static string NormalizeMatchKey(string name) => name.Trim().ToLowerInvariant();

    private async Task<Guid?> MatchByNormalizedNameAsync(Guid storeId, string productName, CancellationToken ct)
    {
        var key = NormalizeMatchKey(productName);
        var candidates = await _db.Products.AsNoTracking()
            .Where(x => x.StoreId == storeId).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        return candidates.FirstOrDefault(x => NormalizeMatchKey(x.Name) == key)?.Id;
    }

    /// <summary>The staged-row sheet-name cap (CatalogDbContext: SheetName
    /// max 120). SheetName is not a ValidateImportRow input — it labels the
    /// row's origin rather than describing the product — so it is checked
    /// where the name is materialized (the JSON entry) and again in the
    /// shared staging tail that writes it.</summary>
    private static string? ValidateSheetName(string sheetName)
        => sheetName.Length > 120 ? "The sheet name is longer than 120 characters." : null;

    /// <summary>The storable shape of a staged row's merchant-entered fields:
    /// the values that may actually be written to the CAT_ImportRows columns.
    /// ValidateImportRow FLAGS an unfaithful value as the row's error; this
    /// transformation is its storage twin — an error row must never carry a
    /// value its column cannot faithfully store, or the session save itself
    /// fails on PostgreSQL (numeric overflow 22003, string truncation 22001 —
    /// CI #225; SQLite's loose typing hid both). The rule, applied at BOTH
    /// persistence points (the staging tail's row construction and
    /// UpdateImportRowAsync) so it cannot drift between them:
    /// Price is kept only when numeric(18,2) holds it exactly — within
    /// ±MaxMoney and at most two decimal places; storage would otherwise
    /// reject it outright or silently round it, so an unfaithful price is
    /// stored as NULL under its error and the merchant corrects it through
    /// row edit. A negative-but-storable price keeps its value (it stages
    /// with its "negative" error, as before). Strings clamp to their column
    /// caps (SectionName 120, ProductName 160, Description
    /// 100) — the same treatment the staging tail gives SheetName; the
    /// length error is already staged, so clamping never hides it. Variant
    /// candidates need no such treatment: they persist as JSON (no numeric
    /// column) and are validated by the variant core at confirm.</summary>
    private sealed record StorableRowValues(
        string? SectionName, string ProductName, string? Description, decimal? Price);

    private static StorableRowValues ToStorableRowValues(
        string? sectionName, string productName, string? description, decimal? price)
        => new(
            ClampToColumn(sectionName, 120),
            ClampToColumn(productName, 160)!,
            ClampToColumn(description, 100),
            price is { } value && (value > MaxMoney || value < -MaxMoney
                    || decimal.Round(value, 2) != value)
                ? null
                : price);

    private static string? ClampToColumn(string? value, int maxLength)
        => value is null || value.Length <= maxLength ? value : value[..maxLength];

    private static string? ValidateImportRow(string? sectionName, string productName, string? description, decimal? price,
        IReadOnlyList<CatalogImportVariantCandidateDto>? candidates = null,
        string? imageUrl = null, string? prepNotes = null,
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? modifierGroups = null,
        Guid? tenantId = null)
    {
        // B-22: the richer fields validate with the row — the image URL under
        // the product rule (media URL or absolute http/https), the prep notes under the
        // product cap, and every modifier-group spec under the product CRUD
        // selection rules, so review shows the problem instead of confirm
        // silently dropping the spec.
        if (!IsAcceptableImageUrl(imageUrl, tenantId)) return "The product image must be this tenant's uploaded media URL or an absolute https URL.";
        if (prepNotes is not null && prepNotes.Trim().Length > 1000)
            return "The prep notes are longer than 1000 characters.";
        // CTO-03 per-row caps, as row errors: counts beyond these stage
        // visibly wrong instead of making confirm write unbounded rows.
        if (candidates is { Count: > MaxVariantCandidatesPerRow })
            return $"This row has {candidates.Count} size columns; at most {MaxVariantCandidatesPerRow} sizes can be brought in for one food. Please remove the extra size columns.";
        if (modifierGroups is { Count: > MaxModifierGroupsPerRow })
            return $"This row has {modifierGroups.Count} extras groups; at most {MaxModifierGroupsPerRow} can be brought in for one food.";
        if (modifierGroups is not null)
        {
            foreach (var group in modifierGroups)
            {
                if (group is null) return "A modifier group in the row is missing.";
                if (ValidateGroup(group.Name, group.IsRequired,
                        group.MinSelections, group.MaxSelections) is { } groupError)
                    return groupError;
                if (group.Modifiers is null) continue;
                if (group.Modifiers.Count > MaxModifiersPerGroup)
                    return $"Extras group '{group.Name}' has {group.Modifiers.Count} choices; at most {MaxModifiersPerGroup} choices can be brought in for one group.";
                foreach (var modifier in group.Modifiers)
                {
                    if (modifier is null) return "A modifier in the row is missing.";
                    if (ValidateNamedPrice(modifier.Name, modifier.PriceDelta) is { } modifierError)
                        return modifierError;
                }
            }
        }
        // Owner rule 2026-12-16: without a category/group, a food is not
        // created/added — an import row must name its group.
        if (string.IsNullOrWhiteSpace(sectionName))
            return "The group is missing. Write a group for this food.";
        if (string.IsNullOrWhiteSpace(productName)) return "The product name is missing.";
        if (productName.Trim().Length > 160) return "The product name is longer than 160 characters.";
        // The staged-row column caps (CatalogDbContext: SectionName 120,
        // Description 100): an over-length value stages as a
        // row error the merchant fixes or skips in review — it must never
        // reach the session save as an uncaught database failure.
        if (sectionName is not null && sectionName.Trim().Length > 120)
            return "The section name is longer than 120 characters.";
        if (description is not null && description.Trim().Length > 100)
            return "The description is longer than 100 characters.";
        if (price is < 0) return "The price is negative.";
        // The money standard (D-100) at the import boundary: the staged price
        // is saved into a numeric(18,2) column with the session, so an
        // over-range value must become a staged row error here — never a
        // database failure on save — and extra decimal places must be
        // rejected, never silently rounded by storage (DATA-02).
        if (price is > MaxMoney) return "The price is larger than the supported maximum.";
        if (price is { } value && decimal.Round(value, 2) != value)
            return "The price must have at most two decimal places.";
        // Candidate prices are validated with the row: at confirm they flow
        // into variant creation, whose own money check would only SKIP an
        // invalid candidate — the merchant would silently lose the variant
        // instead of seeing the problem in review.
        if (candidates is not null)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Price is < 0)
                    return $"The variant price in the '{candidate.ColumnName}' column is negative.";
                if (candidate.Price is > MaxMoney)
                    return $"The variant price in the '{candidate.ColumnName}' column is larger than the supported maximum.";
                if (candidate.Price is { } candidateValue && decimal.Round(candidateValue, 2) != candidateValue)
                    return $"The variant price in the '{candidate.ColumnName}' column must have at most two decimal places.";
            }
        }
        return null;
    }

    /// <summary>CTO-02: the storable shape of an entity payload — names
    /// cleaned (formula prefix reversed like every imported text cell),
    /// blank legs dropped to null. Validation flags anything unfaithful;
    /// this only normalizes what is written.</summary>
    private static CatalogImportEntityPayloadDto? CleanEntityPayload(
        CatalogImportEntityPayloadDto? payload)
    {
        if (payload is null) return null;
        string? Clean(string? value)
            => CleanText(value) is { } text
                ? DenormalizeSpreadsheetFormula(text) : null;
        return payload with
        {
            GroupName = Clean(payload.GroupName),
            BranchCode = Clean(payload.BranchCode),
            BranchName = Clean(payload.BranchName),
            Components = payload.Components?.Select(c => c is null
                ? new CatalogImportDealComponentSpecDto(string.Empty, 0)
                : new CatalogImportDealComponentSpecDto(
                    Clean(c.ProductName) ?? string.Empty, c.Quantity)).ToArray()
        };
    }

    /// <summary>Reads a staged row's entity payload back (the
    /// ReadModifierGroups discipline: malformed JSON reads as no payload,
    /// never an exception on a review read).</summary>
    private static CatalogImportEntityPayloadDto? ReadEntityPayload(CatalogImportRow row)
    {
        if (string.IsNullOrWhiteSpace(row.EntityPayloadJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<CatalogImportEntityPayloadDto>(row.EntityPayloadJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// CTO-02 staging validation for non-product rows: the same discipline
    /// as <see cref="ValidateImportRow"/> — a bad row stages with a plain
    /// error the merchant fixes or skips, never a wholesale rejection and
    /// never a silent loss at confirm. Reference existence (does that
    /// food/group/branch exist?) is NOT checked here: the referenced food
    /// may be defined by another row of the same file, so references are
    /// resolved whole at confirm (ValidateEntityReferencesAsync).
    /// Category-mandatory holds for deals exactly as for foods.
    /// </summary>
    private static string? ValidateEntityRow(
        CatalogImportEntityKind kind, string? sectionName, string productName,
        string? description, decimal? price, string? imageUrl, string? prepNotes,
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? modifierGroups,
        CatalogImportEntityPayloadDto? payload, Guid? tenantId = null)
    {
        if (!Enum.IsDefined(kind))
            return "This row's kind is not recognised. Please send the list again from the import page.";
        if (payload is not null
            && JsonSerializer.Serialize(payload).Length > MaxEntityPayloadBytes)
            return "This row carries too much detail to bring in. Please shorten it and send the list again.";
        if (description is not null && description.Trim().Length > 100)
            return "The description is longer than 100 characters.";
        if (prepNotes is not null && prepNotes.Trim().Length > 1000)
            return "The prep notes are longer than 1000 characters.";
        if (!IsAcceptableImageUrl(imageUrl, tenantId))
            return "The product image must be this tenant's uploaded media URL or an absolute https URL.";

        string? MoneyError(string label)
        {
            if (price is < 0) return $"The {label} is negative.";
            if (price is > MaxMoney) return $"The {label} is larger than the supported maximum.";
            if (price is { } value && decimal.Round(value, 2) != value)
                return $"The {label} must have at most two decimal places.";
            return null;
        }

        switch (kind)
        {
            case CatalogImportEntityKind.Category:
            {
                var name = CleanText(sectionName) ?? CleanText(productName);
                if (name is null) return "The group name is missing.";
                if (name.Length > 120) return "The group name is longer than 120 characters.";
                if (payload?.DisplayOrder is < 0)
                    return "The group order cannot be negative.";
                return null;
            }
            case CatalogImportEntityKind.AddOnGroup:
            {
                var name = CleanText(productName);
                if (name is null) return "The extras group name is missing.";
                if (name.Length > 160) return "The extras group name is longer than 160 characters.";
                var spec = modifierGroups?.FirstOrDefault();
                if (spec is null)
                    return "This extras group has no choices. Write at least one choice with its price.";
                if (modifierGroups is { Count: > 1 })
                    return "One row brings in one extras group. Please put each extras group on its own row.";
                if (ValidateGroup(spec.Name, spec.IsRequired,
                        spec.MinSelections, spec.MaxSelections) is { } groupError)
                    return groupError;
                if (spec.Modifiers is null || spec.Modifiers.Count == 0)
                    return "This extras group has no choices. Write at least one choice with its price.";
                if (spec.Modifiers.Count > MaxModifiersPerGroup)
                    return $"This extras group has {spec.Modifiers.Count} choices; at most {MaxModifiersPerGroup} choices can be brought in for one group.";
                foreach (var modifier in spec.Modifiers)
                {
                    if (modifier is null) return "A choice in the row is missing.";
                    if (ValidateNamedPrice(modifier.Name, modifier.PriceDelta) is { } modifierError)
                        return modifierError;
                }
                return null;
            }
            case CatalogImportEntityKind.AddOnAssignment:
                if (CleanText(payload?.GroupName) is null)
                    return "The extras group name is missing.";
                if (CleanText(productName) is null)
                    return "The food name is missing — write which food gets these extras.";
                return null;
            case CatalogImportEntityKind.Deal:
            {
                // Owner rule 2026-12-16 holds for deals too: no group, no deal.
                if (string.IsNullOrWhiteSpace(sectionName))
                    return "The group is missing. Write a group for this deal.";
                if (sectionName.Trim().Length > 120)
                    return "The section name is longer than 120 characters.";
                if (CleanText(productName) is null) return "The deal name is missing.";
                if (productName.Trim().Length > 160)
                    return "The deal name is longer than 160 characters.";
                if (MoneyError("deal price") is { } dealPriceError) return dealPriceError;
                var components = payload?.Components;
                if (components is null || components.Count == 0)
                    return "This deal has nothing in it. Write the foods inside the deal, like “2 x Chicken Burger”.";
                if (components.Count > MaxDealComponentsPerRow)
                    return $"This deal lists {components.Count} foods; at most {MaxDealComponentsPerRow} different foods can be brought in for one deal.";
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var total = 0;
                foreach (var component in components)
                {
                    var componentName = CleanText(component?.ProductName);
                    if (componentName is null)
                        return "One food inside this deal has no name.";
                    if (componentName.Length > 160)
                        return "A food name inside this deal is longer than 160 characters.";
                    if (string.Equals(componentName, CleanText(productName),
                            StringComparison.OrdinalIgnoreCase))
                        return "A deal cannot contain itself.";
                    if (!seen.Add(componentName))
                        return $"'{componentName}' is listed twice in this deal. Write it once with its full quantity.";
                    if (component!.Quantity is < 1 or > 20)
                        return $"The quantity of '{componentName}' in this deal must be between 1 and 20.";
                    total += component.Quantity;
                }
                if (total < 2)
                    return "A deal must contain at least 2 items in total.";
                return null;
            }
            case CatalogImportEntityKind.Discount:
            {
                if (CleanText(productName) is null)
                    return "The food name is missing — write which food gets this discount.";
                var enabled = payload?.DiscountEnabled ?? true;
                return ValidateDiscount(enabled, payload?.DiscountType, payload?.DiscountValue);
            }
            case CatalogImportEntityKind.BranchOverride:
            {
                if (CleanText(productName) is null)
                    return "The food name is missing — write which food this branch price is for.";
                if (CleanText(payload?.BranchCode) is null
                    && CleanText(payload?.BranchName) is null)
                    return "The branch is missing. Write the branch name or code.";
                if (price is null && payload?.IsAvailable is null)
                    return "This row sets nothing — write a branch price, or whether the branch sells this food.";
                return MoneyError("branch price");
            }
            default:
                return "This row's kind is not recognised. Please send the list again from the import page.";
        }
    }

    private static IReadOnlyList<CatalogImportVariantCandidateDto> ReadCandidates(CatalogImportRow row)
    {
        if (string.IsNullOrWhiteSpace(row.VariantCandidatesJson)) return Array.Empty<CatalogImportVariantCandidateDto>();
        try
        {
            return JsonSerializer.Deserialize<List<CatalogImportVariantCandidateDto>>(row.VariantCandidatesJson)
                ?? (IReadOnlyList<CatalogImportVariantCandidateDto>)Array.Empty<CatalogImportVariantCandidateDto>();
        }
        catch (JsonException)
        {
            return Array.Empty<CatalogImportVariantCandidateDto>();
        }
    }

    private static CatalogImportSessionDetailDto ToSessionDetailDto(CatalogImportSession session) => new(
        new CatalogImportSessionDto(session.Id, session.FileName, session.Status, session.TargetMenuId,
            session.Rows.Count, session.AppliedCount, session.CreatedAtUtc, session.ConfirmedAtUtc),
        session.Rows.OrderBy(x => x.SheetName, StringComparer.Ordinal).ThenBy(x => x.RowNumber)
            .Select(ToRowDto).ToArray());

    /// <summary>Reads a staged row's modifier-group spec (B-22) back from its
    /// JSON column — the ReadCandidates discipline: a malformed document reads
    /// as no spec, never as an exception on a review read.</summary>
    private static IReadOnlyList<CatalogImportModifierGroupSpecDto> ReadModifierGroups(CatalogImportRow row)
    {
        if (string.IsNullOrWhiteSpace(row.ModifierGroupsJson))
            return Array.Empty<CatalogImportModifierGroupSpecDto>();
        try
        {
            return JsonSerializer.Deserialize<List<CatalogImportModifierGroupSpecDto>>(row.ModifierGroupsJson)
                ?? (IReadOnlyList<CatalogImportModifierGroupSpecDto>)Array.Empty<CatalogImportModifierGroupSpecDto>();
        }
        catch (JsonException)
        {
            return Array.Empty<CatalogImportModifierGroupSpecDto>();
        }
    }

    private static CatalogImportRowDto ToRowDto(CatalogImportRow row)
    {
        var candidates = ReadCandidates(row);
        var groups = ReadModifierGroups(row);
        // BE-09 staging flags: duplicates confirm will skip are visible in
        // review as non-blocking warnings (the row can still confirm; the
        // confirm result reports the same skips as details).
        var warnings = new List<string>();
        foreach (var duplicate in candidates
                     .GroupBy(c => CleanText(c.ColumnName) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Key.Length > 0 && g.Count() > 1))
            warnings.Add($"Variant column '{duplicate.Key}' appears {duplicate.Count()} times; only the first will be used.");
        foreach (var duplicate in groups.Where(g => g is not null)
                     .GroupBy(g => CleanText(g.Name) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Key.Length > 0 && g.Count() > 1))
            warnings.Add($"Modifier group '{duplicate.Key}' appears {duplicate.Count()} times; only the first will be used.");
        foreach (var group in groups.Where(g => g is not null && g.Modifiers is not null))
            foreach (var duplicate in group.Modifiers.Where(m => m is not null)
                         .GroupBy(m => CleanText(m.Name) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Key.Length > 0 && g.Count() > 1))
                warnings.Add($"Modifier '{duplicate.Key}' appears {duplicate.Count()} times in group '{group.Name}'; only the first will be used.");
        return new CatalogImportRowDto(
            row.Id, row.SheetName, row.RowNumber, row.SectionName, row.ProductName, row.Description, row.Price, row.PriceIsFormula, candidates, row.Resolution,
            row.MatchedProductId, row.AcceptVariants, row.Error,
            row.ImageUrl, groups, row.PrepNotes,
            warnings.Count > 0 ? warnings.ToArray() : null,
            row.EntityKind, ReadEntityPayload(row));
    }

    // ---------------------------------------------------------------------------
    // CSV Parsing (replaces ClosedXML workbook parsing)
    // ---------------------------------------------------------------------------

    /// <summary>One parsed row before staging: the parser's output shape.</summary>
    internal sealed record ParsedImportRow(
        string SheetName, int RowNumber, string? SectionName, string ProductName,
        string? Description, decimal? Price, bool PriceIsFormula,
        IReadOnlyList<CatalogImportVariantCandidateDto> VariantCandidates, string? Error,
        // B-22: the richer fields only the structured-rows entry can carry;
        // the CSV parser leaves them null (it has no source columns for them).
        string? ImageUrl = null,
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? ModifierGroups = null,
        string? PrepNotes = null,
        // CTO-02: the row's kind + legs; the CSV parser stages Product.
        CatalogImportEntityKind EntityKind = CatalogImportEntityKind.Product,
        CatalogImportEntityPayloadDto? Entity = null);

    /// <summary>The parse outcome: rows, or the failure code that rejects the file.</summary>
    internal sealed record ParsedWorkbook(IReadOnlyList<ParsedImportRow>? Rows, string? FailureCode);

    /// <summary>Parses a CSV import file into staged import rows.</summary>
    private static ParsedWorkbook ParseCsv(string csvText)
    {
        if (string.IsNullOrWhiteSpace(csvText))
            return new ParsedWorkbook(null, "catalog.import_unreadable");

        // RECORD-AWARE parsing (ERR-2): a quoted field may itself contain
        // newlines — the exporter legitimately emits them for multi-line
        // descriptions — so records are split by the quote-aware reader below,
        // never by physical lines. The old line-based reader corrupted exactly
        // the files the exporter produces.
        var records = ParseCsvRecords(csvText);
        if (records.Count == 0)
            return new ParsedWorkbook(null, "catalog.import_unreadable");

        // Known columns are looked up case-insensitively; the RAW header text
        // is kept for variant-candidate columns, whose header IS the variant
        // name — lowercasing it would rename the merchant's variants on a
        // round trip (an ERR-1 knock-on).
        var rawHeaders = records[0].Select(h => h.Trim()).ToList();
        var headers = rawHeaders.Select(h => h.ToLowerInvariant()).ToList();
        int nameIdx = headers.IndexOf("name");
        if (nameIdx < 0)
            // The exporter's own name column is "Product" (ERR-1): accept it
            // as the name header so an exported file re-imports.
            nameIdx = headers.IndexOf("product");
        int urduIdx = headers.IndexOf("urdu name");
        int descIdx = headers.IndexOf("description");
        int priceIdx = headers.IndexOf("price");
        int sectionIdx = headers.IndexOf("section");
        // D-146B: the exporter's Modifiers column (JSON group spec). Absent
        // in older/hand-made files — those import exactly as before.
        int modifiersIdx = headers.IndexOf("modifiers");

        if (nameIdx < 0)
            return new ParsedWorkbook(null, "catalog.import_unreadable");

        var rows = new List<ParsedImportRow>();
        for (int r = 1; r < records.Count; r++)
        {
            var cells = records[r];
            // A truly blank line (one empty field) is not a row. Any other
            // record IS staged — even one whose name cell is empty — carrying
            // its validation error for the merchant to fix or skip (ERR-9:
            // such rows were previously dropped silently, and a price cell
            // that could not be read became a silent null).
            if (cells.Count == 1 && string.IsNullOrWhiteSpace(cells[0])) continue;

            var productName = DenormalizeSpreadsheetFormula(cells.ElementAtOrDefault(nameIdx)?.Trim() ?? string.Empty);
            var priceCell = priceIdx >= 0 ? cells.ElementAtOrDefault(priceIdx) : null;
            var price = ParsePrice(priceCell);
            // BE-11: every exported text cell carries the neutralization
            // prefix when it starts with = + - @ — reverse it on section,
            // Description too, not only the product name.
            var sectionName = sectionIdx >= 0
                ? DenormalizeSpreadsheetFormula(cells.ElementAtOrDefault(sectionIdx)?.Trim() ?? string.Empty)
                : null;
            if (string.IsNullOrWhiteSpace(sectionName)) sectionName = null;
            var description = descIdx >= 0
                ? DenormalizeSpreadsheetFormula(cells.ElementAtOrDefault(descIdx)?.Trim() ?? string.Empty)
                : null;
            if (string.IsNullOrWhiteSpace(description)) description = null;

// Collect variant candidates from any remaining numeric columns, but only
// those that are plausibly variant price columns — known non-variant numeric
// columns (Calories, Stock, SKU, Quantity, ...) must not become variants.
var variantDenyList = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { "calories", "stock", "sku", "quantity", "qty", "id", "weight", "rating" };
var candidates = new List<CatalogImportVariantCandidateDto>();
for (int i = 0; i < cells.Count; i++)
{
    if (i == nameIdx || i == urduIdx || i == descIdx || i == priceIdx || i == sectionIdx
        || i == modifiersIdx)
        continue;
    // BE-11: a variant header starting with = + - @ was neutralized on
    // export like every other cell — reverse it so the size keeps its name.
    var header = DenormalizeSpreadsheetFormula(rawHeaders.ElementAtOrDefault(i)?.Trim() ?? string.Empty);
    if (variantDenyList.Contains(header)) continue;
    var val = ParsePrice(cells[i]);
    if (val is not null)
    {
        candidates.Add(new CatalogImportVariantCandidateDto(
            string.IsNullOrWhiteSpace(header) ? $"Variant {i + 1}" : header, val.Value));
    }
}

            // D-146B: read the Modifiers JSON spec back. A cell that cannot
            // be read is a staged row ERROR the merchant sees in review —
            // never a silent drop of the product's extras.
            IReadOnlyList<CatalogImportModifierGroupSpecDto>? modifierGroups = null;
            string? modifiersError = null;
            var modifiersCell = modifiersIdx >= 0 ? cells.ElementAtOrDefault(modifiersIdx)?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(modifiersCell))
            {
                try
                {
                    modifierGroups = JsonSerializer.Deserialize<List<CatalogImportModifierGroupSpecDto>>(
                        DenormalizeSpreadsheetFormula(modifiersCell));
                    if (modifierGroups is null) modifiersError = "The modifiers column could not be read.";
                }
                catch (JsonException)
                {
                    modifiersError = "The modifiers column could not be read.";
                }
            }

            var error = ValidateImportRow(sectionName, productName, description, price, candidates,
                modifierGroups: modifierGroups);
            if (error is null && price is null && !string.IsNullOrWhiteSpace(priceCell))
                error = "The price could not be read.";
            error ??= modifiersError;

            rows.Add(new ParsedImportRow(
                "Sheet1", r + 1, sectionName, productName,
                description, price, false, candidates, error,
                ModifierGroups: modifierGroups));
            if (rows.Count > MaxStagedRows)
                return new ParsedWorkbook(null, "catalog.import_too_large");
        }

        return new ParsedWorkbook(rows, null);
    }

    /// <summary>Splits CSV text into records of fields. Quoting follows the
    /// exporter's own escaping: a field wrapped in double quotes may contain
    /// commas, doubled quotes (one literal quote) and newlines; a record ends
    /// at a newline (LF or CRLF) OUTSIDE quotes.</summary>
    private static List<List<string>> ParseCsvRecords(string text)
    {
        var records = new List<List<string>>();
        var fields = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(current.ToString());
                current.Clear();
                records.Add(fields);
                fields = new List<string>();
            }
            else
            {
                current.Append(c);
            }
        }
        // The final record, when the text does not end with a newline. A text
        // ending exactly at a record boundary leaves nothing pending.
        if (inQuotes || current.Length > 0 || fields.Count > 0)
        {
            fields.Add(current.ToString());
            records.Add(fields);
        }
        return records;
    }

    private static decimal? ParsePrice(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
if (decimal.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
    return parsed;
        return null;
    }
}