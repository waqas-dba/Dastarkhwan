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
            var candidates = row.VariantCandidates ?? Array.Empty<CatalogImportVariantCandidateDto>();
            var productName = CleanText(row.ProductName) ?? string.Empty;
            var sheetName = CleanText(row.SheetName) ?? "Sheet1";
            var sectionName = CleanText(row.SectionName);
            var nameUrdu = CleanText(row.NameUrdu);
            var description = CleanText(row.Description);
            // B-22: the richer fields stage through the same row validation —
            // a bad image URL, over-length prep notes or an invalid modifier
            // spec become the row's review error, never a confirm-time loss.
            var imageUrl = CleanText(row.ImageUrl);
            var prepNotes = CleanText(row.PrepNotes);
            var error = ValidateImportRow(sectionName, productName, nameUrdu, description,
                    row.Price, candidates, imageUrl, prepNotes, row.ModifierGroups)
                ?? ValidateSheetName(sheetName);
            rows.Add(new ParsedImportRow(
                sheetName, i + 1, sectionName, productName, nameUrdu, description,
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
                row.NameUrdu, row.Description, row.Price);
            session.Rows.Add(new CatalogImportRow
            {
                Id = Guid.NewGuid(), SessionId = session.Id,
                SheetName = sheetName, RowNumber = row.RowNumber,
                SectionName = storable.SectionName, ProductName = storable.ProductName,
                NameUrdu = storable.NameUrdu, Description = storable.Description,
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

        var sectionName = CleanText(request.SectionName);
        var productName = CleanText(request.ProductName) ?? string.Empty;
        var nameUrdu = CleanText(request.NameUrdu);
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
        row.Error = ValidateImportRow(sectionName, productName, nameUrdu,
            description, request.Price, ReadCandidates(row),
            imageUrl, prepNotes, request.ModifierGroups);
        // What is WRITTEN is the storable shape of the edited values — the
        // same storage-faithfulness rule the staging tail applies
        // (ToStorableRowValues): an unfaithful price persists as null under
        // its error and over-length strings persist clamped, so this save
        // can never fail on a value the columns cannot hold (CI #225).
        var storable = ToStorableRowValues(sectionName, productName, nameUrdu,
            description, request.Price);
        row.SectionName = storable.SectionName;
        row.ProductName = storable.ProductName;
        row.NameUrdu = storable.NameUrdu;
        row.Description = storable.Description;
        row.Price = storable.Price;
        // B-22: the richer fields follow the same full-replace + clamp rule.
        row.ImageUrl = ClampToColumn(imageUrl, 500);
        row.ModifierGroupsJson = request.ModifierGroups is null || request.ModifierGroups.Count == 0
            ? null : JsonSerializer.Serialize(request.ModifierGroups);
        row.PrepNotes = ClampToColumn(prepNotes, 1000);
        if (await TrySaveAsync<CatalogImportRowDto>(ct) is { } conflict) return conflict;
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
        var applied = 0; var skipped = 0;
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var claimed = await _db.ImportSessions
                    .Where(x => x.Id == session.Id && x.StoreId == scope!.Store.StoreId
                        && x.Status == CatalogImportStatus.Staged && x.ConfirmationKey == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmationKey, claimKey), ct);
                if (claimed != 1) throw new ImportClaimLostException();

                var sectionCache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
                // Products created by THIS confirm, by normalized name: a second
                // row in the same file naming the same new product applies as an
                // update of the product the first row just created — never as a
                // duplicate product.
                var createdByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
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
                        ? await ApplyUpdateMatchedAsync(scope!, target, row, sectionCache, ct)
                        : await ApplyAddNewAsync(scope!, target, row, sectionCache, createdByName, ct);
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
                    $"applied {applied}, skipped {skipped}");
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return CatalogResult<CatalogImportConfirmResultDto>.Success(
                    new CatalogImportConfirmResultDto(session.Id, applied, skipped, 0));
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
        CancellationToken ct)
    {
        // B-22: the row's image URL and prep notes land on the new product
        // through the same create path every product takes.
        var created = await CreateProductCoreAsync(scope, new CreateCatalogProductRequest(
            row.ProductName, row.NameUrdu, row.Description, null, row.ImageUrl, row.Price,
            PrepNotes: row.PrepNotes), ct);
        if (!created.IsSuccess) return false;
        var product = created.Value!;
        createdByName[NormalizeMatchKey(row.ProductName)] = product.Id;
        await ApplyVariantsAsync(scope, product.Id, row, ct);
        await ApplyModifierGroupsAsync(product.Id, row, ct);
        return await PlaceOnMenuAsync(scope, target, product.Id, row, sectionCache,
            updatePlacementPrice: false, ct);
    }

    private async Task<bool> ApplyUpdateMatchedAsync(
        Scope scope, CatalogMenu target, CatalogImportRow row,
        Dictionary<string, Guid?> sectionCache, CancellationToken ct)
    {
        if (row.MatchedProductId is not { } productId) return false;
        var current = await ProductRowAsync(scope, productId, ct);
        if (current is null) return false;
        // B-22: a matched update takes the row's image URL / prep notes when
        // the row carries them, and keeps the product's own when it does not
        // (the same ?? discipline as the name/description/price legs above).
        var updated = await UpdateProductCoreAsync(scope, productId, new UpdateCatalogProductRequest(
            row.ProductName,
            row.NameUrdu ?? current.NameUrdu,
            row.Description ?? current.Description,
            current.DescriptionUrdu, row.ImageUrl ?? current.ImageUrl,
            row.Price ?? current.BasePrice, current.Currency,
            row.PrepNotes ?? current.PrepNotes), ct);
        if (!updated.IsSuccess) return false;
        await ApplyVariantsAsync(scope, productId, row, ct);
        await ApplyModifierGroupsAsync(productId, row, ct);
        return await PlaceOnMenuAsync(scope, target, productId, row, sectionCache,
            updatePlacementPrice: true, ct);
    }

    /// <summary>The row's modifier-group spec (B-22) becomes the product's
    /// modifier groups and modifiers — best-effort per group, exactly like
    /// <see cref="ApplyVariantsAsync"/>: a group whose name the product already
    /// has is skipped, never fatal and never duplicated. The spec was
    /// validated at staging; the rules are re-checked here defensively and an
    /// invalid group is skipped rather than written. Rows are written as
    /// entities inside the confirm transaction (the group/modifier create
    /// operations carry their own guards and saves, which cannot nest inside
    /// the confirm's atomic apply) — the audit rows and menu-revision bumps
    /// follow the same discipline those operations apply.</summary>
    private async Task ApplyModifierGroupsAsync(Guid productId, CatalogImportRow row, CancellationToken ct)
    {
        var spec = ReadModifierGroups(row);
        if (spec.Count == 0) return;
        var existingNames = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.ProductId == productId).Select(x => x.Name).ToListAsync(ct);
        var taken = new HashSet<string>(existingNames, StringComparer.Ordinal);
        var applied = false;
        foreach (var group in spec)
        {
            if (group is null) continue;
            var name = CleanText(group.Name);
            if (name is null || taken.Contains(name)) continue;
            if (ValidateGroup(group.Name, group.NameUrdu, group.IsRequired,
                    group.MinSelections, group.MaxSelections) is not null) continue;
            var groupRow = new CatalogModifierGroup
            {
                Id = Guid.NewGuid(), ProductId = productId, Name = name,
                NameUrdu = CleanText(group.NameUrdu), IsRequired = group.IsRequired,
                MinSelections = group.MinSelections, MaxSelections = group.MaxSelections,
                DisplayOrder = group.DisplayOrder, IsActive = true,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.ModifierGroups.Add(groupRow);
            taken.Add(name);
            applied = true;
            if (group.Modifiers is null) continue;
            var modifierNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var modifier in group.Modifiers)
            {
                if (modifier is null) continue;
                var modifierName = CleanText(modifier.Name);
                if (modifierName is null || !modifierNames.Add(modifierName)) continue;
                if (ValidateNamedPrice(modifier.Name, modifier.NameUrdu, modifier.PriceDelta) is not null) continue;
                _db.Modifiers.Add(new CatalogModifier
                {
                    Id = Guid.NewGuid(), GroupId = groupRow.Id, Name = modifierName,
                    NameUrdu = CleanText(modifier.NameUrdu), PriceDelta = modifier.PriceDelta,
                    DisplayOrder = modifier.DisplayOrder, IsActive = true,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            }
        }
        if (!applied) return;
        // The confirm's own SaveChanges (same context, same transaction)
        // persists these rows with the rest of the apply.
        await BumpMenusContainingProductAsync(productId, ct);
    }

    /// <summary>Accepted variant candidates become variants of the product —
    /// best-effort per candidate: a duplicate name is skipped, never fatal.</summary>
    private async Task ApplyVariantsAsync(Scope scope, Guid productId, CatalogImportRow row, CancellationToken ct)
    {
        if (!row.AcceptVariants) return;
        foreach (var candidate in ReadCandidates(row))
        {
            if (candidate.Price is null) continue;
            await CreateVariantCoreAsync(scope, productId,
                new CreateCatalogVariantRequest(candidate.ColumnName, Price: candidate.Price.Value), ct);
        }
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
                    item.SectionId, row.Price, item.Description, item.DescriptionUrdu,
                    item.DisplayOrder, item.IsAvailable, item.DineIn, item.Takeaway,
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
        session.Status = CatalogImportStatus.Discarded;
        StageAudit(scope!.Store.StoreId, "catalog.import_discarded", "import_session", session.Id, null);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------
    // Export
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogFileDto>> ExportMenuCsvAsync(
        Guid? menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogFileDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, requireMenuEntitlement: false);
        if (failure is not null) return failure;
        var data = await BuildExportAsync(scope!, menuId, branchId: null, ct);
        if (!data.IsSuccess)
            return Fail<CatalogFileDto>(data.Failure!.Code, data.Failure.Message, data.Failure.HttpStatus);

        var (menuName, columns, rows) = data.Value;
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", columns.Select(EscapeCsv)));
        foreach (var row in rows)
            csv.AppendLine(string.Join(",", row.Select(v => EscapeCsv(FormatCsvValue(v)))));
var csvBytes = new byte[3 + Encoding.UTF8.GetByteCount(csv.ToString())];
// UTF-8 BOM so Excel renders Urdu content correctly.
csvBytes[0] = 0xEF; csvBytes[1] = 0xBB; csvBytes[2] = 0xBF;
Encoding.UTF8.GetBytes(csv.ToString(), 0, csv.Length, csvBytes, 3);
return CatalogResult<CatalogFileDto>.Success(new CatalogFileDto(
    csvBytes, $"{menuName}-menu.csv", CsvContentType));
    }

    /// <summary>The shared export projection: one row per placement (section,
    /// product, Urdu name, description, resolved price, currency, modifiers)
    /// plus one column per distinct variant name carrying that variant's
    /// absolute price — the shape the importer reads back (extra price columns
    /// stage as variant candidates; the Modifiers column carries the active
    /// modifier-group spec as JSON, D-146B), so an export → import round trip
    /// preserves the catalog including extras. Older importers ignore the
    /// Modifiers column (its JSON cell is not a price, so it never stages as
    /// a variant candidate); older exports without it import as before.</summary>
    private async Task<CatalogResult<(string MenuName, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows)>>
        BuildExportAsync(Scope scope, Guid? menuId, Guid? branchId, CancellationToken ct)
    {
        var menu = menuId is { } id
            ? await MenuRowAsync(scope, id, ct)
            : await EnsureDefaultMenuAsync(scope, ct);
        if (menu is null)
            return Fail<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>)>(
                "catalog.not_found", "Menu was not found.", 404);
        if (branchId is { } exportBranch
            && await ResolveOwnBranchAsync(scope, exportBranch, ct) is null)
            return Fail<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>)>(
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
        var modifierGroups = await _db.ModifierGroups.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Include(x => x.Modifiers).ToListAsync(ct);
        var modifierSpecByProduct = modifierGroups
            .GroupBy(g => g.ProductId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogImportModifierGroupSpecDto>)g
                .Select(group => new CatalogImportModifierGroupSpecDto(
                    group.Name, group.NameUrdu, group.IsRequired,
                    group.MinSelections, group.MaxSelections, group.DisplayOrder,
                    group.Modifiers.Where(m => m.IsActive)
                        .OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id)
                        .Select(m => new CatalogImportModifierSpecDto(
                            m.Name, m.NameUrdu, m.PriceDelta, m.DisplayOrder)).ToArray()))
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

        var columns = new List<string> { "Section", "Product", "Urdu Name", "Description", "Price", "Currency", "Modifiers" };
        columns.AddRange(variantNames);
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var item in detail.Items.OrderBy(i => i.DisplayOrder))
        {
            // The detail DTO's ResolvedPrice already composed item ?? product
            // base; a branch override price outranks both (decision 3). The
            // export is a DATA file, not a display surface: the Price leg
            // round-trips the base leg faithfully and the variant columns
            // beside it carry each size's exact price (B6 display==charged
            // governs the menu/resolver/checkout surfaces, not this file —
            // rewriting Price to the from-price would corrupt the base leg
            // on re-import).
            var resolved = overrides.TryGetValue(item.Id, out var ov) && ov.Price is not null
                ? ov.Price : item.ResolvedPrice;
            var cells = new List<object?>
            {
                item.SectionId is { } sid ? sectionNames.GetValueOrDefault(sid) : null,
                item.ProductName, item.ProductNameUrdu,
                item.Description ?? products.GetValueOrDefault(item.ProductId)?.Description,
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
        return CatalogResult<(string, IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<object?>>)>
            .Success((slug, columns, rows));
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
    /// caps (SectionName 120, ProductName 160, NameUrdu 160, Description
    /// 2000) — the same treatment the staging tail gives SheetName; the
    /// length error is already staged, so clamping never hides it. Variant
    /// candidates need no such treatment: they persist as JSON (no numeric
    /// column) and are validated by the variant core at confirm.</summary>
    private sealed record StorableRowValues(
        string? SectionName, string ProductName, string? NameUrdu,
        string? Description, decimal? Price);

    private static StorableRowValues ToStorableRowValues(
        string? sectionName, string productName, string? nameUrdu,
        string? description, decimal? price)
        => new(
            ClampToColumn(sectionName, 120),
            ClampToColumn(productName, 160)!,
            ClampToColumn(nameUrdu, 160),
            ClampToColumn(description, 2000),
            price is { } value && (value > MaxMoney || value < -MaxMoney
                    || decimal.Round(value, 2) != value)
                ? null
                : price);

    private static string? ClampToColumn(string? value, int maxLength)
        => value is null || value.Length <= maxLength ? value : value[..maxLength];

    private static string? ValidateImportRow(string? sectionName, string productName, string? nameUrdu,
        string? description, decimal? price,
        IReadOnlyList<CatalogImportVariantCandidateDto>? candidates = null,
        string? imageUrl = null, string? prepNotes = null,
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? modifierGroups = null)
    {
        // B-22: the richer fields validate with the row — the image URL under
        // the product rule (media URL or absolute http/https), the prep notes under the
        // product cap, and every modifier-group spec under the product CRUD
        // selection rules, so review shows the problem instead of confirm
        // silently dropping the spec.
        if (!IsAcceptableImageUrl(imageUrl)) return "The product image must be an uploaded media URL or an absolute http or https URL.";
        if (prepNotes is not null && prepNotes.Trim().Length > 1000)
            return "The prep notes are longer than 1000 characters.";
        if (modifierGroups is not null)
        {
            foreach (var group in modifierGroups)
            {
                if (group is null) return "A modifier group in the row is missing.";
                if (ValidateGroup(group.Name, group.NameUrdu, group.IsRequired,
                        group.MinSelections, group.MaxSelections) is { } groupError)
                    return groupError;
                if (group.Modifiers is null) continue;
                foreach (var modifier in group.Modifiers)
                {
                    if (modifier is null) return "A modifier in the row is missing.";
                    if (ValidateNamedPrice(modifier.Name, modifier.NameUrdu, modifier.PriceDelta) is { } modifierError)
                        return modifierError;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(productName)) return "The product name is missing.";
        if (productName.Trim().Length > 160) return "The product name is longer than 160 characters.";
        // The staged-row column caps (CatalogDbContext: SectionName 120,
        // NameUrdu 160, Description 2000): an over-length value stages as a
        // row error the merchant fixes or skips in review — it must never
        // reach the session save as an uncaught database failure.
        if (sectionName is not null && sectionName.Trim().Length > 120)
            return "The section name is longer than 120 characters.";
        if (nameUrdu is not null && nameUrdu.Trim().Length > 160)
            return "The Urdu name is longer than 160 characters.";
        if (description is not null && description.Trim().Length > 2000)
            return "The description is longer than 2000 characters.";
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

    private static CatalogImportRowDto ToRowDto(CatalogImportRow row) => new(
        row.Id, row.SheetName, row.RowNumber, row.SectionName, row.ProductName, row.NameUrdu,
        row.Description, row.Price, row.PriceIsFormula, ReadCandidates(row), row.Resolution,
        row.MatchedProductId, row.AcceptVariants, row.Error,
        row.ImageUrl, ReadModifierGroups(row), row.PrepNotes);

    // ---------------------------------------------------------------------------
    // CSV Parsing (replaces ClosedXML workbook parsing)
    // ---------------------------------------------------------------------------

    /// <summary>One parsed row before staging: the parser's output shape.</summary>
    internal sealed record ParsedImportRow(
        string SheetName, int RowNumber, string? SectionName, string ProductName,
        string? NameUrdu, string? Description, decimal? Price, bool PriceIsFormula,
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
            var sectionName = sectionIdx >= 0 ? cells.ElementAtOrDefault(sectionIdx)?.Trim() : null;
            var nameUrdu = urduIdx >= 0 ? cells.ElementAtOrDefault(urduIdx)?.Trim() : null;
            var description = descIdx >= 0 ? cells.ElementAtOrDefault(descIdx)?.Trim() : null;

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
    var header = rawHeaders.ElementAtOrDefault(i)?.Trim() ?? string.Empty;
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

            var error = ValidateImportRow(sectionName, productName, nameUrdu, description, price, candidates,
                modifierGroups: modifierGroups);
            if (error is null && price is null && !string.IsNullOrWhiteSpace(priceCell))
                error = "The price could not be read.";
            error ??= modifiersError;

            rows.Add(new ParsedImportRow(
                "Sheet1", r + 1, sectionName, productName,
                nameUrdu, description, price, false, candidates, error,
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