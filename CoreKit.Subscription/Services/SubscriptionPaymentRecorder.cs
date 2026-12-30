using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Payment recording: how confirmed money enters the subscription-billing
/// ledger. This stays in Subscription (D-149): platform-to-tenant manual
/// billing is cleanly separable from tenant-to-customer COD, which
/// CoreKit.Payments owns. No online payment exists. Settlement is NOT here — the
/// caller injects the one shared settlement operation, so every recording path settles
/// under identical revenue rules.
/// </summary>
internal sealed class SubscriptionPaymentRecorder
{
    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IValidator<RecordCashPaymentRequest> _validator;

    public SubscriptionPaymentRecorder(SubscriptionDbContext db, IHttpContextAccessor http, TimeProvider time,
        IValidator<RecordCashPaymentRequest>? validator = null)
    {
        _db = db; _http = http; _time = time;
        // Optional so direct construction keeps working; the service supplies its
        // registered validator (FluentValidation Stage 4).
        _validator = validator ?? new RecordCashPaymentRequestValidator();
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    private static SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);

    private void AddAudit(Guid? tenantId, string operation, string entityType, Guid entityId, string? reason = null)
    {
        _db.AuditLogs.Add(new SubscriptionAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Operation = operation, EntityType = entityType,
            EntityId = entityId.ToString("N"), ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var clean = reason.Trim();
        return clean.Length <= 500 ? clean : clean[..500];
    }

    private static ManualPaymentDto ToPaymentDto(ManualPayment row)
        => new(row.Id, row.InvoiceId, row.Amount, row.Currency, row.Method, row.Reference, row.PaidAtUtc,
            row.Status, row.SubmittedAtUtc, row.Remarks, row.Source, RejectionReason: row.RejectionReason,
            ProofUrl: row.ProofUrl,
            VerifiedAtUtc: row.VerifiedAtUtc, VerifiedById: row.VerifiedBy,
            VerificationReason: row.VerificationReason);

    // Cash received in person by a platform operator (D-029): the tenant chose the plan,
    // the operator takes the cash against that plan's open invoice and records it here —
    // no tenant-side submission is involved. The payment is created already verified by
    // the acting operator and settles through the same SettleApprovedPaymentAsync path
    // as an approved tenant submission, so the subscription activates in this one action
    // under identical revenue rules.
    public async Task<SubscriptionResult<ManualPaymentDto>> RecordCashPaymentAsync(Guid tenantId,
        RecordCashPaymentRequest request,
        Func<ManualPayment, SubscriptionInvoice, CancellationToken, Task<SubscriptionResult<ManualPaymentDto>?>> settleApprovedPayment,
        CancellationToken ct = default)
    {
        // Shape validation (positive amount) — lifted into
        // RecordCashPaymentRequestValidator; amount-vs-outstanding and the other
        // business checks below stay here under their existing codes.
        var validation = await _validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return SubscriptionResult<ManualPaymentDto>.Fail("subscription.validation",
                validation.Errors[0].ErrorMessage, 400,
                validation.Errors.Select(e => new SubscriptionFieldError(
                    string.IsNullOrWhiteSpace(e.PropertyName) ? ""
                        : char.ToLowerInvariant(e.PropertyName[0]) + e.PropertyName[1..],
                    e.ErrorMessage)).Distinct().Take(50).ToArray());
        // R-25: the transaction must run inside the execution strategy — a bare
        // BeginTransactionAsync outside it throws under a retrying strategy
        // (EnableRetryOnFailure) and can never be replayed as one unit of work.
        // Same wrap as ExecuteWithAdvisoryLockAsync in SubscriptionService.
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var invoice = await _db.Invoices.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == request.InvoiceId && x.TenantId == tenantId, ct);
            if (invoice is null) return Fail<ManualPaymentDto>("subscription.invoice_not_found", "Invoice was not found.", 404);
            var note = string.IsNullOrWhiteSpace(request.Note) ? null
                : request.Note.Trim()[..Math.Min(request.Note.Trim().Length, 1000)];
            // Plan/billing Phase 4 caller idempotency: when the
            // operator client supplies a key, the recording is
            // replayable exactly — partial/over cash included,
            // which amount alone cannot deduplicate (repeat partial
            // cash is legitimately repeatable real money). The
            // stored key is namespaced platform-cash-client- so it
            // can never collide with a tenant submission key (the
            // platform- prefix is reserved tenant-side) or the
            // deterministic per-invoice key below. Same key +
            // different invoice/amount/note conflicts; a voided
            // recording under the key also conflicts (re-recording
            // after a void is new money and needs a new key — never
            // a false success returning the voided row).
            var clientKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? null : $"platform-cash-client-{request.IdempotencyKey.Trim()}";
            if (clientKey is not null)
            {
                var prior = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId
                        && x.IdempotencyKey == clientKey, ct);
                if (prior is not null)
                {
                    if (prior.InvoiceId != request.InvoiceId
                        || prior.Amount != request.Amount || prior.Remarks != note
                        || prior.Status != ManualPaymentStatus.Approved)
                        return Fail<ManualPaymentDto>("subscription.idempotency_conflict",
                            "Idempotency key was already used with different cash recording details. Use a new key to record new cash.", 409);
                    var priorPlanName = await _db.Subscriptions.IgnoreQueryFilters()
                        .Where(x => x.Id == invoice.SubscriptionId)
                        .Select(x => x.PlanNameSnapshot).FirstOrDefaultAsync(ct);
                    return SubscriptionResult<ManualPaymentDto>.Success(
                        ToPaymentDto(prior) with
                        {
                            TenantId = tenantId, InvoiceNumber = invoice.Number,
                            PlanName = priorPlanName, Purpose = invoice.Purpose
                        });
                }
            }
            // Idempotent replay of an exact-full cash recording: the
            // deterministic key below already prevented a duplicate;
            // a retried request now returns the recorded payment
            // instead of an invoice_settled conflict. (Partial/over
            // recordings are legitimately repeatable real money and
            // keep unique keys — no replay is inferred for them.)
            // P2: only an Approved recording replays. A voided cash
            // payment reopened the invoice, so re-recording the same
            // amount is new money that must actually record — never a
            // false success returning the voided row. Re-recordings
            // after a void carry a "-r" generation key (the voided
            // row still holds the deterministic key under the unique
            // index), and those replay the same way.
            var recordedKey = $"platform-cash-{invoice.Id:N}";
            var recordedGenerationPrefix = recordedKey + "-r";
            var recorded = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId
                    && (x.IdempotencyKey == recordedKey
                        || x.IdempotencyKey.StartsWith(recordedGenerationPrefix))
                    && x.Status == ManualPaymentStatus.Approved
                    && x.Amount == request.Amount)
                .OrderByDescending(x => x.SubmittedAtUtc).ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (recorded is not null)
            {
                var recordedPlanName = await _db.Subscriptions.IgnoreQueryFilters()
                    .Where(x => x.Id == invoice.SubscriptionId)
                    .Select(x => x.PlanNameSnapshot).FirstOrDefaultAsync(ct);
                return SubscriptionResult<ManualPaymentDto>.Success(
                    ToPaymentDto(recorded) with
                    {
                        TenantId = tenantId, InvoiceNumber = invoice.Number,
                        PlanName = recordedPlanName, Purpose = invoice.Purpose
                    });
            }
            var outstanding = invoice.Total - invoice.Paid;
            if (invoice.Status is not (InvoiceStatus.Issued or InvoiceStatus.Overdue) || outstanding <= 0m)
                return Fail<ManualPaymentDto>("subscription.invoice_settled", "This invoice has no outstanding balance.", 409);
            // MVP-05: partial and overpayments are recorded truthfully —
            // settlement allocates what is owed, keeps the rest owed
            // (partial) or records the excess as tenant credit (over).
            // A payment the tenant already submitted must be verified or rejected first —
            // recording cash must never silently bypass the review queue.
            // Platform/system operation: cross-tenant by design (permission-guarded).
            if (await _db.Payments.IgnoreQueryFilters().AnyAsync(x => x.InvoiceId == invoice.Id && x.Status == ManualPaymentStatus.PendingReview, ct))
                return Fail<ManualPaymentDto>("subscription.payment_pending", "A payment for this invoice is already awaiting review; verify or reject it before recording cash.", 409);
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var planName = await _db.Subscriptions.IgnoreQueryFilters().Where(x => x.Id == invoice.SubscriptionId)
                .Select(x => x.PlanNameSnapshot).FirstOrDefaultAsync(ct);
            var exactFull = request.Amount == outstanding;
            // P2: the deterministic key may already be held by a
            // voided recording (or an approved one for a different
            // amount after a refund reopened part of the bill). The
            // unique index would refuse the re-recording outright, so
            // it takes a "-r" generation key — and a fresh receipt
            // reference — instead of colliding with the earlier row.
            var deterministicKeyTaken = exactFull && await _db.Payments.IgnoreQueryFilters()
                .AnyAsync(x => x.TenantId == tenantId && x.IdempotencyKey == recordedKey, ct);
            var payment = new ManualPayment
            {
                Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoice.Id,
                // Deterministic per invoice: the (TenantId, IdempotencyKey) unique index turns
                // an accidental second recording for the same invoice into a conflict, never
                // a duplicate payment.
                // Exact full settlement keeps the deterministic key (one
                // recording per invoice); partial/over recordings are
                // legitimately repeatable, so they carry a unique key.
                IdempotencyKey = clientKey ?? (exactFull && !deterministicKeyTaken
                    ? recordedKey
                    : exactFull
                        ? $"{recordedKey}-r{Guid.NewGuid():N}"
                        : $"{recordedKey}-{Guid.NewGuid():N}"),
                Amount = request.Amount, Currency = invoice.Currency, Method = PaymentMethod.Cash.ToString(),
                // The system receipt reference for cash: it embeds the unique invoice number,
                // so the reference-uniqueness rule (SUB-04/D-027(c)) can never collide with a
                // payment for another invoice.
                Reference = exactFull && !deterministicKeyTaken
                    ? $"CASH-{invoice.Number}"
                    : $"CASH-{invoice.Number}-{Guid.NewGuid():N}"[..40],
                PaidAtUtc = UtcNow, Remarks = note,
                Status = ManualPaymentStatus.Approved, Source = PaymentSource.PlatformRecorded,
                SubmittedAtUtc = UtcNow, SubmittedBy = ActorId,
                VerifiedAtUtc = UtcNow, VerifiedBy = ActorId
            };
            _db.Payments.Add(payment);
            var failure = await settleApprovedPayment(payment, invoice, ct);
            if (failure is not null) return failure;
            AddAudit(tenantId, "payment.recorded", "payment", payment.Id, note);
            try
            {
                await _db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return Fail<ManualPaymentDto>("subscription.payment_reviewed", "Payment or invoice changed concurrently; reload before recording again.", 409);
            }
            catch (DbUpdateException ex) when (SubscriptionService.IsUniqueViolation(ex))
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                // Plan/billing Phase 4: the caller-key race — a
                // concurrent identical recording won the unique
                // index; replay/conflict exactly as the pre-check.
                if (clientKey is not null)
                {
                    var raced = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
                        .FirstOrDefaultAsync(x => x.TenantId == tenantId
                            && x.IdempotencyKey == clientKey, ct);
                    if (raced is not null)
                    {
                        if (raced.InvoiceId != request.InvoiceId
                            || raced.Amount != request.Amount || raced.Remarks != note
                            || raced.Status != ManualPaymentStatus.Approved)
                            return Fail<ManualPaymentDto>("subscription.idempotency_conflict",
                                "Idempotency key was already used with different cash recording details. Use a new key to record new cash.", 409);
                        return SubscriptionResult<ManualPaymentDto>.Success(
                            ToPaymentDto(raced) with
                            {
                                TenantId = tenantId, InvoiceNumber = invoice.Number,
                                PlanName = planName, Purpose = invoice.Purpose
                            });
                    }
                }
                return Fail<ManualPaymentDto>("subscription.payment_pending", "A payment was recorded concurrently for this invoice.", 409);
            }
            return SubscriptionResult<ManualPaymentDto>.Success(ToPaymentDto(payment) with
            {
                TenantId = tenantId, InvoiceNumber = invoice.Number, PlanName = planName,
                Purpose = invoice.Purpose
            });
        });
    }
}
