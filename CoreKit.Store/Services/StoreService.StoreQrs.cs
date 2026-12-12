using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Store/branch QR codes (A-02, PRD §2.2, D-134): the permanent printed
/// identity of the store and of each branch, mirroring the ST-08 table-QR
/// discipline in StoreService.Tables.cs exactly — fresh store.manage on
/// writes, the T-3 suspended-tenant check, store-scoped branch resolution,
/// issue-or-rotate as ONE operation per scope under a per-scope advisory
/// lock, revoke-predecessor + insert + audit in ONE save, 23505 escaping a
/// lock mapped to store.concurrency_conflict (never a 500), and the raw
/// token returned by the issue operation only, never logged or audited.
/// The token helper is ST-08's internal TableQrToken, reused as-is (same
/// assembly — no rename, no new helper).
///
/// Deliberate non-rules, recorded in D-134:
///  - NO entitlement gate anywhere in this surface — at issue, revoke or
///    (in the resolver) resolution. A QR code is printed identity, not a
///    capability (the ST-08 furniture precedent); the capabilities a scan
///    can lead to are gated where they act.
///  - Draft/Suspended stores and branches MAY be issued to (pre-printing
///    before launch is a real workflow); resolution, not issuance, is the
///    visibility gate.
///  - Revocation is the kill switch: never blocked by entitlement or
///    capability (neither is consulted), available on a Suspended store
///    or branch. The Closed freezes still apply — and a Closed store or
///    branch has no live code left to revoke anyway (Close revokes in the
///    same save, see the lifecycle hooks below).
/// </summary>
public sealed partial class StoreService
{
    // ---------------------------------------------------------------------------
    // Store scope
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<StoreQrDto?>> GetStoreQrAsync(CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreQrDto?>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardTenantOnlyAsync<StoreQrDto?>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        var (store, storeFailure) = await BranchStoreAsync<StoreQrDto?>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        // Metadata only — the token and its hash are never readable back.
        // Null means "no live code".
        var live = await LiveStoreQrAsync(store!.Id, ct);
        return StoreResult<StoreQrDto?>.Success(live is null ? null : ToStoreQrDto(live));
    }

    /// <summary>Issue-or-rotate for the store's own code, as ONE operation:
    /// no live code ⇒ issue (audit store.qr_issued); a live code ⇒ it is
    /// revoked as "rotated" and the new code issued in the same save (audit
    /// store.qr_rotated), so the old token is invalid the moment this
    /// commits. The per-store advisory lock serializes concurrent submits;
    /// the partial unique (StoreId) WHERE store-scope Active is the
    /// structural backstop.</summary>
    public async Task<StoreResult<IssueStoreQrResult>> IssueStoreQrAsync(CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<IssueStoreQrResult>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        // forWrite: a Closed store is frozen by the shared store-write
        // freeze (409) before any QR state is touched.
        var (store, storeFailure) = await BranchStoreAsync<IssueStoreQrResult>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;

        var rawToken = TableQrToken.Generate();
        var tokenHash = TableQrToken.Hash(rawToken);
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeStoreQrLockAsync(store!.Id, ct);
                // Re-read under the lock: the pre-check state may be stale.
                var live = await LiveStoreQrAsync(store.Id, ct);
                var rotated = live is not null;
                if (live is not null)
                {
                    live.Status = StoreQrStatus.Revoked;
                    live.RevokedAtUtc = UtcNow;
                    live.RevocationReason = "rotated";
                }
                var row = new StoreQr
                {
                    Id = Guid.NewGuid(), StoreId = store.Id, BranchId = null,
                    Scope = StoreQrScope.Store,
                    TokenHash = tokenHash, Status = StoreQrStatus.Active,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.StoreQrs.Add(row);
                StageStoreQrAudit(store, rotated ? "store.qr_rotated" : "store.qr_issued",
                    "store_qr", row.Id, branchId: null, reason: null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                // Operation + store id ONLY (D-060): the raw token and its
                // hash are secrets for log purposes exactly as for audits.
                _logger?.LogInformation("Store QR {Operation} for store {StoreId} of tenant {TenantId}.",
                    rotated ? "rotated" : "issued", store.Id, tenantId);
                return StoreResult<IssueStoreQrResult>.Success(new IssueStoreQrResult(ToStoreQrDto(row), rawToken));
            });
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<IssueStoreQrResult>();
        }
    }

    /// <summary>Revokes the store's live code. The kill switch: no live
    /// code ⇒ store.not_found 404 (a success must mean a live code actually
    /// died). The row's RevocationReason is the closed server value
    /// "revoked"; the caller's free-text reason goes to the audit row only.</summary>
    public async Task<StoreResult<StoreQrDto>> RevokeStoreQrAsync(RevokeStoreQrRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreQrDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreQrDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;

        // Shape validation (FluentValidation Stage 4): RevokeStoreQrRequestValidator
        // is deliberately rule-free by the oracle-free design (see its file), so
        // this execution point can never fail today.
        if (await FirstValidationErrorAsync(_revokeStoreQrValidator, request ?? new RevokeStoreQrRequest(), ct) is { } qrValidation)
            return Fail<StoreQrDto>("store.validation", qrValidation);

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeStoreQrLockAsync(store!.Id, ct);
                // Re-read inside the lock: a revoke racing a rotation must
                // revoke the code that is live when the lock is held.
                var live = await LiveStoreQrAsync(store.Id, ct);
                if (live is null)
                    return Fail<StoreQrDto>("store.not_found", "The store has no active QR code.", 404);

                live.Status = StoreQrStatus.Revoked;
                live.RevokedAtUtc = UtcNow;
                live.RevocationReason = "revoked";
                StageStoreQrAudit(store, "store.qr_revoked", "store_qr", live.Id,
                    branchId: null, reason: request?.Reason);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Store QR revoked for store {StoreId} of tenant {TenantId}.", store.Id, tenantId);
                return StoreResult<StoreQrDto>.Success(ToStoreQrDto(live));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreQrDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreQrDto>();
        }
    }

    // ---------------------------------------------------------------------------
    // Branch scope
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<StoreQrDto?>> GetBranchQrAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreQrDto?>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreQrDto?>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<StoreQrDto?>();
        if (await GuardBranchViewAsync<StoreQrDto?>(branch.Id, ct) is { } branchGuard) return branchGuard;
        var live = await LiveBranchQrAsync(branch.Id, ct);
        return StoreResult<StoreQrDto?>.Success(live is null ? null : ToStoreQrDto(live));
    }

    /// <summary>Issue-or-rotate for one branch's code, as ONE operation
    /// (audit branch.qr_issued / branch.qr_rotated). A Closed branch is
    /// frozen (409 store.invalid_transition, the Closed-branch table-QR
    /// freeze wording pattern); Draft/Suspended branches may be issued to.</summary>
    public async Task<StoreResult<IssueStoreQrResult>> IssueBranchQrAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<IssueStoreQrResult>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IssueStoreQrResult>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<IssueStoreQrResult>();
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<IssueStoreQrResult>("store.invalid_transition", "A Closed branch's QR code can no longer be changed.", 409);

        var rawToken = TableQrToken.Generate();
        var tokenHash = TableQrToken.Hash(rawToken);
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeBranchQrLockAsync(branch.Id, ct);
                var live = await LiveBranchQrAsync(branch.Id, ct);
                var rotated = live is not null;
                if (live is not null)
                {
                    live.Status = StoreQrStatus.Revoked;
                    live.RevokedAtUtc = UtcNow;
                    live.RevocationReason = "rotated";
                }
                var row = new StoreQr
                {
                    Id = Guid.NewGuid(), StoreId = store!.Id, BranchId = branch.Id,
                    Scope = StoreQrScope.Branch,
                    TokenHash = tokenHash, Status = StoreQrStatus.Active,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.StoreQrs.Add(row);
                StageBranchChildAudit(store!, branch, rotated ? "branch.qr_rotated" : "branch.qr_issued",
                    "branch_qr", row.Id, null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Branch QR {Operation} for branch {BranchId} of tenant {TenantId}.",
                    rotated ? "rotated" : "issued", branch.Id, tenantId);
                return StoreResult<IssueStoreQrResult>.Success(new IssueStoreQrResult(ToStoreQrDto(row), rawToken));
            });
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<IssueStoreQrResult>();
        }
    }

    /// <summary>Revokes the branch's live code — the kill switch, on the
    /// same terms as the store scope's: no live code ⇒ store.not_found 404;
    /// the row reason is the closed value "revoked", the caller's text goes
    /// to the audit row only.</summary>
    public async Task<StoreResult<StoreQrDto>> RevokeBranchQrAsync(Guid branchId, RevokeStoreQrRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreQrDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreQrDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<StoreQrDto>();
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<StoreQrDto>("store.invalid_transition", "A Closed branch's QR code can no longer be changed.", 409);

        // Shape validation (FluentValidation Stage 4): RevokeStoreQrRequestValidator
        // is deliberately rule-free by the oracle-free design (see its file), so
        // this execution point can never fail today.
        if (await FirstValidationErrorAsync(_revokeStoreQrValidator, request ?? new RevokeStoreQrRequest(), ct) is { } qrValidation)
            return Fail<StoreQrDto>("store.validation", qrValidation);

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeBranchQrLockAsync(branch.Id, ct);
                var live = await LiveBranchQrAsync(branch.Id, ct);
                if (live is null)
                    return Fail<StoreQrDto>("store.not_found", "The branch has no active QR code.", 404);

                live.Status = StoreQrStatus.Revoked;
                live.RevokedAtUtc = UtcNow;
                live.RevocationReason = "revoked";
                StageBranchChildAudit(store!, branch, "branch.qr_revoked", "branch_qr", live.Id, request?.Reason);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Branch QR revoked for branch {BranchId} of tenant {TenantId}.", branch.Id, tenantId);
                return StoreResult<StoreQrDto>.Success(ToStoreQrDto(live));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreQrDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreQrDto>();
        }
    }

    // ---------------------------------------------------------------------------
    // Lifecycle hooks — called by the status funnels (StoreService.cs
    // ChangeStatusAsync, StoreService.Branches.cs ChangeBranchStatusAsync)
    // so the revocations land in the SAME save as the status change (the
    // table-deactivation precedent). Suspend never calls these: suspension
    // is reversible, the resolver gate already darkens the code while the
    // store/branch is not Active, and reactivation must not force a
    // reprint. Slug change never touches QR rows either — the token
    // resolves to the store row and answers with the CURRENT canonical
    // slug, so printed codes survive renames.
    // ---------------------------------------------------------------------------

    /// <summary>Store Close: revokes the live store-scope QR AND every live
    /// branch-scope QR of the store, reason "store_closed", one staged
    /// audit row per QR under the single store.closed operation (entity
    /// types store_qr / branch_qr). The caller stages the store.closed row
    /// itself and saves once.</summary>
    private async Task RevokeLiveStoreQrsOnStoreCloseAsync(Domain.Store store, CancellationToken ct)
    {
        var live = await _db.StoreQrs
            .Where(x => x.StoreId == store.Id && x.Status == StoreQrStatus.Active)
            .ToListAsync(ct);
        foreach (var qr in live)
        {
            qr.Status = StoreQrStatus.Revoked;
            qr.RevokedAtUtc = UtcNow;
            qr.RevocationReason = "store_closed";
            StageStoreQrAudit(store, "store.closed",
                qr.Scope == StoreQrScope.Branch ? "branch_qr" : "store_qr", qr.Id,
                branchId: qr.BranchId, reason: null);
        }
    }

    /// <summary>Branch Close: revokes that branch's live QR, reason
    /// "branch_closed", one staged audit row under the single branch.closed
    /// operation. The caller saves once.</summary>
    private async Task RevokeLiveBranchQrOnBranchCloseAsync(Domain.Store store, StoreBranch branch, CancellationToken ct)
    {
        var live = await LiveBranchQrAsync(branch.Id, ct);
        if (live is null) return;
        live.Status = StoreQrStatus.Revoked;
        live.RevokedAtUtc = UtcNow;
        live.RevocationReason = "branch_closed";
        StageBranchChildAudit(store, branch, "branch.closed", "branch_qr", live.Id, null);
    }

    // ---------------------------------------------------------------------------
    // Store-QR helpers
    // ---------------------------------------------------------------------------

    /// <summary>The store's one live store-scope QR code, if any (the
    /// partial unique index guarantees there can never be two).</summary>
    private Task<StoreQr?> LiveStoreQrAsync(Guid storeId, CancellationToken ct)
        => _db.StoreQrs.FirstOrDefaultAsync(
            x => x.StoreId == storeId && x.Scope == StoreQrScope.Store && x.Status == StoreQrStatus.Active, ct);

    /// <summary>The branch's one live branch-scope QR code, if any.</summary>
    private Task<StoreQr?> LiveBranchQrAsync(Guid branchId, CancellationToken ct)
        => _db.StoreQrs.FirstOrDefaultAsync(
            x => x.BranchId == branchId && x.Scope == StoreQrScope.Branch && x.Status == StoreQrStatus.Active, ct);

    /// <summary>The per-store advisory lock serializing the store scope's
    /// whole QR lifecycle (issue/rotate, revoke) for one store. Callers must
    /// already hold a transaction; on non-PostgreSQL providers the call is
    /// skipped and the partial unique index arbitrates (the
    /// TakeTableQrLockAsync precedent, copied in shape).</summary>
    private async Task TakeStoreQrLockAsync(Guid storeId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"store:store-qr:{storeId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    /// <summary>The per-branch advisory lock for the branch scope's QR
    /// lifecycle — the TakeStoreQrLockAsync twin, keyed by branch.</summary>
    private async Task TakeBranchQrLockAsync(Guid branchId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"store:branch-qr:{branchId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    /// <summary>Stages an audit row for a store-QR mutation in the
    /// StageAudit shape (BranchId null for store scope; the owning branch's
    /// id for a branch-scope row revoked by a store-level operation, where
    /// no StoreBranch object is at hand). Branch-scope operations proper go
    /// through StageBranchChildAudit, as designed.</summary>
    private void StageStoreQrAudit(Domain.Store store, string operation,
        string entityType, Guid entityId, Guid? branchId, string? reason)
    {
        _db.AuditLogs.Add(new StoreAuditLog
        {
            Id = Guid.NewGuid(), TenantId = store.TenantId, StoreId = store.Id, BranchId = branchId,
            Operation = operation, EntityType = entityType, EntityId = entityId.ToString("N"),
            ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private static StoreQrDto ToStoreQrDto(StoreQr row) => new(
        row.Id, row.Scope, row.StoreId, row.BranchId, row.Status,
        row.CreatedAtUtc, row.RevokedAtUtc, row.RevocationReason);
}
