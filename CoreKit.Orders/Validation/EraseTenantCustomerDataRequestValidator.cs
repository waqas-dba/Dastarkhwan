using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a platform tenant-data erasure (B-21(a), D-128). Rules lifted
/// verbatim from EraseTenantCustomerDataAsync, in its check order: a tenant
/// must be named (a non-empty id), and the irreversible operation must be
/// explicitly confirmed — without the flag nothing is touched — and a
/// reason must be recorded (MVP-19: an irreversible erasure with no
/// stated reason is not auditable). Runs at the former checks' position,
/// after the fail-closed platform-permission guard. The service still
/// truncates the reason to the audit column's 500 chars. The erasure
/// itself — anonymisation, idempotency markers, the
/// audit row — stays entirely in the service.
/// </summary>
public sealed class EraseTenantCustomerDataRequestValidator : AbstractValidator<EraseTenantCustomerDataRequest>
{
    public EraseTenantCustomerDataRequestValidator()
    {
        RuleFor(request => request.TenantId)
            .Must(tenantId => tenantId != Guid.Empty)
            .WithMessage("A tenant must be named for the erasure.");

        RuleFor(request => request.ConfirmIrreversible)
            .Must(confirm => confirm)
            .WithMessage("Data erasure is irreversible; the request must confirm that explicitly.");

        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason))
            .WithMessage("A reason is required for data erasure.");
    }
}
