using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a platform tenant-data erasure (B-21(a), D-128). Rules lifted
/// verbatim from EraseTenantCustomerDataAsync, in its check order: a tenant
/// must be named (a non-empty id), and the irreversible operation must be
/// explicitly confirmed — without the flag nothing is touched. Runs at the
/// former checks' position, after the fail-closed platform-permission
/// guard. The Reason carries no rule: the service truncates it to the
/// audit column's 500 chars by design (a recorded audit note, not request
/// shape). The erasure itself — anonymisation, idempotency markers, the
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
    }
}
