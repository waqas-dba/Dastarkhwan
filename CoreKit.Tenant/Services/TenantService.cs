using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Events;
using CoreKit.Tenant.Persistence;
using CoreKit.Tenant.Services;
using CoreKit.Tenant.Validation;
using FluentValidation;

namespace CoreKit.Tenant.Services;

public sealed class TenantService : ITenantService
{
    private readonly ITenantRepository _tenants;
    private readonly ITenantMemberRepository _members;
    private readonly ITenantAuditRecorder _audit;
    private readonly ITenantUnitOfWork _unitOfWork;
    private readonly ITenantEventPublisher _events;
    private readonly ITenantInfoCache _cache;
    private readonly TenantAccessGuard _guard;
    private readonly ITenantPermissionChecker _permissions;
    private readonly TenantOptions _options;
    private readonly TimeProvider _time;
    private readonly ITenantOutbox _outbox;
    private readonly IOwnerUserValidator? _ownerUserValidator;
    private readonly IValidator<CreateTenantRequest> _createValidator;
    private readonly IValidator<UpdateTenantRequest> _updateValidator;
    private readonly IValidator<ChangeTenantStatusRequest> _changeStatusValidator;

    public TenantService(
        ITenantRepository tenants,
        ITenantMemberRepository members,
        ITenantAuditRecorder audit,
        ITenantUnitOfWork unitOfWork,
        ITenantEventPublisher events,
        ITenantInfoCache cache,
        TenantAccessGuard guard,
        ITenantPermissionChecker permissions,
        IOptions<TenantOptions> options,
        TimeProvider time,
        ITenantOutbox outbox,
        IOwnerUserValidator? ownerUserValidator = null,
        IValidator<CreateTenantRequest>? createValidator = null,
        IValidator<UpdateTenantRequest>? updateValidator = null,
        IValidator<ChangeTenantStatusRequest>? changeStatusValidator = null)
    {
        _tenants = tenants;
        _members = members;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _events = events;
        _cache = cache;
        _guard = guard;
        _permissions = permissions;
        _options = options.Value;
        _time = time;
        _outbox = outbox;
        _ownerUserValidator = ownerUserValidator;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validators (AddTenant).
        _createValidator = createValidator ?? new CreateTenantRequestValidator();
        _updateValidator = updateValidator ?? new UpdateTenantRequestValidator();
        _changeStatusValidator = changeStatusValidator ?? new ChangeTenantStatusRequestValidator();
    }

    public async Task<TenantResult<TenantPagedResult<TenantDto>>> ListAsync(
        TenantListQuery query, CancellationToken ct = default)
    {
        if (await _guard.EnsurePlatformScopeAsync(ct) is { } denied)
            return denied;

        if (!await _permissions.HasPlatformPermissionAsync(TenantPermissionNames.Platform, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.Platform);

        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var (items, totalCount) = await _tenants.ListAsync(query.Search, query.Status, page, pageSize, ct, query.SortBy, query.SortDescending);

        return TenantResult.Success(new TenantPagedResult<TenantDto>
        {
            Items = items.Select(t => TenantMapper.ToDto(t)).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        });
    }

    public async Task<TenantResult<TenantDto>> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(id, ct) is { } denied)
            return denied;

        if (!await _permissions.HasPermissionAsync(TenantPermissionNames.Read, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.Read);

        var tenant = await _tenants.FindByIdAsync(id, ct);

        return tenant is null
            ? TenantErrors.NotFound("Tenant")
            : TenantResult.Success(TenantMapper.ToDto(tenant));
    }

    public async Task<TenantResult<TenantDto>> GetCurrentAsync(CancellationToken ct = default)
    {
        if (_guard.CurrentTenantId is not { } id)
            return TenantErrors.TenantRequired;

        return await GetAsync(id, ct);
    }

    public async Task<TenantResult<TenantDto>> CreateAsync(CreateTenantRequest request, CancellationToken ct = default)
    {
        if (await _guard.EnsurePlatformScopeAsync(ct) is { } denied)
            return denied;

        if (!await _permissions.HasPlatformPermissionAsync(TenantPermissionNames.Create, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.Create);

        // Shape validation (FluentValidation Stage 4) after the platform-scope and
        // permission gates above: CreateTenantRequestValidator lifts the name check
        // (TenantValidation.ValidateName) and the empty-owner check that followed it
        // verbatim, in the same order with the same messages. CreateTenantCoreAsync
        // re-checks the name below because the onboarding entry point
        // (EnsureOnboardingTenantAsync) reaches it without passing through here.
        var validation = await _createValidator.ValidateAsync(request, ct);

        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);

        // Validate the owner user exists and is active (if validator is available)
        if (_ownerUserValidator is not null && request.OwnerUserId is { } ownerUserId)
        {
            var isValidOwner = await _ownerUserValidator.ValidateOwnerUserAsync(ownerUserId, ct);
            if (!isValidOwner)
                return TenantErrors.UserNotEligible;
        }

        return await CreateTenantCoreAsync(
            request,
            request.OwnerUserId,
            request.ActivateImmediately ? TenantStatus.Active : TenantStatus.Pending,
            publishEvents: true,
            ct);
    }

    public async Task<TenantResult<OnboardingTenantOutcome>> EnsureOnboardingTenantAsync(
        CreateTenantRequest request, Guid ownerUserId, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty)
            return TenantErrors.Validation("The owner user id is not valid.");

        TenantCreatedEvent? pendingCreated = null;
        TenantMemberAddedEvent? pendingMember = null;

        var lockKey = $"onboarding.business:{ownerUserId:N}";
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(lockKey, async innerCt =>
        {
            var existing = (await _members.ListForUserAsync(ownerUserId, innerCt))
                .FirstOrDefault(m => m.IsOwner && m.Tenant.Status != TenantStatus.Archived);
            if (existing is not null)
            {
                if (existing.Tenant.Status != TenantStatus.Active)
                {
                    return (TenantResult.Failure<OnboardingTenantOutcome>(TenantErrors.ForStatus(existing.Tenant.Status)), false);
                }

                return (TenantResult.Success(new OnboardingTenantOutcome(
                    TenantMapper.ToDto(existing.Tenant), AlreadyExisted: true)), true);
            }

            var created = await CreateTenantCoreInternalAsync(
                request, ownerUserId, TenantStatus.Active, innerCt);
            if (created.Result.IsFailure)
                return (TenantResult.Failure<OnboardingTenantOutcome>(created.Result.Error!), false);

            pendingCreated = created.CreatedEvent;
            pendingMember = created.MemberEvent;
            return (TenantResult.Success(new OnboardingTenantOutcome(created.Result.Value, AlreadyExisted: false)), true);
        }, ct);

        if (result.IsSuccess && !result.Value.AlreadyExisted)
        {
            if (pendingCreated is not null)
                await _events.PublishAsync(pendingCreated, ct);
            if (pendingMember is not null)
                await _events.PublishAsync(pendingMember, ct);
        }

        return result;
    }

    private async Task<TenantResult<TenantDto>> CreateTenantCoreAsync(
        CreateTenantRequest request,
        Guid? ownerUserId,
        TenantStatus initialStatus,
        bool publishEvents,
        CancellationToken ct)
    {
        var (result, createdEvent, memberEvent) = await CreateTenantCoreInternalAsync(
            request, ownerUserId, initialStatus, ct);

        if (result.IsFailure)
            return result;

        if (publishEvents)
        {
            if (createdEvent is not null)
                await _events.PublishAsync(createdEvent, ct);
            if (memberEvent is not null)
                await _events.PublishAsync(memberEvent, ct);
        }

        return result;
    }

    private async Task<(TenantResult<TenantDto> Result, TenantCreatedEvent? CreatedEvent, TenantMemberAddedEvent? MemberEvent)> CreateTenantCoreInternalAsync(
        CreateTenantRequest request,
        Guid? ownerUserId,
        TenantStatus initialStatus,
        CancellationToken ct)
    {
        var nameError = TenantValidation.ValidateName(request.Name, out var name);
        if (nameError is not null)
            return (nameError, null, null);

        if (ownerUserId == Guid.Empty)
            return (TenantErrors.Validation("The owner user id is not valid."), null, null);

        var now = Now();
        var tenant = new TenantEntity
        {
            Id = Guid.NewGuid(),
            Name = name!,
            NormalizedName = TenantEntity.NormalizeName(name!),
            Status = initialStatus,
            CreatedAt = now,
            StatusChangedAt = now,
            ConcurrencyStamp = Guid.NewGuid()
        };

        _tenants.Add(tenant);
        _audit.Record(tenant.Id, TenantAuditActions.Created, $"status: {tenant.Status}");
        _outbox.StageLifecycleEvent(
            tenant, TenantOutboxEventTypes.TenantCreated, null, tenant.Status.ToString(), now);

        TenantMember? owner = null;
        if (ownerUserId is { } ownerId)
        {
            owner = new TenantMember
            {
                TenantId = tenant.Id,
                UserId = ownerId,
                IsOwner = true,
                IsDefault = !await _members.HasDefaultAsync(ownerId, ct),
                JoinedAt = now
            };

            _members.Add(owner);
            _audit.Record(tenant.Id, TenantAuditActions.MemberAdded, $"user: {ownerId}; owner");
            _outbox.StageMembershipEvent(tenant, TenantOutboxEventTypes.MemberAdded, owner, now);
        }

        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return (saveError, null, null);

        var createdEvent = new TenantCreatedEvent(tenant.Id, tenant.Name, tenant.Status, now);
        var memberEvent = owner is not null
            ? new TenantMemberAddedEvent(tenant.Id, owner.UserId, true, now)
            : null;

        return (TenantResult.Success(TenantMapper.ToDto(tenant)), createdEvent, memberEvent);
    }

    public async Task<TenantResult<TenantDto>> UpdateAsync(Guid id, UpdateTenantRequest request, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(id, ct) is { } denied)
            return denied;

        if (!await _permissions.HasFreshPermissionAsync(TenantPermissionNames.Update, ct)) // audit B-16: writes check fresh
            return TenantErrors.Forbidden(TenantPermissionNames.Update);

        // Validate everything first, then change anything, so a refused request leaves nothing half-done.
        // Shape validation (FluentValidation Stage 4) after the access guard and
        // permission check above: UpdateTenantRequestValidator applies the name
        // rule only when a name is present, with the same limit and messages as
        // TenantValidation.ValidateName.
        var validation = await _updateValidator.ValidateAsync(request, ct);

        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);

        // The validator has already proven the name passes; the helper is re-run
        // only to obtain the cleaned (trimmed) name the rest of the method uses.
        string? newName = null;

        if (request.Name is not null)
            TenantValidation.ValidateName(request.Name, out newName);

        var tenant = await _tenants.FindForUpdateAsync(id, ct);

        if (tenant is null)
            return TenantErrors.NotFound("Tenant");

        if (tenant.Status == TenantStatus.Archived)
            return TenantErrors.ArchivedReadOnly;

        var changes = new List<string>();

        if (newName is not null && newName != tenant.Name)
            changes.Add($"name: {tenant.Name} -> {newName}");

        if (changes.Count == 0)
            return TenantResult.Success(TenantMapper.ToDto(tenant));

        var now = Now();

        if (newName is not null)
        {
            tenant.Name = newName;
            tenant.NormalizedName = TenantEntity.NormalizeName(newName);
        }

        tenant.UpdatedAt = now;
        tenant.ConcurrencyStamp = Guid.NewGuid();

        _audit.Record(id, TenantAuditActions.Updated, string.Join("; ", changes));

        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        _cache.Invalidate(id);

        await _events.PublishAsync(new TenantUpdatedEvent(id, tenant.Name, now), ct);

        return TenantResult.Success(TenantMapper.ToDto(tenant));
    }

    public Task<TenantResult<TenantDto>> ActivateAsync(Guid id, CancellationToken ct = default)
        => ChangeStatusAsync(id, TenantStatus.Active, null, TenantAuditActions.Activated, ct);

    public Task<TenantResult<TenantDto>> SuspendAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(id, TenantStatus.Suspended, request.Reason, TenantAuditActions.Suspended, ct);

    public Task<TenantResult<TenantDto>> ArchiveAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(id, TenantStatus.Archived, request.Reason, TenantAuditActions.Archived, ct);

    public Task<TenantResult<TenantDto>> RestoreAsync(Guid id, CancellationToken ct = default)
        => ChangeStatusAsync(id, TenantStatus.Suspended, null, TenantAuditActions.Restored, ct, requireArchived: true);

    public async Task<TenantResult> DeleteAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
    {
        if (await _guard.EnsurePlatformScopeAsync(ct) is { } denied)
            return denied;

        if (!await _permissions.HasPlatformPermissionAsync(TenantPermissionNames.Delete, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.Delete);

        // Shape validation (FluentValidation Stage 4) after the platform-scope and
        // permission gates above, exactly as ChangeStatusAsync: the optional
        // delete reason shares suspend/archive's {reason} request and validator
        // (absent/whitespace cleans to null; trimmed length capped at
        // TenantValidation.MaxReasonLength).
        var validation = await _changeStatusValidator.ValidateAsync(request, ct);

        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);

        // The validator has already proven the reason passes; the helper is re-run
        // only to obtain the cleaned (trimmed) reason recorded in the audit detail.
        TenantValidation.ValidateReason(request.Reason, out var cleanReason);

        var tenant = await _tenants.FindForUpdateAsync(id, ct);

        if (tenant is null)
            return TenantErrors.NotFound("Tenant");

        if (tenant.Status != TenantStatus.Archived)
            return TenantErrors.Conflict("Archive the tenant before deleting it.");

        var now = Now();

        _tenants.Remove(tenant); // settings and members go with it (cascade); the audit trail stays
        _audit.Record(id, TenantAuditActions.Deleted,
            cleanReason is null ? "deleted" : $"deleted; reason: {cleanReason}");

        // The tenant row is gone after this SaveChanges, so this is the only event that can tell an external
        // consumer the tenant no longer exists. The outbox has no foreign key to the tenant, so it survives.
        _outbox.StageLifecycleEvent(
            tenant, TenantOutboxEventTypes.TenantDeleted, tenant.Status.ToString(),
            TenantLifecycleStatuses.Deleted, now);

        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        _cache.Invalidate(id);

        await _events.PublishAsync(new TenantDeletedEvent(id, now), ct);

        return TenantResult.Success();
    }

    private async Task<TenantResult<TenantDto>> ChangeStatusAsync(
        Guid id, TenantStatus target, string? reason, string action, CancellationToken ct, bool requireArchived = false)
    {
        if (await _guard.EnsurePlatformScopeAsync(ct) is { } denied)
            return denied;

        if (!await _permissions.HasPlatformPermissionAsync(TenantPermissionNames.ManageStatus, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.ManageStatus);

        // Shape validation (FluentValidation Stage 4) after the platform-scope and
        // permission gates above. This private funnel receives the reason unwrapped
        // (SuspendAsync/ArchiveAsync take ChangeTenantStatusRequest; ActivateAsync/
        // RestoreAsync pass null), so the request is reconstituted for the
        // validator, which lifts TenantValidation.ValidateReason's length check
        // verbatim.
        var validation = await _changeStatusValidator.ValidateAsync(
            new ChangeTenantStatusRequest { Reason = reason }, ct);

        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);

        // The validator has already proven the reason passes; the helper is re-run
        // only to obtain the cleaned (trimmed) reason the rest of the method uses.
        TenantValidation.ValidateReason(reason, out var cleanReason);

        var tenant = await _tenants.FindForUpdateAsync(id, ct);

        if (tenant is null)
            return TenantErrors.NotFound("Tenant");

        var from = tenant.Status;

        var restoring = requireArchived;

        if (!TenantLifecycle.CanTransition(from, target)
            || (restoring && from != TenantStatus.Archived)
            || (!restoring && from == TenantStatus.Archived))
            return TenantErrors.InvalidTransition(from, target);

        var now = Now();

        tenant.Status = target;
        tenant.StatusReason = target == TenantStatus.Active ? null : cleanReason;
        tenant.StatusChangedAt = now;
        tenant.UpdatedAt = now;
        tenant.ConcurrencyStamp = Guid.NewGuid();

        _audit.Record(id, action, cleanReason is null ? $"{from} -> {target}" : $"{from} -> {target}; reason: {cleanReason}");
        _outbox.StageLifecycleEvent(
            tenant, TenantOutboxEventTypes.TenantStatusChanged, from.ToString(), target.ToString(), now);

        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        _cache.Invalidate(id);

        await _events.PublishAsync(new TenantStatusChangedEvent(id, from, target, tenant.StatusReason, now), ct);

        return TenantResult.Success(TenantMapper.ToDto(tenant));
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
