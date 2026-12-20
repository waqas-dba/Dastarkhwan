using System.Security.Cryptography;
using System.Text;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

public sealed partial class StoreService
{
    private const int CustomerPolicyMaxLength = 40_000;

    public async Task<StoreResult<CustomerPoliciesManagementDto>> GetCustomerPoliciesAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPoliciesManagementDto>(StorePermissionNames.View, false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPoliciesManagementDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPoliciesManagementDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<CustomerPoliciesManagementDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPoliciesManagementDto>("store.not_found", "This tenant has no store yet.", 404);
        var policies = await _db.CustomerPolicies.AsNoTracking().Where(x => x.StoreId == store.Id).ToListAsync(ct);
        var versions = await _db.CustomerPolicyVersions.AsNoTracking().Where(x => x.StoreId == store.Id)
            .OrderByDescending(x => x.Version).ToListAsync(ct);
        return StoreResult<CustomerPoliciesManagementDto>.Success(new(
            Document(CustomerPolicyKind.PrivacyPolicy), Document(CustomerPolicyKind.OrderingTerms)));

        CustomerPolicyDocumentDto Document(CustomerPolicyKind kind)
        {
            var row = policies.FirstOrDefault(x => x.Kind == kind);
            var published = versions.FirstOrDefault(x => x.Kind == kind);
            return new CustomerPolicyDocumentDto(kind, row?.DraftContent, row?.DraftUpdatedAtUtc,
                published is null ? null : ToPublishedDto(published));
        }
    }

    public async Task<StoreResult<CustomerPolicyDocumentDto>> SaveCustomerPolicyDraftAsync(
        CustomerPolicyKind kind, SaveCustomerPolicyDraftRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPolicyDocumentDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind) || request is null || request.Content is null)
            return Fail<CustomerPolicyDocumentDto>("store.validation", "Choose a policy and provide its text.");
        if (request.Content.Length > CustomerPolicyMaxLength
            || request.Content.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t')
            || request.Content.Contains('<'))
            return Fail<CustomerPolicyDocumentDto>("store.validation", "Use plain text without HTML, up to 40,000 characters.");
        if (await GuardTenantActiveAsync<CustomerPolicyDocumentDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPolicyDocumentDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<CustomerPolicyDocumentDto>(store) is { } closed) return closed;
        var row = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        if (row is null)
        {
            row = new StoreCustomerPolicy { Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, Kind = kind };
            _db.CustomerPolicies.Add(row);
        }
        row.DraftContent = request.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        row.DraftUpdatedAtUtc = UtcNow;
        row.DraftUpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        if (await TrySaveAsync<CustomerPolicyDocumentDto>(ct) is { } conflict) return conflict;
        var published = await _db.CustomerPolicyVersions.AsNoTracking().Where(x => x.PolicyId == row.Id)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
        return StoreResult<CustomerPolicyDocumentDto>.Success(new(kind, row.DraftContent, row.DraftUpdatedAtUtc,
            published is null ? null : ToPublishedDto(published)));
    }

    public async Task<StoreResult<PublishedCustomerPolicyDto>> PublishCustomerPolicyAsync(
        CustomerPolicyKind kind, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<PublishedCustomerPolicyDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<PublishedCustomerPolicyDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind)) return Fail<PublishedCustomerPolicyDto>("store.validation", "Choose a valid policy.");
        if (await GuardTenantActiveAsync<PublishedCustomerPolicyDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<PublishedCustomerPolicyDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<PublishedCustomerPolicyDto>(store) is { } closed) return closed;
        var policy = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        var content = policy?.DraftContent?.Trim();
        if (string.IsNullOrWhiteSpace(content))
            return Fail<PublishedCustomerPolicyDto>("store.policy_draft_required", "Add policy text to the draft before publishing.");
        var previous = await _db.CustomerPolicyVersions.AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.Kind == kind)
            .OrderByDescending(x => x.Version).Select(x => (int?)x.Version).FirstOrDefaultAsync(ct) ?? 0;
        var bytes = Encoding.UTF8.GetBytes(content);
        var version = new StoreCustomerPolicyVersion
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, PolicyId = policy!.Id,
            Kind = kind, Version = previous + 1, Content = content,
            ContentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            PublishedAtUtc = UtcNow, PublishedBy = ActorId,
        };
        _db.CustomerPolicyVersions.Add(version);
        policy.ConcurrencyStamp = Guid.NewGuid();
        if (await TrySaveAsync<PublishedCustomerPolicyDto>(ct) is { } conflict) return conflict;
        return StoreResult<PublishedCustomerPolicyDto>.Success(ToPublishedDto(version));
    }

    private static PublishedCustomerPolicyDto ToPublishedDto(StoreCustomerPolicyVersion row)
        => new(row.Id, row.Kind, row.Version, row.Content, row.ContentSha256, row.PublishedAtUtc);
}
