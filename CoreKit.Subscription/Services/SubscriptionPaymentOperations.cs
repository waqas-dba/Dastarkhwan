using CoreKit.Shared;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<ManualPaymentDto>> SubmitPaymentAsync(SubmitManualPaymentRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<ManualPaymentDto>(SubscriptionPermissionNames.SubmitPayment, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<ManualPaymentDto>("tenant.required", "A resolved tenant is required.", 400);
        if (request is null) return Fail<ManualPaymentDto>("subscription.validation", "Method, payment reference, idempotency key and a positive amount are required.");
        // Shape validation (method ≤40, reference ≤120, idempotency key ≤120, amount
        // positive) — the former compound condition, lifted verbatim into
        // SubmitManualPaymentRequestValidator under the same single message.
        if (await FirstValidationErrorAsync(_submitManualPaymentValidator, request, ct) is { } validation)
            return Fail<ManualPaymentDto>("subscription.validation", validation);
        var method = request.Method?.Trim(); var reference = request.Reference?.Trim(); var key = request.IdempotencyKey?.Trim();
        // Payment proof (D-1xx): normalized once — blank is no proof; the
        // stored value is the trimmed URL the validator already accepted.
        var proofUrl = string.IsNullOrWhiteSpace(request.ProofUrl) ? null : request.ProofUrl.Trim();
        if (!CoreKit.Subscription.Validation.SubmitManualPaymentRequestValidator.IsAcceptableProofUrl(proofUrl, tenantId))
            return Fail<ManualPaymentDto>("subscription.validation", "Payment proof must be this tenant's uploaded media URL.");
        // Plan/billing Phase 4 proof beyond shape: a well-shaped URL
        // can still name a file that was never uploaded, or a public
        // logo/menu picture. When the host verifier is registered
        // (production composition always registers it), the proof
        // must be a stored payment-proof upload in this tenant's
        // scope. Absent verifier (hand-built instances/tests) the
        // shape check above stands alone.
        // Assign/delete race lock: stored-proof check + payment
        // save are one act against the media delete scan.
        await using var mediaLock = proofUrl is not null && _proofVerifier is not null
            ? await _proofVerifier.AcquireMediaAssignmentLockAsync(tenantId, ct)
            : null;
        if (proofUrl is not null && _proofVerifier is not null
            && !await _proofVerifier.IsStoredPaymentProofAsync(tenantId, proofUrl, ct))
            return Fail<ManualPaymentDto>("subscription.validation", "Payment proof must be this tenant's uploaded media URL.");
        // The CASH- prefix is reserved for operator-recorded cash payments (D-029/D-035):
        // SubscriptionPaymentRecorder mints its references as CASH-<invoice number>, and the
        // global (method, reference) unique index (D-031) would let a tenant who learned
        // another invoice's number squat that exact reference first and block the operator's
        // cash recording for that invoice. Tenant submissions may therefore never use the
        // prefix. The comparison is case-insensitive, matching the normalization the
        // reference-uniqueness check below applies, so a lowercase "cash-..." is rejected too.
        // RecordCashPaymentAsync does not pass through here (it uses the recorder directly),
        // so the operator path is unaffected.
        // Plan/billing Phase 4: the platform- idempotency-key
        // namespace is reserved for operator cash recordings
        // (platform-cash-<invoice>, platform-cash-client-<key>); a
        // tenant squatting one of those keys could block or replay
        // against the operator's recording for their own invoice.
        if (key!.StartsWith("platform-", StringComparison.OrdinalIgnoreCase))
            return Fail<ManualPaymentDto>("subscription.validation", "Idempotency key is reserved; use a different key.");
        if (reference!.StartsWith("CASH-", StringComparison.OrdinalIgnoreCase))
            return Fail<ManualPaymentDto>("subscription.payment_reference_reserved", "Payment references starting with CASH- are reserved for operator-recorded cash payments; submit the reference from your own transfer instead.");
        // Methods are a controlled vocabulary (D-037): a tenant pays by bank transfer,
        // JazzCash or Easypaisa. Cash is operator-only — it enters through
        // RecordCashPaymentAsync, never through a tenant submission — and anything
        // outside the vocabulary is rejected rather than stored as free text, so the
        // (method, reference) uniqueness rule and the operator queue always see one
        // canonical spelling per method. (The reserved-prefix check above runs first
        // on purpose: squatting the operator's reference namespace is the more
        // specific violation and keeps its dedicated error.)
        if (!TryParsePaymentMethod(method, out var paymentMethod) || paymentMethod == PaymentMethod.Cash)
            return Fail<ManualPaymentDto>("subscription.payment_method_not_allowed", "Payments can be submitted by bank transfer, JazzCash or Easypaisa; cash is recorded by the platform operator.");
        var canonicalMethod = paymentMethod.ToString();
        var methodKey = canonicalMethod.ToUpperInvariant(); var referenceKey = reference!.ToUpperInvariant();
        // Normalize the payment date to UTC without assuming server-local
        // time for unspecified kinds (treat as UTC). Done before the
        // idempotency check so the payload fingerprint binds the exact
        // stored value.
        var paidAt = request.PaidAtUtc.Kind == DateTimeKind.Utc
            ? request.PaidAtUtc
            : request.PaidAtUtc.Kind == DateTimeKind.Local
                ? request.PaidAtUtc.ToUniversalTime()
                : DateTime.SpecifyKind(request.PaidAtUtc, DateTimeKind.Utc);
        var remarks = request.Remarks is null ? null
            : request.Remarks.Trim()[..Math.Min(request.Remarks.Trim().Length, 1000)];
        // Pay Bill (owner 2026-12-30): sender facts, normalized once
        // (validator already required both; mobile stored E.164).
        var senderName = request.SenderName?.Trim();
        var senderMobile = PhoneNumbers.Normalize(request.SenderMobile);
        // P1 payload binding: tenant, invoice, amount, canonical method,
        // reference, proof, paid-at and remarks. Previously PaidAtUtc and
        // Remarks were outside the replay comparison, so a same-key
        // resubmission could silently change them.
        var fingerprint = IdempotencyFingerprint.Compute(
            "subscription-payment", tenantId.ToString("N"),
            request.InvoiceId.ToString("N"),
            IdempotencyFingerprint.Amount(request.Amount), canonicalMethod,
            reference, proofUrl, IdempotencyFingerprint.Utc(paidAt), remarks,
            senderName, senderMobile);
        bool SamePayload(ManualPayment stored) => stored.IdempotencyFingerprint is not null
            ? stored.IdempotencyFingerprint == fingerprint
            : stored.InvoiceId == request.InvoiceId && stored.Amount == request.Amount
                && stored.Reference == reference && stored.Method == canonicalMethod
                && stored.ProofUrl == proofUrl && stored.PaidAtUtc == paidAt
                && stored.Remarks == remarks
                && stored.SenderName == senderName && stored.SenderMobile == senderMobile;
        // Phase 6 review (2026-12-11): the read-check-insert sequence runs
        // under the per-tenant advisory lock CancelPendingPlanChangeAsync
        // also takes. Without it, a submission could pass the invoice-open
        // check while a concurrent plan-change cancel voided that bill,
        // leaving a PendingReview payment standing on a Void invoice (or
        // the cancel expiring a payment genuinely made). Serialized, one
        // side wins cleanly: submit first and the cancel refuses with
        // payment_pending; cancel first and this submission sees the void
        // bill and refuses with invoice_settled. The unique-violation
        // classification below stays OUTSIDE the lock transaction: in
        // PostgreSQL a failed save aborts the transaction, so the
        // classification re-reads could not run inside it — the wrapper
        // rolls back as the exception unwinds, then they run clean.
        SubscriptionResult<ManualPaymentDto> submitted;
        try
        {
            submitted = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
            {
                var existing = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == key, innerCt);
                if (existing is not null)
                {
                    // BL-5 (D-066) + P1: the replay comparison is the stored
                    // payload fingerprint (method, paid-at and remarks
                    // included); legacy rows without one compare field by
                    // field over the same payload.
                    if (!SamePayload(existing))
                        return Fail<ManualPaymentDto>("subscription.idempotency_conflict", "Idempotency key was already used with different payment details.", 409);
                    // BILL-08: a replay carries the same Purpose as
                    // the original submit — settlement history must
                    // never lose the plan/commission split on retry.
                    var existingPurpose = await _db.Invoices.AsNoTracking()
                        .Where(x => x.Id == existing.InvoiceId && x.TenantId == tenantId)
                        .Select(x => x.Purpose).FirstOrDefaultAsync(innerCt);
                    return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(existing, existingPurpose));
                }
                var invoice = await _db.Invoices.FirstOrDefaultAsync(x => x.Id == request.InvoiceId && x.TenantId == tenantId, innerCt);
                if (invoice is null) return Fail<ManualPaymentDto>("subscription.invoice_not_found", "Invoice was not found.", 404);
                var outstanding = invoice.Total - invoice.Paid;
                // Audit B-12: allow-list — only Issued/Overdue bills are payable (Draft is not).
                if (invoice.Status is not (InvoiceStatus.Issued or InvoiceStatus.Overdue) || outstanding <= 0m)
                    return Fail<ManualPaymentDto>("subscription.invoice_settled", "This invoice has no outstanding balance.", 409);
                // MVP-05: partial and overpayments may be submitted —
                // verification settles part / records the excess as
                // credit, in plain words on the pending queue.
                if (await _db.Payments.AnyAsync(x => x.InvoiceId == invoice.Id && x.Status == ManualPaymentStatus.PendingReview, innerCt))
                    return Fail<ManualPaymentDto>("subscription.payment_pending", "A payment for this invoice is already awaiting review.", 409);
                // Plan/billing Phase 4: a submission is tied to the
                // platform's ACTIVE payment instructions for its
                // method — once the platform maintains instructions
                // at all, paying a method it has not published (or
                // has switched off, or published without an account)
                // is refused plainly instead of queueing money sent
                // to an unpublished destination. Bootstrap exception:
                // with no instruction rows at all the historical
                // behaviour stands (the tenant UI already shows
                // "do not pay yet" then; launch readiness requires
                // instructions before opening). A replay above is
                // never blocked by instructions changed since.
                if (await _db.PaymentInstructions.AnyAsync(innerCt))
                {
                    var instruction = await _db.PaymentInstructions.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Method == canonicalMethod, innerCt);
                    if (instruction is null || !instruction.Active
                        || string.IsNullOrWhiteSpace(instruction.AccountTitle)
                        || string.IsNullOrWhiteSpace(instruction.AccountNumber))
                        return Fail<ManualPaymentDto>("subscription.payment_instructions_missing",
                            "Payment details for this method are not available yet. Do not pay yet — please contact support.", 409);
                }
                // Plan/billing Phase 4 proof reuse: one uploaded
                // receipt proves one payment. The same proof URL on
                // a second standing payment (any invoice) is refused;
                // Rejected/Expired/Withdrawn/Voided release it, so a
                // corrected resubmission may carry the same receipt.
                // The per-tenant advisory lock serializes this check
                // for the only tenant whose scope the URL can name.
                if (proofUrl is not null && await _db.Payments.AnyAsync(x => x.TenantId == tenantId
                        && x.ProofUrl == proofUrl
                        && x.Status != ManualPaymentStatus.Rejected && x.Status != ManualPaymentStatus.Expired
                        && x.Status != ManualPaymentStatus.Withdrawn && x.Status != ManualPaymentStatus.Voided, innerCt))
                    return Fail<ManualPaymentDto>("subscription.payment_proof_used",
                        "This payment proof has already been submitted with another payment. Upload the receipt for this payment instead.", 409);
                // One real-world payment (same method + reference) can pay for exactly one invoice, ever:
                // reusing a bank/Easypaisa/JazzCash reference across invoices or tenants is rejected (SUB-04).
                // The comparison is case-insensitive — a reference re-typed in different case is the same
                // real-world payment (F-02); stored values keep their original casing. The check is backed
                // by the UX_SUB_ManualPayments_Method_Reference unique index (D-031), which arbitrates
                // truly concurrent submissions; this application-level check exists so the common case
                // returns a clean 409 here instead of surfacing a raw constraint error at save time.
                // Platform/system operation: cross-tenant by design (permission-guarded).
                // The SUB-04 rule is global — one reference pays for exactly one invoice across ALL
                // tenants (D-027(c)) — so this check must bypass the tenant query filter; filtered,
                // it would silently degrade to a per-tenant check.
                // Rejected, Expired, Withdrawn and Voided payments release their reference:
                // none blocks a corrected resubmission. Keep this in step with the predicate
                // of the UX_SUB_ManualPayments_Method_Reference index, which arbitrates the
                // same rule. Plan/billing Phase 4: the index has NO same-invoice exception
                // — one reference pays once, even toward the same bill's remainder — so
                // this check has none either; before, the app let a same-invoice reuse
                // through to the index and the violation was misclassified below as
                // payment_pending.
                if (await _db.Payments.IgnoreQueryFilters().AnyAsync(x => x.Method.ToUpper() == methodKey && x.Reference.ToUpper() == referenceKey
                        && x.Status != ManualPaymentStatus.Rejected && x.Status != ManualPaymentStatus.Expired && x.Status != ManualPaymentStatus.Withdrawn && x.Status != ManualPaymentStatus.Voided, innerCt))
                    return Fail<ManualPaymentDto>("subscription.payment_reference_used", "This payment reference has already been submitted. Use the reference from this payment's own transfer.", 409);
                // Reject implausible payment dates (paidAt normalized above).
                var now = UtcNow;
                if (paidAt > now.AddDays(1) || paidAt < now.AddYears(-1))
                    return Fail<ManualPaymentDto>("subscription.payment_date_invalid", "The payment date must be within the last year and no more than one day in the future.", 400);
                var payment = new ManualPayment
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoice.Id, IdempotencyKey = key!,
                    IdempotencyFingerprint = fingerprint,
                    Amount = request.Amount, Currency = invoice.Currency, Method = canonicalMethod, Reference = reference!,
                    PaidAtUtc = paidAt,
                    Remarks = remarks,
                    ProofUrl = proofUrl,
                    SenderName = senderName, SenderMobile = senderMobile,
                    Status = ManualPaymentStatus.PendingReview, Source = PaymentSource.TenantSubmitted,
                    SubmittedAtUtc = UtcNow, SubmittedBy = ActorId
                };
                // Execution-strategy replay guard: if a transient failure replays
                // this delegate after the payment was already staged, return the
                // staged row instead of adding a second one under the same
                // idempotency key (the wrapper's save then persists it once).
                var staged = _db.ChangeTracker.Entries<ManualPayment>()
                    .FirstOrDefault(x => x.State == EntityState.Added
                        && x.Entity.TenantId == tenantId && x.Entity.IdempotencyKey == key);
                if (staged is not null)
                    return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(staged.Entity, invoice.Purpose));
                _db.Payments.Add(payment);
                await AddAuditAsync(tenantId, "payment.submitted", "payment", payment.Id, null, innerCt);
                // No SaveChanges here: the advisory-lock wrapper saves and commits,
                // releasing the lock only once the payment row is durable.
                return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(payment, invoice.Purpose));
            }, ct);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            // Only a unique-constraint violation proves a concurrent submission won one of
            // the insert races this save can lose (F-07/D-031): the (method, reference)
            // index, the idempotency index, or the per-invoice pending index. Any other
            // database failure — a dropped connection, a non-constraint integrity error —
            // is a server failure and must surface as one instead of being masked as an
            // ordinary payment conflict (D-036).
            if (!IsUniqueViolation(ex)) throw;
            // (i) The (method, reference) race: re-running the SUB-04 check distinguishes
            // its loser, who gets the same payment_reference_used 409 as if the check
            // above had seen the winning row.
            if (await _db.Payments.IgnoreQueryFilters().AnyAsync(
                    x => x.Method.ToUpper() == methodKey && x.Reference.ToUpper() == referenceKey
                        && x.Status != ManualPaymentStatus.Rejected && x.Status != ManualPaymentStatus.Expired && x.Status != ManualPaymentStatus.Withdrawn && x.Status != ManualPaymentStatus.Voided, ct))
                return Fail<ManualPaymentDto>("subscription.payment_reference_used", "This payment reference has already been submitted. Use the reference from this payment's own transfer.", 409);
            // (ii) The idempotency race: a truly concurrent retry of this very request won
            // the (TenantId, IdempotencyKey) index. Mirror the pre-insert idempotency
            // branch exactly — identical details replay the winning payment as a success,
            // different details are the same idempotency_conflict a sequential retry gets
            // (D-036; this also closes the DEV P3-2 inconsistency where the race loser
            // previously fell through to payment_pending).
            var raced = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == key, ct);
            if (raced is not null)
            {
                // BL-5 (D-066) + P1: the race replay mirrors the pre-insert
                // branch exactly, fingerprint included.
                if (!SamePayload(raced))
                    return Fail<ManualPaymentDto>("subscription.idempotency_conflict", "Idempotency key was already used with different payment details.", 409);
                var racedPurpose = await _db.Invoices.AsNoTracking()
                    .Where(x => x.Id == raced.InvoiceId && x.TenantId == tenantId)
                    .Select(x => x.Purpose).FirstOrDefaultAsync(ct);
                return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(raced, racedPurpose));
            }
            // (iii) What remains is the per-invoice pending index: another payment for
            // this invoice reached PendingReview first.
            return Fail<ManualPaymentDto>("subscription.payment_pending", "A payment was submitted concurrently for this invoice.", 409);
        }
        // Plan/billing Phase 4: the payment is committed and waiting
        // — raise the existing platform ManualPaymentSubmitted kind
        // through the composition bridge so the review queue is not
        // discovered by polling alone. Post-commit and best-effort:
        // the notifier contract is non-throwing and dedupes per
        // payment id (a replay raises the same key harmlessly), and
        // delivery stays behind the born-dark push flag/custody —
        // this records the event, never claims a phone was reached.
        // Only a payment still awaiting review raises; a replay of a
        // decided payment must not re-alert the operator.
        if (submitted.IsSuccess
            && submitted.Value!.Status == ManualPaymentStatus.PendingReview
            && _paymentSubmittedNotifier is not null)
        {
            try
            {
                await _paymentSubmittedNotifier.NotifyPaymentSubmittedAsync(
                    tenantId, submitted.Value.Id, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    "Payment-submitted notification raise failed for payment {PaymentId}.",
                    submitted.Value.Id);
            }
        }
        return submitted;
    }

    /// <summary>IPaymentProofReferenceReader (plan/billing Phase 4):
    /// the host media delete guard. Cross-checks only this tenant's
    /// own payments (the proof URL is tenant-scoped by shape); a
    /// decided payment's proof and a never-submitted upload answer
    /// false and stay deletable.</summary>
    public async Task<bool> IsProofAwaitingReviewAsync(Guid tenantId, string proofUrl,
        CancellationToken ct = default)
    {
        // Media lifecycle RLS review: narrow system scope around
        // ONLY this read, matching the catalog/store reference
        // seams. The explicit TenantId predicate remains the
        // isolation boundary; without the scope, a caller whose
        // ambient RLS tenant differs from the explicit tenant (or a
        // platform-context caller) would silently read zero rows
        // and the delete guard would guess "unreferenced".
        using var _ = _rls?.EnterSystem();
        return await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.ProofUrl == proofUrl
                && x.Status == ManualPaymentStatus.PendingReview, ct);
    }

    /// <summary>Media lifecycle: every proof attached to a payment of
    /// this tenant, labelled by review state — a decided payment's
    /// proof is still a reference (deleting it would dangle the
    /// payment record), never-submitted uploads have no row here.</summary>
    public async Task<IReadOnlyList<ProofMediaReference>> ListProofMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        // Narrow system scope for this read only (see
        // IsProofAwaitingReviewAsync): the explicit TenantId
        // predicate is kept and remains the isolation boundary.
        using var _ = _rls?.EnterSystem();
        var rows = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProofUrl != null && x.ProofUrl != "")
            .Select(x => new { x.ProofUrl, x.Status })
            .ToListAsync(ct);
        return rows.Select(x => new ProofMediaReference(x.ProofUrl!,
            x.Status == ManualPaymentStatus.PendingReview
                ? "Payment receipt (being checked)"
                : "Payment receipt")).ToArray();
    }

    public async Task<SubscriptionResult<ManualPaymentDto>> WithdrawPaymentAsync(Guid paymentId, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<ManualPaymentDto>(SubscriptionPermissionNames.SubmitPayment, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<ManualPaymentDto>("tenant.required", "A resolved tenant is required.", 400);
        return await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            var payment = await _db.Payments.FirstOrDefaultAsync(x => x.Id == paymentId && x.TenantId == tenantId, innerCt);
            if (payment is null) return Fail<ManualPaymentDto>("subscription.payment_not_found", "Payment was not found.", 404);
            var purpose = await _db.Invoices.AsNoTracking()
                .Where(x => x.Id == payment.InvoiceId && x.TenantId == tenantId)
                .Select(x => x.Purpose).FirstOrDefaultAsync(innerCt);
            if (payment.Status == ManualPaymentStatus.Withdrawn)
                return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(payment, purpose));
            if (payment.Status != ManualPaymentStatus.PendingReview)
                return Fail<ManualPaymentDto>("subscription.payment_reviewed", "Only a payment awaiting review can be withdrawn.", 409);
            payment.Status = ManualPaymentStatus.Withdrawn;
            payment.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(tenantId, "payment.withdrawn", "payment", payment.Id, null, innerCt);
            return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(payment, purpose));
        }, ct);
    }

    public async Task<SubscriptionResult<OperationsEntitledDto>> GetOperationsEntitledAsync(CancellationToken ct = default)
    {
        // G-08: any authenticated tenant member; endpoint requires tenant
        // membership, service requires actor + resolved tenant. No billing facts.
        if (!IsSystemCall && ActorId is null)
            return Fail<OperationsEntitledDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (CurrentTenantId is not { } tenantId) return Fail<OperationsEntitledDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await CurrentSubscriptions().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null)
            return SubscriptionResult<OperationsEntitledDto>.Success(new OperationsEntitledDto(false, null,
                "no_subscription", "Your shop plan setup is not finished yet. Check Plan & bills or contact support."));
        var effective = EffectiveStatusOf(row, UtcNow);
        // Policy 2027-01-01 (reader twin): a pending plan change
        // never restricts the current plan. No-active-plan,
        // expired and grace states stay distinct below.
        var entitled = effective is SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue
            && row.StartsAtUtc <= UtcNow && (row.CancelAtUtc is null || row.CancelAtUtc > UtcNow);
        // PastDue entitled only inside grace: EffectiveStatusOf already maps
        // past-grace Active/Trialing/PastDue to Expired.
        return SubscriptionResult<OperationsEntitledDto>.Success(new OperationsEntitledDto(entitled, effective,
            entitled ? "entitled" : "not_entitled",
            entitled ? "Plan features are available."
                : "Plan features are unavailable. Ask the owner to check Plan & bills."));
    }

    public async Task<SubscriptionResult<ManualPaymentDto>> VerifyPaymentAsync(Guid paymentId, bool approve,
        VerifyManualPaymentRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<ManualPaymentDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // B8: a REJECTION must carry a reason. The reason is tenant-visible
        // (D-037 RejectionReason — the tenant reads it to correct and
        // resubmit), the shipped UI already requires it, and a reasonless
        // rejection is unactionable for the tenant and unauditable for the
        // platform. Approval keeps the reason optional (an internal note).
        // Checked before any state is touched, after the permission gate.
        if (!approve && CleanReason(request.Reason) is null)
            return Fail<ManualPaymentDto>("subscription.validation",
                "A reason is required when rejecting a payment. The tenant sees this reason, so tell them what to fix.");
        // Shape validation point (VerifyManualPaymentRequestValidator is rule-free by
        // design: the reason is cleaned by CleanReason, never shape-rejected).
        if (await FirstValidationErrorAsync(_verifyManualPaymentValidator, request, ct) is { } validation)
            return Fail<ManualPaymentDto>("subscription.validation", validation);
        // R-25: the transaction must run inside the execution strategy — a bare
        // BeginTransactionAsync outside it throws under a retrying strategy
        // (EnableRetryOnFailure) and can never be replayed as one unit of work.
        // Same wrap as ExecuteWithAdvisoryLockAsync in SubscriptionService.
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var payment = await _db.Payments.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == paymentId, ct);
            if (payment is null) return Fail<ManualPaymentDto>("subscription.payment_not_found", "Payment was not found.", 404);
            // Idempotent replay: repeating the SAME decision returns
            // the recorded outcome without re-settling, re-auditing
            // or re-alerting (a double-tap / retried request can
            // never double-activate or double-credit). The opposite
            // decision on a reviewed payment still conflicts.
            if ((approve && payment.Status == ManualPaymentStatus.Approved)
                || (!approve && payment.Status == ManualPaymentStatus.Rejected))
            {
                var purpose = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Id == payment.InvoiceId)
                    .Select(x => x.Purpose).FirstOrDefaultAsync(ct);
                return SubscriptionResult<ManualPaymentDto>.Success(
                    ToPaymentDto(payment, purpose, includeVerifier: true));
            }
            if (payment.Status != ManualPaymentStatus.PendingReview)
                return Fail<ManualPaymentDto>("subscription.payment_reviewed", "Payment has already been reviewed.", 409);
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var invoice = await _db.Invoices.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == payment.InvoiceId && x.TenantId == payment.TenantId, ct);
            if (invoice is null) return Fail<ManualPaymentDto>("subscription.invoice_not_found", "Payment invoice was not found.", 409);
            payment.Status = approve ? ManualPaymentStatus.Approved : ManualPaymentStatus.Rejected;
            payment.VerifiedAtUtc = UtcNow; payment.VerifiedBy = ActorId; payment.VerificationReason = CleanReason(request.Reason);
            // The tenant-visible rejection reason (D-037): set from the operator's reason on
            // rejection so the tenant can correct the resubmission; an approval clears it,
            // so a payment that ends Approved never carries a stale rejection explanation.
            payment.RejectionReason = approve ? null : CleanReason(request.Reason);
            payment.ConcurrencyStamp = Guid.NewGuid();
            if (approve)
            {
                var failure = await SettleApprovedPaymentAsync(payment, invoice, ct);
                if (failure is not null)
                {
                    // Refused settlement: the payment stays waiting.
                    // Clear staged mutations so a later save on this
                    // context can never commit the refused approval.
                    _db.ChangeTracker.Clear();
                    return failure;
                }
            }
            // MVP-15: decision reaches the tenant inbox in the same tx.
            await StageInboxAlertAsync(payment.TenantId,
                approve ? SubscriptionAlertKind.PaymentApproved : SubscriptionAlertKind.PaymentRejected,
                await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Id == invoice.SubscriptionId)
                    .Select(x => x.PlanNameSnapshot).FirstOrDefaultAsync(ct) ?? string.Empty,
                invoice.Id, invoice.Number,
                payment.Amount, payment.Currency, invoice.PeriodStartUtc, invoice.PeriodEndUtc,
                $"payment-decision:{payment.Id:N}", ct);
            // A rejected upgrade payment never activates the
            // upgrade; the pending request stands (current plan
            // working normally) until a corrected payment is
            // verified, the owner cancels, or renewal expires it.
            var upgradeBill = !approve && invoice.Purpose == "PlanChange"
                && await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(x => x.Id == invoice.SubscriptionId
                        && x.PendingChangeKind == PendingChangeKinds.Upgrade, ct);
            await AddAuditAsync(payment.TenantId, approve ? "payment.approved" : "payment.rejected", "payment", payment.Id,
                upgradeBill
                    ? $"Upgrade payment rejected (ask for corrected details); upgrade did not take effect and the request stays pending on the current plan. {request.Reason}"
                    : request.Reason, ct);
            try
            {
                await _db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                // Corrects the record when a staged settlement line was already emitted
                // inside the rolled-back transaction (D-060).
                _logger?.LogWarning("Payment review for payment {PaymentId} rolled back: the payment or invoice changed concurrently.", paymentId);
                return Fail<ManualPaymentDto>("subscription.payment_reviewed", "Payment or invoice changed concurrently; reload before reviewing again.", 409);
            }
            // The review decision (D-060): an approval's outcome is logged by the
            // settlement itself; a rejection is logged here, after the commit, as the
            // operator decision it is. Ids and amount only — never the payment
            // reference or the operator's free-text reason.
            if (!approve)
                _logger?.LogInformation("Payment {PaymentId} for tenant {TenantId} rejected at review ({Amount} {Currency}).",
                    payment.Id, payment.TenantId, payment.Amount, payment.Currency);
            // D-101: an approval settled the payment above (SettleApprovedPaymentAsync)
            // and the transaction has now committed, so the tenant's entitlement
            // change is signalled here — at the commit point of this path. The cash
            // path signals at its own commit point in RecordCashPaymentAsync; the
            // two paths share the settlement operation but own separate transactions,
            // so each signals exactly once, post-commit. A rejection settles nothing
            // and changes no entitlement, so it does not signal.
            // BILL-07 purpose contract (§8.2): commission settlement
            // changes no entitlement, so it never signals.
            if (approve && InvoicePurposes.IsSubscriptionPurpose(invoice.Purpose))
                NotifyEntitlementChanged(payment.TenantId);
            return SubscriptionResult<ManualPaymentDto>.Success(
                ToPaymentDto(payment, invoice.Purpose, includeVerifier: true));
        });
    }

    // Cash received in person is recorded by the platform operator (D-029). The recording
    // logic lives in SubscriptionPaymentRecorder. Subscription billing stays
    // in Subscription (D-149); CoreKit.Payments owns customer COD only. This
    // delegation only injects the shared
    // settlement operation so recorded cash settles exactly like an approved submission.
    public async Task<SubscriptionResult<ManualPaymentDto>> RecordCashPaymentAsync(Guid tenantId,
        RecordCashPaymentRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<ManualPaymentDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        var result = await new SubscriptionPaymentRecorder(_db, _http, _time, _recordCashPaymentValidator)
            .RecordCashPaymentAsync(tenantId, request, SettleApprovedPaymentAsync, ct);
        // Cash recording outcome (D-060), logged at this service seam because the
        // recorder is a logger-less internal helper: success after its commit, or
        // the failure's code when the recording was refused. The settlement's own
        // success/failure lines are emitted inside SettleApprovedPaymentAsync.
        // D-101: the recorder commits before returning success, so this is this
        // path's post-commit signal point (see VerifyPaymentAsync for the other).
        if (result.IsSuccess)
        {
            // BILL-07 purpose contract (§8.2): commission cash settles
            // the bill only; no entitlement signal.
            if (InvoicePurposes.IsSubscriptionPurpose(result.Value!.Purpose))
                NotifyEntitlementChanged(tenantId);
            _logger?.LogInformation("Cash payment {PaymentId} recorded for tenant {TenantId} against invoice {InvoiceId}: {Amount} {Currency}.",
                result.Value!.Id, tenantId, result.Value.InvoiceId, result.Value.Amount, result.Value.Currency);
        }
        else
            _logger?.LogWarning("Cash payment recording for tenant {TenantId} against invoice {InvoiceId} failed: {ErrorCode}.",
                tenantId, request.InvoiceId, result.Failure?.Code);
        return result;
    }

    // The one settlement path for an approved payment, shared by operator verification of a
    // tenant-submitted payment and by an operator recording cash received in person (D-029);
    // any future entry path must settle through here too, so the balance re-check,
    // the IND-05 stale-period guard, the D-025/F-03 plan-change timing and the cancellation
    // rules can never diverge between entry paths. Assumes the caller owns the transaction
    // and persists; returns a failure result, or null when the payment settled. The D-101
    // entitlement-change signal is likewise the caller's to raise, at its own commit point
    // after this returns null (VerifyPaymentAsync and RecordCashPaymentAsync today; a
    // future entry path must do the same) — settlement itself never signals, because
    // inside the caller's transaction the change has not committed yet.
    private async Task<SubscriptionResult<ManualPaymentDto>?> SettleApprovedPaymentAsync(
        ManualPayment payment, SubscriptionInvoice invoice, CancellationToken ct)
    {
        var subscriptionPurposeEarly = InvoicePurposes.IsSubscriptionPurpose(invoice.Purpose);
        TenantSubscription? earlySubscription = null;
        if (subscriptionPurposeEarly && invoice.Purpose == "PlanChange")
        {
            earlySubscription = await _db.Subscriptions.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == invoice.SubscriptionId
                    && x.TenantId == invoice.TenantId, ct);
            // Legacy full-price upgrade bill reprices to the
            // prorated difference before any allocation, so this
            // payment never charges the full target price.
            if (earlySubscription is not null)
                await NormalizeLegacyUpgradeBillAsync(earlySubscription, invoice, ct);
        }
        var outstanding = invoice.Total - invoice.Paid;
        // Already-settled bill: the whole payment is excess
        // credit only — held for the next bill, never a generic
        // activation/period move over a bill that already
        // settled (e.g. credit or a reprice settled it while
        // this payment awaited review).
        if (invoice.Status == InvoiceStatus.Paid && invoice.Paid >= invoice.Total)
        {
            StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                MoneyCorrectionKind.OverpaymentCredit, payment.Amount, payment.Currency, 0,
                "This bill was already settled, so the payment is held as credit for the next bill (or refundable).",
                InvoiceFacts(invoice),
                InvoiceFacts(invoice)
                    + $"; {payment.Amount:0.00} {payment.Currency} held as tenant credit");
            await AddAuditAsync(payment.TenantId, "payment.overpayment_credit", "payment", payment.Id,
                "Payment on an already-settled bill recorded as tenant credit; the subscription was not changed.", ct);
            await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
            return null;
        }
        if (invoice.Status is not (InvoiceStatus.Issued or InvoiceStatus.Overdue) || outstanding <= 0m)
        {
            _logger?.LogWarning(
                "Payment {PaymentId} could not settle invoice {InvoiceId} for tenant {TenantId}: invoice balance changed (status {InvoiceStatus}, outstanding {Outstanding}, payment amount {Amount}).",
                payment.Id, invoice.Id, payment.TenantId, invoice.Status, outstanding, payment.Amount);
            return Fail<ManualPaymentDto>("subscription.invoice_balance_changed",
                "This bill has nothing still owed, so the payment cannot be added to it. Reject it with the reason, or void it.", 409);
        }
        // MVP-05 partial/overpayment: exact-amount-only refusal is gone.
        // A smaller payment settles part of the bill (subscription does
        // NOT activate until the bill is fully settled); a larger one
        // settles the bill and the excess is recorded as tenant credit
        // on the correction ledger — never silently swallowed. The
        // credit is purpose-agnostic tenant money (cross-purpose by
        // design, preserved Phase 4): see ApplyCreditBalanceAsync.
        var allocated = Math.Min(payment.Amount, outstanding);
        var excess = payment.Amount - allocated;
        // BILL-07 purpose contract (BILL-02 §8.2, P0-1): only
        // Initial/Renewal/PlanChange settlement may touch the
        // subscription. A commission invoice (and any unknown
        // purpose, fail-closed) settles invoice/payment/credit only
        // and is settleable in EVERY subscription state — Trial,
        // Active, PastDue/grace, Suspended, Expired, Cancelled — so
        // final commission debt stays collectible without
        // reactivating the shop, truncating an annual period,
        // consuming trial/grace, applying a pending plan change or
        // repricing AgreedPrice to a commission total.
        var subscriptionPurpose = InvoicePurposes.IsSubscriptionPurpose(invoice.Purpose);
        // Full settlement activates the subscription, so its state is
        // checked BEFORE anything is mutated: a refusal here must leave
        // payment and invoice exactly as they were (payment stays
        // waiting), never half-settled in the caller's context.
        TenantSubscription? subscription = earlySubscription;
        if (subscriptionPurpose && invoice.Paid + allocated >= invoice.Total)
        {
            // Platform/system operation: cross-tenant by design (permission-guarded).
            subscription ??= await _db.Subscriptions.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == invoice.SubscriptionId && x.TenantId == invoice.TenantId, ct);
            if (subscription is null)
            {
                _logger?.LogWarning("Payment {PaymentId} could not settle invoice {InvoiceId} for tenant {TenantId}: the invoice's subscription was not found.",
                    payment.Id, invoice.Id, payment.TenantId);
                return Fail<ManualPaymentDto>("subscription.subscription_not_found", "Invoice subscription was not found.", 409);
            }
            if (subscription.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Suspended)
            {
                _logger?.LogWarning("Payment {PaymentId} could not settle invoice {InvoiceId} for tenant {TenantId}: subscription {SubscriptionId} is {SubscriptionStatus}.",
                    payment.Id, invoice.Id, payment.TenantId, subscription.Id, subscription.Status);
                return Fail<ManualPaymentDto>("subscription.payment_not_allowed", "This subscription is suspended or cancelled, so the payment cannot activate it yet. Reactivate the subscription first — the payment stays waiting and can be verified after that.", 409);
            }
        }
        invoice.Paid += allocated;
        invoice.Status = invoice.Paid == invoice.Total ? InvoiceStatus.Paid : InvoiceStatus.Issued;
        invoice.ConcurrencyStamp = Guid.NewGuid();
        if (excess > 0m)
        {
            StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                MoneyCorrectionKind.OverpaymentCredit, excess, payment.Currency, 0,
                "Overpayment: tenant paid more than the bill; the extra is held as credit for the next bill (or refundable).",
                InvoiceFacts(invoice) + $" before this payment settled {allocated:0.00}",
                InvoiceFacts(invoice) + $"; extra {excess:0.00} {payment.Currency} held as tenant credit for the next bill");
            await AddAuditAsync(payment.TenantId, "payment.overpayment_credit", "payment", payment.Id,
                "Excess over the invoice total recorded as tenant credit.", ct);
        }
        if (invoice.Paid < invoice.Total)
        {
            await AddAuditAsync(payment.TenantId, "invoice.partially_paid", "invoice", invoice.Id,
                $"Partial payment: {invoice.Paid:0.00} of {invoice.Total:0.00} {invoice.Currency} settled; "
                + $"{invoice.Total - invoice.Paid:0.00} still owed."
                + (subscriptionPurpose
                    ? " Subscription activates when the bill is fully settled."
                    : " This is a commission bill; the subscription itself is not changed."), ct);
            _logger?.LogInformation(
                "Payment {PaymentId} partially settled invoice {InvoiceId} for tenant {TenantId}: {Paid} of {Total} {Currency}; subscription not activated yet.",
                payment.Id, invoice.Id, payment.TenantId, invoice.Paid, invoice.Total, invoice.Currency);
            return null;
        }
        if (!subscriptionPurpose)
        {
            // Commission full settlement: invoice/payment/credit only.
            // No status/period/trial/grace/cancellation/pending-change/
            // agreed-price/plan-version mutation, no PlanActive alert,
            // no renewal generation; callers likewise skip the
            // entitlement signal for this purpose.
            await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
            await AddAuditAsync(payment.TenantId, "invoice.settled", "invoice", invoice.Id,
                "Commission bill settled; the subscription itself was not changed.", ct);
            _logger?.LogInformation(
                "Payment {PaymentId} settled commission invoice {InvoiceId} for tenant {TenantId}: {Amount} {Currency} applied; subscription unchanged by purpose contract.",
                payment.Id, invoice.Id, payment.TenantId, payment.Amount, payment.Currency);
            return null;
        }
        // Subscription was loaded and state-checked above, before mutation.
        subscription ??= await _db.Subscriptions.IgnoreQueryFilters().FirstAsync(x => x.Id == invoice.SubscriptionId && x.TenantId == invoice.TenantId, ct);
        // Approving a payment settles the invoice, but it must not rewrite history (IND-05):
        // an invoice whose period already ended before the current period started is stale —
        // it is marked paid and changes nothing about the subscription's current period.
        var isStalePeriod = subscription.CurrentPeriodStartsAtUtc is { } currentStart
            && invoice.PeriodEndUtc <= currentStart;
        // Upgrade: verified payment of the full prorated
        // difference is the effective moment. Apply the target
        // snapshot at its full price, preserve period/renewal
        // date. (Renewal expiry normally withdraws an unpaid
        // upgrade first; a bill settled in the same instant the
        // sweep runs still buys the upgrade it paid for.)
        // P1-2: ConvertedToCredit is also "handled" — the target
        // was unavailable, the money is held as credit, the pending
        // change cleared; generic settlement (period move, trial
        // conversion, PlanActive) must not run over it.
        var upgradeOutcome = invoice.Purpose == "PlanChange"
            && subscription.PendingChangeKind == PendingChangeKinds.Upgrade
            && (subscription.PendingChangeRequestedAtUtc is not { } upgradeRequestedAt
                || invoice.IssuedAtUtc >= upgradeRequestedAt)
            ? await ApplyPendingUpgradeAsync(subscription, invoice, payment.Id, ct)
            : PendingUpgradeOutcome.NotPending;
        var upgradeApplied = upgradeOutcome == PendingUpgradeOutcome.Applied;
        var upgradeConverted = upgradeOutcome == PendingUpgradeOutcome.ConvertedToCredit;
        // Early-paid future period (incl. a downgrade-priced
        // renewal): the bill stands Paid, but the plan change,
        // entitlements and period move wait until that period
        // starts — paying early never downgrades early.
        var isFuturePeriod = invoice.PeriodStartUtc > UtcNow
            && upgradeOutcome == PendingUpgradeOutcome.NotPending
            && subscription.PendingPlanVersionId is not null
            && subscription.PendingChangeKind != PendingChangeKinds.Upgrade
            && subscription.PendingChangeAtUtc is { } futureChangeAt
            && invoice.PeriodStartUtc >= futureChangeAt;
        if (!isStalePeriod && !isFuturePeriod && !upgradeApplied && !upgradeConverted)
        {
            // A settlement that advances the period past a
            // pending upgrade expires that upgrade first: its
            // verified part-payment becomes held credit and the
            // markers clear, instead of the upgrade lingering
            // into (or applying over) the new period at a stale
            // prorated price.
            var upgradeBillEnd = subscription.PendingChangeKind == PendingChangeKinds.Upgrade
                ? (await ScopedPlanChangeBillsAsync(subscription, ct))
                    .Select(x => (DateTime?)x.PeriodEndUtc).Max()
                : null;
            if (subscription.PendingChangeKind == PendingChangeKinds.Upgrade
                && upgradeBillEnd is { } billEnd
                && invoice.PeriodStartUtc >= billEnd
                && !(invoice.Purpose == "PlanChange"
                    && (subscription.PendingChangeRequestedAtUtc is not { } reqAt
                        || invoice.IssuedAtUtc >= reqAt)))
                await ExpirePendingUpgradeAsync(subscription,
                    "subscription.plan_change_expired",
                    "Pending upgrade expired because the renewal bill was settled and the period advanced; "
                    + "request the upgrade again on the new period if still wanted.", ct);
            // Captured before the plan-change block below can clear it: the same-plan
            // version move further down must not run in a settlement that carried a
            // scheduled change, whether or not that change applied.
            var hadPendingChange = subscription.PendingPlanVersionId is not null;
            // A scheduled plan change applies when the settled invoice's period reaches the
            // change's effective date — the tenant stays on the old plan until then (D-025).
            // The invoice must also have been issued at or after the change was requested:
            // an invoice issued earlier was priced from the old plan, so settling it must
            // not apply the change at the old price (F-03) — the change stays pending and
            // applies from the next newly priced invoice instead. A missing request time
            // (a change already in flight before it was recorded) keeps the old behaviour.
            if (subscription.PendingPlanVersionId is { } pendingId
                && subscription.PendingChangeAtUtc is { } changeAt && invoice.PeriodStartUtc >= changeAt
                && (subscription.PendingChangeRequestedAtUtc is not { } requestedAt || invoice.IssuedAtUtc >= requestedAt))
            {
                var pending = await _db.PlanVersions.Include(x => x.Plan)
                    .FirstOrDefaultAsync(x => x.Id == pendingId, ct);
                // M-4: usage may have grown since the change was scheduled.
                // If it now exceeds the pending plan, the payment still
                // settles (money verified) but the change stays pending
                // until usage is reduced — never strand the tenant.
                // D-175: a scheduled downgrade applies at its date
                // even when usage is over the new limits — resources
                // are never auto-deleted; additions over the limits
                // are refused by the limit gates from here on.
                if (pending is not null && pending.Status == PlanStatus.Published
                    && pending.Plan.Status is PlanStatus.Published or PlanStatus.Inactive)
                {
                    subscription.PlanVersionId = pending.Id; subscription.PlanId = pending.PlanId;
                    subscription.PlanVersionNumber = pending.VersionNumber; subscription.PlanNameSnapshot = pending.Name;
                    subscription.BillingCycle = subscription.PendingBillingCycle ?? subscription.BillingCycle;
                    subscription.AgreedPrice = invoice.Total; subscription.Currency = pending.Currency;
                    subscription.GracePeriodDays = pending.GracePeriodDays;
                    subscription.PendingPlanVersionId = null; subscription.PendingBillingCycle = null;
                    subscription.PendingChangeAtUtc = null; subscription.PendingChangeRequestedAtUtc = null; subscription.PendingChangeKind = null;
                    await SupersedeAgreementForPlanChangeAsync(subscription, pending.Id, pending.PlanId, ct);
                    _logger?.LogInformation("Subscription {SubscriptionId} of tenant {TenantId} moved to plan version {PlanVersionNumber} by settlement of payment {PaymentId} (scheduled plan change applied).",
                        subscription.Id, payment.TenantId, pending.VersionNumber, payment.Id);
                    await AddAuditAsync(payment.TenantId, "subscription.plan_changed", "subscription", subscription.Id, null, ct);
                }
            }
            // Same-plan renewal terms (D-042): when no plan change was scheduled and the
            // settled invoice is the renewal invoice for the period it opens (its start
            // is the current period's end — an initial or trial invoice, whose period
            // starts inside the current period, never qualifies), the row moves to the
            // plan's current terms here, exactly as the lifecycle rollover would move
            // it. Without this, a tenant who renews through RenewAsync and pays before
            // the worker runs would sit on the old version for a whole extra cycle
            // despite having paid the current price; if the lifecycle already moved the
            // row, the version check makes this a no-op. The invoice total is the guard:
            // the move applies only when the invoice was actually priced from the newest
            // version — or, for a custom agreement, at its negotiated price — so an
            // invoice priced under older terms (e.g. issued before this rule, or before
            // a newer version was published) settles for its own amount and leaves the
            // row's terms to the lifecycle at the next boundary. A custom agreement
            // keeps its negotiated price and currency; the version identity and the
            // plan's default grace move, mirroring the lifecycle's re-snapshot.
            if (!hadPendingChange && invoice.Purpose == "Renewal"
                && subscription.CurrentPeriodEndsAtUtc is { } periodEnd && invoice.PeriodStartUtc >= periodEnd)
            {
                var newest = await NewestPublishedVersionAsync(subscription.PlanId, ct, allowPausedPlan: true);
                if (newest is not null)
                {
                    // Fix cycle 1 (P1-1): the expected renewal total is
                    // the shared renewal-price determination, checked
                    // even when the version does not move — settling a
                    // catalogue-priced renewal after an agreement ended
                    // (or expired / follows catalogue) must move the
                    // row's price to catalogue too, not leave the old
                    // agreed price standing for the next cycle.
                    var (expectedTotal, expectedCurrency, _) =
                        await ResolveRenewalPriceAsync(subscription, newest, ct);
                    // ENT same-plan re-snapshot guard (lifecycle twin):
                    // never move onto a version that cuts entitlements
                    // below current usage; settlement still completes.
                    var resnapshotBlock = newest.Id != subscription.PlanVersionId
                            && invoice.Total == expectedTotal
                        ? await PendingDowngradeBlockAsync(subscription, newest.Id, ct) : null;
                    if (resnapshotBlock is not null)
                    {
                        _logger?.LogWarning(
                            "Same-plan re-snapshot for tenant {TenantId} held at settlement: {Block}",
                            payment.TenantId, resnapshotBlock);
                        await AddAuditAsync(payment.TenantId, "subscription.plan_change_blocked",
                            "subscription", subscription.Id, resnapshotBlock, ct);
                    }
                    else if (invoice.Total == expectedTotal)
                    {
                        var movedVersion = newest.Id != subscription.PlanVersionId;
                        if (movedVersion)
                        {
                            subscription.PlanVersionId = newest.Id; subscription.PlanId = newest.PlanId;
                            subscription.PlanVersionNumber = newest.VersionNumber; subscription.PlanNameSnapshot = newest.Name;
                            subscription.GracePeriodDays = newest.GracePeriodDays;
                        }
                        subscription.AgreedPrice = expectedTotal; subscription.Currency = expectedCurrency;
                        if (movedVersion)
                            _logger?.LogInformation("Subscription {SubscriptionId} of tenant {TenantId} re-snapshotted to plan version {PlanVersionNumber} at settlement of payment {PaymentId} (renewal terms, D-042).",
                                subscription.Id, payment.TenantId, newest.VersionNumber, payment.Id);
                    }
                }
            }
            // Consume-once (D-041, owner's decision after the independent review): a
            // payment that settles a PAST-DUE subscription ends the grace episode that
            // used the platform extension, so the accumulated days are spent and reset.
            // The reset is conditioned on the previous status on purpose: a payment that
            // settles while the subscription is Active (an on-time renewal) never entered
            // grace and must leave a banked grant untouched for its first episode.
            var wasPastDue = subscription.Status == SubscriptionStatus.PastDue;
            subscription.Status = SubscriptionStatus.Active; subscription.CurrentPeriodStartsAtUtc = invoice.PeriodStartUtc;
            subscription.CurrentPeriodEndsAtUtc = invoice.PeriodEndUtc;
            // P1-3: freeze durable trial end at conversion (earlier
            // of scheduled end and converting instant); renewals
            // after this never move it.
            if (subscription.TrialStartedAtUtc is { } trialStart)
                subscription.TrialEndedAtUtc = FreezeTrialEnd(
                    subscription.TrialEndedAtUtc ?? subscription.TrialEndsAtUtc,
                    invoice.PeriodStartUtc > trialStart
                        ? invoice.PeriodStartUtc : UtcNow,
                    trialStart);
            subscription.TrialEndsAtUtc = null;
            subscription.GraceEndsAtUtc = null;
            if (wasPastDue) subscription.GraceExtensionDays = 0;
            // A scheduled cancellation is revoked only by a payment that covers a period
            // starting at or after the cancellation date; older payments leave it in place.
            if (subscription.CancelAtUtc is { } cancelAt && invoice.PeriodStartUtc >= cancelAt)
            {
                subscription.CancelAtUtc = null; subscription.CancelledAtUtc = null;
            }
        }
        subscription.ConcurrencyStamp = Guid.NewGuid();
        // B5: paying the invoice resolves its portal alerts — the tenant no
        // longer owes what they announced, so they stop counting as unread.
        await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
        // P1-2 converted upgrade: nothing activated and the bill
        // voided into held credit — no PlanActive alert and no
        // settled/activated audits (the conversion audited itself).
        if (!upgradeConverted && isFuturePeriod)
        {
            await AddAuditAsync(payment.TenantId, "invoice.settled", "invoice", invoice.Id,
                "Settled early for a future period; the plan and period change when that period starts.", ct);
        }
        else if (!upgradeConverted)
        {
            // MVP-15: plan-active inbox row (deduped per invoice settlement).
            await StageInboxAlertAsync(payment.TenantId, SubscriptionAlertKind.PlanActive,
                subscription.PlanNameSnapshot, invoice.Id, invoice.Number, 0m, invoice.Currency,
                invoice.PeriodStartUtc, invoice.PeriodEndUtc,
                $"plan-active:{invoice.Id:N}", ct);
            await AddAuditAsync(payment.TenantId, "invoice.settled", "invoice", invoice.Id, null, ct);
            await AddAuditAsync(payment.TenantId, "subscription.payment_activated", "subscription", subscription.Id, null, ct);
        }
        // The settlement record (D-060): ids, amount and the resulting subscription
        // state — the line an operator searches for when a tenant reports a payment
        // that did not activate. The payer reference and remarks are deliberately
        // absent (they live in the payment row and the audit trail, not the log).
        _logger?.LogInformation(
            "Payment {PaymentId} settled invoice {InvoiceId} for tenant {TenantId}: {Amount} {Currency} applied; subscription {SubscriptionId} status is {SubscriptionStatus} (stale period: {IsStalePeriod}).",
            payment.Id, invoice.Id, payment.TenantId, payment.Amount, payment.Currency,
            subscription.Id, subscription.Status, isStalePeriod);
        return null;
    }

    public async Task<SubscriptionPage<ManualPaymentDto>> ListPendingPaymentsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<ManualPaymentDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The operator review queue spans every tenant, so all three sets bypass the filter.
        var query = _db.Payments.IgnoreQueryFilters().AsNoTracking().Where(x => x.Status == ManualPaymentStatus.PendingReview);
        var total = await query.CountAsync(ct);
        // The review queue must identify whose payment it is (G-1): tenant id, invoice
        // number and the plan name snapshot travel with every pending payment.
        var items = await (from p in query
                           join i in _db.Invoices.IgnoreQueryFilters().AsNoTracking() on p.InvoiceId equals i.Id
                           join s in _db.Subscriptions.IgnoreQueryFilters().AsNoTracking() on i.SubscriptionId equals s.Id
                           orderby p.SubmittedAtUtc
                           select new ManualPaymentDto(p.Id, p.InvoiceId, p.Amount, p.Currency, p.Method, p.Reference,
                               p.PaidAtUtc, p.Status, p.SubmittedAtUtc, p.Remarks, p.Source, p.TenantId, i.Number, s.PlanNameSnapshot, p.RejectionReason, p.ProofUrl,
                               null, s.Status, i.Total, i.Total - i.Paid,
                               // BILL-07 (§8.2): a commission bill is
                               // settleable in every subscription state
                               // and never activates anything — the
                               // suspended/cancelled and activation
                               // wording is subscription-purpose only.
                               // BILL-08 P1-3: non-subscription purposes
                               // (commission or unknown) get the
                               // settles-nothing-subscription wording.
                               !InvoicePurposes.SubscriptionPurposes.Contains(i.Purpose)
                                   ? (i.Status == InvoiceStatus.Void
                                       ? "This bill was cancelled — reject or void this payment with the reason."
                                       : p.Amount < i.Total - i.Paid
                                           ? "Part payment on a commission bill: verifying settles part of it; the rest stays owed. The subscription itself is not changed."
                                           : p.Amount > i.Total - i.Paid
                                               ? "More than the commission bill: verifying settles it and records the extra as tenant credit for the next bill (or refundable). The subscription itself is not changed."
                                               : "Commission bill: verifying settles it. The subscription itself is not changed, whatever its status.")
                               : (s.Status == SubscriptionStatus.Suspended || s.Status == SubscriptionStatus.Cancelled)
                                   && p.Amount >= i.Total - i.Paid
                                   ? "Subscription is suspended or cancelled — reactivate it first; this payment stays waiting and can be verified after that."
                                   : (s.Status == SubscriptionStatus.Suspended || s.Status == SubscriptionStatus.Cancelled)
                                       ? "Subscription is suspended or cancelled. This part payment can be verified, but activation needs reactivation and full settlement."
                                   : i.Status == InvoiceStatus.Void
                                       ? "This bill was cancelled — reject or void this payment with the reason."
                                       : p.Amount < i.Total - i.Paid
                                           ? "Part payment: verifying settles part of the bill; the rest stays owed and the subscription activates when fully settled."
                                           : p.Amount > i.Total - i.Paid
                                               ? "More than the bill: verifying settles the bill and records the extra as tenant credit for the next bill (or refundable)."
                                               : null,
                               i.Purpose, p.SenderName, p.SenderMobile,
                               p.VerifiedAtUtc, p.VerifiedBy, null, p.VerificationReason))
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);
        return Page(items, page, pageSize, total);
    }

    public async Task<SubscriptionPage<DuePaymentDto>> ListDuePaymentsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<DuePaymentDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var now = UtcNow;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The payments-due report (D-040) answers "who owes what" across every tenant,
        // so the invoice set bypasses the tenant filter. Settled means the Paid status;
        // Void invoices are dead paper and Draft invoices were never issued — neither is
        // money due. Issued/Overdue rows with an outstanding balance are due, including
        // partially paid ones (Paid < Total, also a database check constraint).
        var query = _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue) && x.Paid < x.Total);
        var total = await query.CountAsync(ct);
        // Most overdue first: the earliest due date heads the operator's collection list.
        var rows = await query.OrderBy(x => x.DueAtUtc)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.TenantId, x.Id, x.Number, x.Purpose, x.IssuedAtUtc, x.DueAtUtc, x.Currency, x.Total, x.Paid })
            .ToListAsync(ct);
        var items = rows.Select(x => new DuePaymentDto(x.TenantId, x.Id, x.Number, x.Purpose,
            x.IssuedAtUtc, x.DueAtUtc, x.Currency, x.Total, x.Paid, x.Total - x.Paid,
            x.DueAtUtc < now, x.DueAtUtc < now ? (int)(now - x.DueAtUtc).TotalDays : 0)).ToList();
        return Page(items, page, pageSize, total);
    }

    public async Task<SubscriptionPage<ManualPaymentDto>> ListTenantPaymentsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct)) return Page(Array.Empty<ManualPaymentDto>(), 1, 20, 0);
        if (CurrentTenantId is not { } tenantId) return Page(Array.Empty<ManualPaymentDto>(), 1, 20, 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.Payments.AsNoTracking().Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var items = await (from p in query
                           join i in _db.Invoices.AsNoTracking() on p.InvoiceId equals i.Id
                           orderby p.SubmittedAtUtc descending
                           select new ManualPaymentDto(p.Id, p.InvoiceId, p.Amount, p.Currency, p.Method, p.Reference, p.PaidAtUtc, p.Status, p.SubmittedAtUtc, p.Remarks, p.Source, null, null, null, p.RejectionReason, p.ProofUrl, null, null, null, null, null, i.Purpose, p.SenderName, p.SenderMobile, p.VerifiedAtUtc, null, null, null))
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);
        return Page(items, page, pageSize, total);
    }

    // includeVerifier: platform review responses carry who decided
    // and their note; tenant-facing responses never do.
    private static ManualPaymentDto ToPaymentDto(ManualPayment row, string? purpose = null,
        bool includeVerifier = false)
        => new(row.Id, row.InvoiceId, row.Amount, row.Currency, row.Method, row.Reference, row.PaidAtUtc,
            row.Status, row.SubmittedAtUtc, row.Remarks, row.Source, RejectionReason: row.RejectionReason,
            ProofUrl: row.ProofUrl, Purpose: purpose,
            SenderName: row.SenderName, SenderMobile: row.SenderMobile,
            VerifiedAtUtc: row.VerifiedAtUtc,
            VerifiedById: includeVerifier ? row.VerifiedBy : null,
            VerificationReason: includeVerifier ? row.VerificationReason : null);
}
