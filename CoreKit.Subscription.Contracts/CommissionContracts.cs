namespace CoreKit.Subscription.Contracts;

/// <summary>
/// BILL-03 (D-174): commission rate configuration contracts. Rates are
/// platform-only writes at three scopes — Platform (the default), Tenant,
/// Branch — resolved Branch → Tenant → pinned plan version → Platform
/// (the plan leg is the nullable column on the plan version, never a
/// rate-table row). Explicit 0% is a real rate and stops inheritance;
/// there is no IsEnabled anywhere. Reason and CreatedBy are
/// platform-only fields: no tenant or public DTO ever carries them.
/// </summary>
public enum CommissionRateScope { Platform, Tenant, Branch }

/// <summary>Set (or schedule) one scope's commission rate. RatePercent is
/// a percent (3 means 3%), 0–100 inclusive, at most 4 decimal places —
/// more precision is rejected, never rounded. EffectiveFromUtc null
/// means "from now" (server-stamped); a future instant schedules the
/// change; a past instant beyond a 5-minute clock-skew tolerance is
/// refused (backdated general rates do not exist). Reason is required
/// on every write, including an explicit 0%.</summary>
public sealed record SetCommissionRateRequest(decimal RatePercent, DateTime? EffectiveFromUtc, string Reason);

/// <summary>Clear one scope's commission rate (inheritance/missing
/// resumes). Reason is required and validated even when the clear is an
/// idempotent no-op.</summary>
public sealed record ClearCommissionRateRequest(string Reason);

/// <summary>One rate row as platform administration sees it. State is
/// derived at read time (Current | Scheduled | Ended | Cancelled),
/// never stored. Reason/CreatedBy are platform-only.</summary>
public sealed record CommissionRateDto(Guid Id, decimal RatePercent,
    DateTime EffectiveFromUtc, DateTime? EffectiveToUtc, DateTime? CancelledAtUtc,
    string State, string Reason, Guid? CreatedBy, DateTime CreatedAtUtc);

/// <summary>The rate state of one scope: the row governing now and the
/// scheduled successor, either of which may be absent. Both null is the
/// honest not-configured/inherit state — never rendered as zero.</summary>
public sealed record CommissionRateStateDto(string Scope, Guid? TenantId, Guid? BranchId,
    CommissionRateDto? Current, CommissionRateDto? Scheduled);

/// <summary>The rate state after a PUT/DELETE, plus Changed: false when
/// the write was a natural-dedupe replay or an idempotent no-op clear
/// (no new row, no audit row — a differing replay reason is discarded).</summary>
public sealed record CommissionRateChangeDto(string Scope, Guid? TenantId, Guid? BranchId,
    CommissionRateDto? Current, CommissionRateDto? Scheduled, bool Changed);

/// <summary>
/// Scope-existence port for commission rate configuration (BILL-02
/// §3.2). Subscription has no Store.Contracts reference and must not
/// gain one for this, so the composition root implements this port over
/// Store's branch-scope reader and Tenant's existence lookup. Bool only:
/// the port never returns another tenant's identity, so a branch of
/// another tenant and a non-existent branch are indistinguishable.
/// The service-layer guard calling this port is authoritative; if the
/// port is unregistered or unavailable, tenant/branch-scope operations
/// fail closed (503 subscription.commission_scope_unverifiable).
/// </summary>
public interface ICommissionScopeDirectory
{
    Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default);
    Task<bool> BranchBelongsToTenantAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
}

/// <summary>One branch of a tenant for the platform commission
/// branch directory (BILL-11): id + display name only — no
/// other tenant data crosses. Name null when the branch facts
/// read could not resolve it (deleted mid-read); the id still
/// lists so a rate row referencing it stays addressable.</summary>
public sealed record CommissionBranchDto(Guid BranchId, string? Name);

/// <summary>
/// Branch-list port for branch-by-branch commission rates
/// (BILL-11, closing the BILL-09 deferral): a commission-only
/// operator needs the tenant's branch ids/names to set branch
/// rates without widening support/subscriptions reads. Same
/// composition-root pattern as ICommissionScopeDirectory over
/// Store's branch readers; Subscription gains no Store
/// reference. Implementations return only the named tenant's
/// branches; the calling service proves tenant existence and
/// the either-money-key guard first, and an unregistered or
/// throwing port fails closed as 503.
/// </summary>
public interface ICommissionBranchDirectory
{
    Task<IReadOnlyList<CommissionBranchDto>> ListBranchesAsync(
        Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Platform commission rate administration (BILL-03, endpoints #1–#9).
/// Reads require platform.subscriptions.manage OR
/// platform.commission.manage; writes require
/// platform.commission.manage — re-checked in the service layer in all
/// cases (D-030). Unknown tenant/branch is 404 with no row and no
/// audit row; pre-configuring a rate for a real tenant with no
/// subscription episode yet is allowed.
/// </summary>
public interface ICommissionRateService
{
    Task<SubscriptionResult<CommissionRateStateDto>> GetDefaultRateAsync(CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetDefaultRateHistoryAsync(int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> SetDefaultRateAsync(SetCommissionRateRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> ClearDefaultRateAsync(ClearCommissionRateRequest request, CancellationToken ct = default);

    Task<SubscriptionResult<CommissionRateStateDto>> GetTenantRateAsync(Guid tenantId, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetTenantRateHistoryAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> SetTenantRateAsync(Guid tenantId, SetCommissionRateRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> ClearTenantRateAsync(Guid tenantId, ClearCommissionRateRequest request, CancellationToken ct = default);

    Task<SubscriptionResult<CommissionRateStateDto>> GetBranchRateAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetBranchRateHistoryAsync(Guid tenantId, Guid branchId, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> SetBranchRateAsync(Guid tenantId, Guid branchId, SetCommissionRateRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionRateChangeDto>> ClearBranchRateAsync(Guid tenantId, Guid branchId, ClearCommissionRateRequest request, CancellationToken ct = default);

    /// <summary>BILL-11 branch directory read (GET
    /// /platform/subscriptions/{tenantId}/commission/branches):
    /// branch id + name only for the named tenant, readable
    /// with EITHER platform money key so branch-by-branch
    /// rates never need a subscriptions/support read. Unknown
    /// tenant 404; directory port unavailable 503.</summary>
    Task<SubscriptionResult<IReadOnlyList<CommissionBranchDto>>> GetTenantBranchesAsync(
        Guid tenantId, CancellationToken ct = default);
}
