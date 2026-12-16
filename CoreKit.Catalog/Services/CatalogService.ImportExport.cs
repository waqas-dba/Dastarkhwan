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
                first.ErrorMessage, 400);
        }
        var input = request.Rows;
        var name = CleanText(request.SourceLabel) ?? "client-import";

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
            var error = ValidateImportRow(sectionName, productName, description,
                    row.Price, candidates, imageUrl, prepNotes, row.ModifierGroups)
                ?? ValidateSheetName(sheetName);
            rows.Add(new ParsedImportRow(
                sheetName, i + 1, sectionName, productName, description,
                row.Price, row.PriceIsFormula, candidates, error,
                imageUrl, row.ModifierGroups, prepNotes));
        }
        return await StageParsedRowsAsync(scope!, rows, name, ct);
    }

    /// <summary>The staging tail both entry points share: name matching
    /// against the store's products, lazy retention pruning, session and row
    /// construction, audit, save.</summary>
    private async Task<CatalogResult<CatalogImportSessionDetailDto>> StageParsedRowsAsync(
        Scope scope, IReadOnlyList<ParsedImportRow> rows, string name, CancellationToken ct)
    {
        // Name matching at staging time: a row whose product name already
        // exists in the store is SUGGESTED UpdateMatched — visible to the
        // merchant, never silently applied.
        var existing = await _db.Products.AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId)
            .Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        var byName = existing.GroupBy(x => NormalizeMatchKey(x.Name))
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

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

        var session = new CatalogImportSession
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            FileName = name.Length <= 260 ? name : name[..260],
            Status = CatalogImportStatus.Staged,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        foreach (var row in rows)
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
            session.Rows.Add(new CatalogImportRow
            {
                Id = Guid.NewGuid(), SessionId = session.Id,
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
                MatchedProductId = row.ProductName.Length > 0
                    && byName.TryGetValue(NormalizeMatchKey(row.ProductName), out var matched)
                    ? matched : null,
                Error = error
            });
        }
        _db.ImportSessions.Add(session);
        StageAudit(scope.Store.StoreId, "catalog.import_staged", "import_session", session.Id,
            $"{session.Rows.Count} rows from {name}");
        if (await TrySaveAsync<CatalogImportSessionDetailDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogImportSessionDetailDto>.Success(ToSessionDetailDto(session));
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
        row.MatchedProductId = productName.Length == 0 ? null
            : await MatchByNormalizedNameAsync(scope!.Store.StoreId, productName, ct);
        // The merchant's edit re-validates the row: the error is recomputed
        // from the edited values, so fixing the row clears it.
        var imageUrl = CleanText(request.ImageUrl);
        var prepNotes = CleanText(request.PrepNotes);
        row.Error = ValidateImportRow(sectionName, productName, description, request.Price, ReadCandidates(row),
            imageUrl, prepNotes, request.ModifierGroups);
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
        var rows = session.Rows.OrderBy(x => x.SheetName, StringComparer.Ordinal)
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
                var claimed = await _db.ImportSessions
                    .Where(x => x.Id == session.Id && x.StoreId == scope!.Store.StoreId
                        && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmationKey, claimKey), ct);
                if (claimed != 1) throw new ImportClaimLostException();

                // BE-10: re-read the rows AFTER the claim, inside the
                // transaction — a row edit that committed just before the
                // claim is what this confirm applies, never the stale copy
                // loaded before it. A fresh error row aborts the confirm.
                var freshRows = await _db.ImportRows.AsNoTracking()
                    .Where(x => x.SessionId == session.Id)
                    .OrderBy(x => x.SheetName).ThenBy(x => x.RowNumber)
                    .ToListAsync(ct);
                if (freshRows.Any(row => !Enum.IsDefined(row.Resolution)
                        || (row.Error is not null
                            && EffectiveResolution(row) != CatalogImportRowResolution.Skip)))
                    throw new ImportApplyFailedException();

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
                    if (resolution == CatalogImportRowResolution.AddNew
                        && createdByName.TryGetValue(NormalizeMatchKey(row.ProductName), out var createdId))
                    {
                        row.MatchedProductId = createdId;
                        resolution = CatalogImportRowResolution.UpdateMatched;
                    }
                    var ok = resolution == CatalogImportRowResolution.UpdateMatched
                        ? await ApplyUpdateMatchedAsync(scope!, target, row, sectionCache, details, ct)
                        : await ApplyAddNewAsync(scope!, target, row, sectionCache, createdByName, details, ct);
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
        // through the same create path every product takes.
        var created = await CreateProductCoreAsync(scope, new CreateCatalogProductRequest(
            row.ProductName, row.Description, row.ImageUrl, row.Price,
            PrepNotes: row.PrepNotes), ct);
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
            // Import carries no discount columns: the product's own
            // discount rides the full replace unchanged, never wiped.
            DiscountEnabled: current.DiscountEnabled,
            DiscountType: current.DiscountType,
            DiscountValue: current.DiscountValue,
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
    private async Task<bool> PlaceOnMenuAsync(
        Scope scope, CatalogMenu target, Guid productId, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, bool updatePlacementPrice, CancellationToken ct)
    {
        Guid? sectionId = null;
        var sectionName = CleanText(row.SectionName);
        if (sectionName is not null)
        {
            if (!sectionCache.TryGetValue(sectionName, out sectionId))
            {
                // Section identity is case-insensitive for the merchant (the
                // cache already is); the lookup compares the same way, in
                // memory — a menu's section set is small.
                var menuSections = await _db.MenuSections.AsNoTracking()
                    .Where(x => x.MenuId == target.Id).ToListAsync(ct);
                var existingSection = menuSections.FirstOrDefault(
                    x => string.Equals(x.Name, sectionName, StringComparison.OrdinalIgnoreCase));
                if (existingSection is not null) sectionId = existingSection.Id;
                else
                {
                    var createdSection = await CreateSectionCoreAsync(scope, target.Id,
                        new CreateCatalogMenuSectionRequest(sectionName), ct);
                    // A section that cannot be created FAILS the row — the
                    // product is never silently placed unsectioned instead.
                    if (!createdSection.IsSuccess) return false;
                    sectionId = createdSection.Value!.Id;
                }
                sectionCache[sectionName] = sectionId;
            }
        }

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
    /// not a full catalog backup. Exact loss register (C-A15): product image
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
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? modifierGroups = null)
    {
        // B-22: the richer fields validate with the row — the image URL under
        // the product rule (media URL or absolute http/https), the prep notes under the
        // product cap, and every modifier-group spec under the product CRUD
        // selection rules, so review shows the problem instead of confirm
        // silently dropping the spec.
        if (!IsAcceptableImageUrl(imageUrl)) return "The product image must be this tenant's uploaded media URL or an absolute https URL.";
        if (prepNotes is not null && prepNotes.Trim().Length > 1000)
            return "The prep notes are longer than 1000 characters.";
        if (modifierGroups is not null)
        {
            foreach (var group in modifierGroups)
            {
                if (group is null) return "A modifier group in the row is missing.";
                if (ValidateGroup(group.Name, group.IsRequired,
                        group.MinSelections, group.MaxSelections) is { } groupError)
                    return groupError;
                if (group.Modifiers is null) continue;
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
            warnings.Count > 0 ? warnings.ToArray() : null);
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
        string? PrepNotes = null);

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