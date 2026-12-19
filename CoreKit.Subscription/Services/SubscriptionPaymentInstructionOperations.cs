using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

// Payment instructions live with the payment surface rather than plan operations
// (D-037): they describe how money reaches the platform for a subscription — the
// operator maintains one row per payment method, and tenants read the active rows
// before submitting a payment. The entity is platform-owned global reference data
// (no TenantId), so reads need no IgnoreQueryFilters; the service guards below are
// what separate the platform's maintenance view from the tenant's active-only view.
public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<PaymentInstructionDto>> UpsertPaymentInstructionAsync(
        UpsertPaymentInstructionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PaymentInstructionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // Instructions exist per controlled method (D-037) — including Cash, whose
        // instructions tell tenants where and how to pay the operator in person.
        if (!TryParsePaymentMethod(request.Method, out var paymentMethod))
            return Fail<PaymentInstructionDto>("subscription.payment_method_not_allowed", "Payment instructions can only be maintained for a known payment method (bank transfer, JazzCash, Easypaisa or cash).");
        // Shape validation (account title ≤160, account number ≤64) — lifted into
        // UpsertPaymentInstructionRequestValidator under the same combined message.
        // It runs after the method-vocabulary check above, exactly where the former
        // manual check stood.
        if (await FirstValidationErrorAsync(_upsertPaymentInstructionValidator, request, ct) is { } validation)
            return Fail<PaymentInstructionDto>("subscription.validation", validation);
        var accountTitle = request.AccountTitle?.Trim(); var accountNumber = request.AccountNumber?.Trim();
        var instructions = string.IsNullOrWhiteSpace(request.Instructions) ? null
            : request.Instructions.Trim()[..Math.Min(request.Instructions.Trim().Length, 2000)];
        var canonicalMethod = paymentMethod.ToString();
        var row = await _db.PaymentInstructions.FirstOrDefaultAsync(x => x.Method == canonicalMethod, ct);
        // MVP-19: audit carries old -> new payout destination.
        var oldFacts = row is null ? "(new)"
            : $"{row.AccountTitle} / {row.AccountNumber} / active={row.Active}";
        if (row is null)
        {
            row = new PaymentInstruction { Id = Guid.NewGuid(), Method = canonicalMethod };
            _db.PaymentInstructions.Add(row);
        }
        // The validator above guarantees non-Cash rows have both fields present and
        // all rows stay within their column limits. Cash may omit them (stored as "").
        row.AccountTitle = accountTitle ?? ""; row.AccountNumber = accountNumber ?? "";
        row.Instructions = instructions; row.Active = request.Active; row.UpdatedAtUtc = UtcNow;
        var auditReason = $"{canonicalMethod}: {oldFacts} -> {row.AccountTitle} / {row.AccountNumber} / active={row.Active}";
        await AddAuditAsync(null, "payment_instruction.upserted", "payment_instruction", row.Id,
            auditReason[..Math.Min(500, auditReason.Length)], ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<PaymentInstructionDto>.Success(ToInstructionDto(row));
    }

    public async Task<IReadOnlyList<PaymentInstructionDto>> ListPaymentInstructionsAsync(CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Array.Empty<PaymentInstructionDto>();
        return await _db.PaymentInstructions.AsNoTracking().OrderBy(x => x.Method)
            .Select(x => new PaymentInstructionDto(x.Id, x.Method, x.AccountTitle, x.AccountNumber, x.Instructions, x.Active, x.UpdatedAtUtc))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PaymentInstructionDto>> ListTenantPaymentInstructionsAsync(CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct))
            return Array.Empty<PaymentInstructionDto>();
        // Tenants see only the methods the platform currently accepts payments through.
        return await _db.PaymentInstructions.AsNoTracking().Where(x => x.Active).OrderBy(x => x.Method)
            .Select(x => new PaymentInstructionDto(x.Id, x.Method, x.AccountTitle, x.AccountNumber, x.Instructions, x.Active, x.UpdatedAtUtc))
            .ToListAsync(ct);
    }

    // D-146C: outright deletion, distinct from hiding (Active=false). Same
    // platform guard and audit discipline as the upsert; the audit entry
    // names the method so the trail stays readable after the row is gone.
    public async Task<SubscriptionResult<bool>> DeletePaymentInstructionAsync(Guid id, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<bool>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        var row = await _db.PaymentInstructions.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Fail<bool>("subscription.not_found", "Payment instruction was not found.", 404);
        _db.PaymentInstructions.Remove(row);
        await AddAuditAsync(null, "payment_instruction.deleted", "payment_instruction", row.Id, row.Method, ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<bool>.Success(true);
    }

    private static PaymentInstructionDto ToInstructionDto(PaymentInstruction row)
        => new(row.Id, row.Method, row.AccountTitle, row.AccountNumber, row.Instructions, row.Active, row.UpdatedAtUtc);
}
