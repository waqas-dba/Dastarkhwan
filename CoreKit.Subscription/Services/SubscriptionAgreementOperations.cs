using System.Globalization;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// J-09 (I-6/H-03) explicit private agreement record — the Commercial
/// Terms surface. Replaces price-inference as the source of truth for
/// negotiated deals: terms, validity and renewal behaviour are stored,
/// history is retained, and every act is audited with before/after
/// facts. Platform writes/reads are permission-guarded and name the
/// tenant explicitly; the tenant read resolves its own tenant only, so
/// no route or parameter can reach another tenant's agreement.
/// Commission policy is untouched (D-174): an agreement governs the
/// subscription price only, never commission rates.
/// </summary>
public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<SubscriptionAgreementDto>> RecordAgreementAsync(
        Guid tenantId, RecordAgreementRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionAgreementDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null)
            return Fail<SubscriptionAgreementDto>("subscription.validation", "Agreement details are required.");
        if (string.IsNullOrWhiteSpace(request.Terms) || request.Terms.Trim().Length > 2000)
            return Fail<SubscriptionAgreementDto>("subscription.validation",
                "Agreement terms are required (at most 2000 characters) — write what was agreed in plain words.");
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Fail<SubscriptionAgreementDto>("subscription.validation",
                "Recording an agreement requires a reason for the audit record.");
        if (!Enum.IsDefined(request.RenewalBehaviour))
            return Fail<SubscriptionAgreementDto>("subscription.validation", "Renewal behaviour is invalid.");
        if (request.AgreedPrice is { } price
            && (price < 0m || price > _options.MaxSubscriptionPrice || decimal.Round(price, 2) != price))
            return Fail<SubscriptionAgreementDto>("subscription.validation",
                "The agreed price must be a non-negative amount with at most two decimal places.");
        var validFrom = request.ValidFromUtc?.ToUniversalTime() ?? UtcNow;
        var validUntil = request.ValidUntilUtc?.ToUniversalTime();
        if (validUntil is { } until && until <= validFrom)
            return Fail<SubscriptionAgreementDto>("subscription.validation",
                "The agreement end date must be after its start date.");

        // Fix cycle 1 (P1-2): the whole supersede-then-record sequence
        // runs under the per-tenant advisory lock in ONE transaction
        // (the ExecuteWithAdvisoryLockAsync shape every other money act
        // takes), so two concurrent records cannot interleave into two
        // Active rows, a half-superseded history, or a price written
        // without its agreement. The wrapper saves/commits on success
        // and rolls back on a failure result; the intermediate save
        // below only flushes the supersede inside that transaction so
        // the partial unique index (one Active per subscription) sees
        // update-before-insert. Concurrency maps to a 409 conflict,
        // never a 500.
        try
        {
            var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
            {
                // Platform/system operation: cross-tenant by design (permission-guarded).
                var row = await CurrentSubscriptions().IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
                if (row is null)
                    return Fail<SubscriptionAgreementDto>("subscription.not_found",
                        "No current subscription was found.", 404);

                var existing = await _db.Agreements.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.SubscriptionId == row.Id && x.Status == AgreementStatus.Active, innerCt);
                // Idempotent replay: re-recording the identical
                // agreement (same price/terms/validity/behaviour on
                // the same plan/cycle) returns the standing record —
                // no supersede churn, no duplicate audit. An omitted
                // ValidFromUtc means "from now" on first record, so
                // it matches the standing start on a replay.
                // P2: an EXPIRED identical agreement never replays as
                // success — it is not the current agreement (the
                // reads above present it as none and renewal follows
                // catalogue terms), so returning it would promise
                // terms nothing honours. The record act falls
                // through and records fresh (superseding the expired
                // row, audited) instead.
                if (existing is not null
                    && (existing.ValidUntilUtc is null || existing.ValidUntilUtc > UtcNow)
                    && existing.PlanId == row.PlanId
                    && existing.BillingCycle == row.BillingCycle
                    && existing.AgreedPrice == (request.AgreedPrice ?? row.AgreedPrice)
                    && existing.Terms == request.Terms.Trim()
                    && existing.RenewalBehaviour == request.RenewalBehaviour
                    && existing.ValidUntilUtc == validUntil
                    && (request.ValidFromUtc is null || existing.ValidFromUtc == validFrom))
                    return SubscriptionResult<SubscriptionAgreementDto>.Success(
                        ToAgreementDto(existing));
                var before = existing is null
                    ? $"no agreement; price {Money(row.AgreedPrice)} {row.Currency}"
                    : $"agreement {existing.Id:N} price {Money(existing.AgreedPrice)} {existing.Currency}, "
                      + $"renewal {existing.RenewalBehaviour}, valid {existing.ValidFromUtc:yyyy-MM-dd}.."
                      + $"{(existing.ValidUntilUtc is { } e ? e.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "open")}";
                if (existing is not null)
                {
                    existing.Status = AgreementStatus.Superseded;
                    existing.EndedAtUtc = UtcNow;
                    existing.EndReason = CleanReason(request.Reason);
                    existing.ConcurrencyStamp = Guid.NewGuid();
                    await _db.SaveChangesAsync(innerCt);
                }
                var agreement = new SubscriptionAgreement
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = row.Id,
                    PlanId = row.PlanId, PlanVersionId = row.PlanVersionId,
                    AgreedPrice = request.AgreedPrice ?? row.AgreedPrice, Currency = row.Currency,
                    BillingCycle = row.BillingCycle, Terms = request.Terms.Trim(),
                    ValidFromUtc = validFrom, ValidUntilUtc = validUntil,
                    RenewalBehaviour = request.RenewalBehaviour, Status = AgreementStatus.Active,
                    CreatedBy = ActorId, CreatedAtUtc = UtcNow
                };
                _db.Agreements.Add(agreement);
                // A changed agreed price applies from the next invoice;
                // invoices already issued keep the price they were
                // issued at. Fix cycle 1 (P1-1): a future-dated (or
                // already-expired) agreement must not write its price
                // onto the subscription early — the row keeps its
                // current price until the agreement is actually in
                // validity, and renewal resolution picks the agreed
                // price up from the agreement record itself then.
                var inValidity = AgreementInValidity(agreement);
                if (inValidity)
                {
                    row.AgreedPrice = agreement.AgreedPrice;
                    row.ConcurrencyStamp = Guid.NewGuid();
                }
                await AddAuditAsync(tenantId, "subscription.agreement_recorded", "agreement", agreement.Id,
                    $"Before: {before}. After: price {Money(agreement.AgreedPrice)} {agreement.Currency} "
                    + $"({agreement.BillingCycle}), renewal {agreement.RenewalBehaviour}, valid "
                    + $"{agreement.ValidFromUtc:yyyy-MM-dd}.."
                    + $"{(agreement.ValidUntilUtc is { } u ? u.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "open")}"
                    + (inValidity ? ". " : "; not yet in validity, so the current subscription price is unchanged. ")
                    + request.Reason.Trim(), innerCt);
                return SubscriptionResult<SubscriptionAgreementDto>.Success(ToAgreementDto(agreement));
            }, ct);
            if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
            return result;
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException
            || ex is DbUpdateException dbEx && IsUniqueViolation(dbEx))
        {
            _db.ChangeTracker.Clear();
            return Fail<SubscriptionAgreementDto>("subscription.concurrency_conflict",
                "The agreement changed concurrently; reload before saving again.", 409);
        }
    }

    public async Task<SubscriptionResult<SubscriptionAgreementDto>> EndAgreementAsync(
        Guid tenantId, EndAgreementRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionAgreementDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
            return Fail<SubscriptionAgreementDto>("subscription.validation",
                "Ending an agreement requires a reason for the audit record.");
        // Fix cycle 1 (P1-2): same per-tenant advisory lock + single
        // transaction as RecordAgreementAsync — an end racing a record
        // serializes instead of interleaving, and concurrency answers
        // a 409 conflict, never a 500.
        try
        {
            var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
            {
                // Platform/system operation: cross-tenant by design (permission-guarded).
                var agreement = await _db.Agreements.IgnoreQueryFilters()
                    .Where(x => x.TenantId == tenantId && x.Status == AgreementStatus.Active)
                    .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(innerCt);
                if (agreement is null)
                    return Fail<SubscriptionAgreementDto>("subscription.agreement_not_found",
                        "No active agreement was found for this business.", 404);
                agreement.Status = AgreementStatus.Ended;
                agreement.EndedAtUtc = UtcNow;
                agreement.EndReason = CleanReason(request.Reason);
                agreement.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(tenantId, "subscription.agreement_ended", "agreement", agreement.Id,
                    $"Ended agreement price {Money(agreement.AgreedPrice)} {agreement.Currency} "
                    + $"(renewal {agreement.RenewalBehaviour}); renewals follow catalogue terms from now. "
                    + request.Reason.Trim(), innerCt);
                return SubscriptionResult<SubscriptionAgreementDto>.Success(ToAgreementDto(agreement));
            }, ct);
            if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
            return result;
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException
            || ex is DbUpdateException dbEx && IsUniqueViolation(dbEx))
        {
            _db.ChangeTracker.Clear();
            return Fail<SubscriptionAgreementDto>("subscription.concurrency_conflict",
                "The agreement changed concurrently; reload before saving again.", 409);
        }
    }

    public async Task<SubscriptionResult<SubscriptionAgreementDto?>> GetAgreementAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionAgreementDto?>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var agreement = await _db.Agreements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == AgreementStatus.Active)
            .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        // Fix cycle 1 (P1-1): an expired or future-dated agreement is
        // not the current agreement — presenting it as current would
        // promise terms renewal will not honour. History still shows
        // every record.
        return SubscriptionResult<SubscriptionAgreementDto?>.Success(
            agreement is not null && AgreementInValidity(agreement)
                ? ToAgreementDto(agreement) : null);
    }

    public async Task<SubscriptionResult<IReadOnlyList<SubscriptionAgreementDto>>> ListAgreementHistoryAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<IReadOnlyList<SubscriptionAgreementDto>>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var rows = await _db.Agreements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.Status == AgreementStatus.Active)
            .ThenByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        IReadOnlyList<SubscriptionAgreementDto> items = rows.Select(ToAgreementDto).ToArray();
        return SubscriptionResult<IReadOnlyList<SubscriptionAgreementDto>>.Success(items);
    }

    public async Task<SubscriptionResult<SubscriptionAgreementDto?>> GetMyAgreementAsync(
        CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionAgreementDto?>(
                SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId)
            return Fail<SubscriptionAgreementDto?>("tenant.required", "A resolved tenant is required.", 400);
        // Own tenant only: ambient filter plus explicit predicate, the
        // tenant-audit pattern. No caller-supplied id exists to forge.
        var agreement = await _db.Agreements.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == AgreementStatus.Active)
            .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        // Same current-agreement rule as the platform read: expired
        // or future-dated is not current (history retains the record).
        return SubscriptionResult<SubscriptionAgreementDto?>.Success(
            agreement is not null && AgreementInValidity(agreement)
                ? ToAgreementDto(agreement) : null);
    }

    /// <summary>Stages the agreement row for a platform assignment that
    /// stated explicit terms (AssignAsync). Caller saves.</summary>
    private SubscriptionAgreement StageAgreementForAssignment(
        TenantSubscription row, AssignSubscriptionRequest request, DateTime startsAt)
    {
        var agreement = new SubscriptionAgreement
        {
            Id = Guid.NewGuid(), TenantId = row.TenantId, SubscriptionId = row.Id,
            PlanId = row.PlanId, PlanVersionId = row.PlanVersionId,
            AgreedPrice = row.AgreedPrice, Currency = row.Currency,
            BillingCycle = row.BillingCycle,
            Terms = string.IsNullOrWhiteSpace(request.AgreementTerms)
                ? CleanReason(request.Reason) ?? "Custom price agreed at assignment."
                : request.AgreementTerms.Trim(),
            ValidFromUtc = startsAt,
            ValidUntilUtc = request.AgreementValidUntilUtc?.ToUniversalTime(),
            RenewalBehaviour = request.AgreementRenewalBehaviour
                ?? AgreementRenewalBehaviour.KeepAgreedPrice,
            Status = AgreementStatus.Active, CreatedBy = ActorId, CreatedAtUtc = UtcNow
        };
        _db.Agreements.Add(agreement);
        return agreement;
    }

    /// <summary>A plan change that takes effect supersedes the
    /// agreement negotiated for the old plan/version — including
    /// a same-plan version change, where the governing-record
    /// lookup (plan + cycle) would otherwise keep renewing at
    /// the old agreed price forever and silently undo the
    /// change. An agreement already naming the exact target
    /// version stands. Caller saves; audited.</summary>
    private async Task SupersedeAgreementForPlanChangeAsync(
        TenantSubscription row, Guid targetVersionId, Guid targetPlanId,
        CancellationToken ct)
    {
        var active = await _db.Agreements.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == row.Id
                && x.Status == AgreementStatus.Active
                && !(x.PlanId == targetPlanId && x.PlanVersionId == targetVersionId))
            .ToListAsync(ct);
        foreach (var agreement in active)
        {
            agreement.Status = AgreementStatus.Superseded;
            agreement.EndedAtUtc = UtcNow;
            agreement.EndReason = "Superseded by a plan change; renewal follows the new plan's price.";
            agreement.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(row.TenantId, "subscription.agreement_superseded",
                "agreement", agreement.Id,
                $"Agreement price {Money(agreement.AgreedPrice)} {agreement.Currency} "
                + "superseded by the plan change taking effect; renewal follows the new plan's price.", ct);
        }
    }

    /// <summary>The governing agreement record for this subscription's
    /// plan/cycle, or null — regardless of validity window, so the
    /// explicit record fully supersedes legacy price inference (an
    /// expired or not-yet-started agreement means catalogue terms, not
    /// a fall back to inference). Cross-tenant read by subscription id
    /// (the row is already resolved by the caller; renewal paths run in
    /// tenant, platform and system scopes alike).</summary>
    private async Task<SubscriptionAgreement?> GoverningAgreementRecordAsync(
        TenantSubscription row, CancellationToken ct)
        => await _db.Agreements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.SubscriptionId == row.Id && x.TenantId == row.TenantId
                && x.PlanId == row.PlanId && x.BillingCycle == row.BillingCycle)
            // Active first, then newest: an Ended/Superseded record
            // still governs over legacy inference (ending an agreement
            // must return renewal to catalogue terms even though the
            // stored price still differs from the catalogue).
            .OrderByDescending(x => x.Status == AgreementStatus.Active)
            .ThenByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);


    /// <summary>Fix cycle 1 (P1-1): THE renewal price determination,
    /// used by every renewal path (lifecycle sweep, manual RenewAsync,
    /// settlement and credit-activation re-snapshot) so they can never
    /// disagree. An explicit agreement record governs over legacy
    /// price inference: only an Active, in-validity KeepAgreedPrice
    /// agreement renews at its agreed price; an ended, expired,
    /// future-dated or FollowCatalogue agreement reprices to the
    /// catalogue version's price — including when the plan version
    /// does not move, which the sweep previously invoiced at the
    /// stored agreed price unconditionally. With no agreement record,
    /// the legacy inference stands (a stored price differing from the
    /// subscribed version's catalogue price is a negotiated deal and
    /// keeps it; otherwise catalogue). The note names a catalogue
    /// reprice for the renewal audit when one actually changes the
    /// price.</summary>
    private async Task<(decimal Price, string Currency, string? Note)> ResolveRenewalPriceAsync(
        TenantSubscription row, SubscriptionPlanVersion catalogueVersion, CancellationToken ct,
        Guid? subscribedVersionId = null)
    {
        if (await GoverningAgreementRecordAsync(row, ct) is { } agreement)
        {
            if (agreement.Status == AgreementStatus.Active
                && agreement.RenewalBehaviour == AgreementRenewalBehaviour.KeepAgreedPrice
                && AgreementInValidity(agreement))
                return (agreement.AgreedPrice, agreement.Currency, null);
            var cataloguePrice = PriceFor(catalogueVersion, row.BillingCycle);
            var why = agreement.Status != AgreementStatus.Active
                ? "the agreement has ended"
                : agreement.RenewalBehaviour == AgreementRenewalBehaviour.FollowCatalogue
                    ? "the agreement follows catalogue prices at renewal"
                    : agreement.ValidFromUtc > UtcNow
                        ? "the agreement has not started yet"
                        : "the agreement has expired";
            return (cataloguePrice, catalogueVersion.Currency,
                cataloguePrice != row.AgreedPrice
                    ? $"Renewal priced at catalogue terms because {why}."
                    : null);
        }
        // Legacy inference compares against the version subscribed
        // BEFORE any renewal move (the sweep passes it explicitly: by
        // the time it resolves the price, the row may already carry
        // the new version, whose catalogue price would make every
        // catalogue tenant look like a negotiated deal).
        var subscribed = await _db.PlanVersions
            .FirstOrDefaultAsync(x => x.Id == (subscribedVersionId ?? row.PlanVersionId), ct);
        var legacyCustom = subscribed is not null
            && row.AgreedPrice != PriceFor(subscribed, row.BillingCycle);
        return legacyCustom
            ? (row.AgreedPrice, row.Currency, null)
            : (PriceFor(catalogueVersion, row.BillingCycle), catalogueVersion.Currency, null);
    }

    private bool AgreementInValidity(SubscriptionAgreement agreement)
    {
        var now = UtcNow;
        return agreement.ValidFromUtc <= now
            && (agreement.ValidUntilUtc is null || agreement.ValidUntilUtc > now);
    }

    private static string Money(decimal value)
        => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static SubscriptionAgreementDto ToAgreementDto(SubscriptionAgreement x) => new(
        x.Id, x.TenantId, x.SubscriptionId, x.PlanId, x.PlanVersionId, x.AgreedPrice,
        x.Currency, x.BillingCycle, x.Terms, x.ValidFromUtc, x.ValidUntilUtc,
        x.RenewalBehaviour, x.Status, x.CreatedBy, x.CreatedAtUtc, x.EndedAtUtc, x.EndReason);
}
