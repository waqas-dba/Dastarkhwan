using System.Text.Json;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Storefront theme configuration (completion program, A5a): draft /
/// publish over ONE config row per store. The config is a closed,
/// allow-listed design choice set (StorefrontThemeRules) — never
/// arbitrary CSS/JS/hex — stored as JSON in its contract shape and
/// validated as a whole on every draft save.
///
/// Check order (the dedicated-operation discipline): permission guard
/// (store.view on the read; FRESH store.manage on writes) → tenant
/// context → T-3 → store resolution → [writes] the
/// storefront.customization entitlement through the ST-02 gate, fail
/// closed (store.storefront_not_entitled 403 — an absent key, a
/// mis-typed value and a down reader all deny, exactly like the channel
/// enables) → validation → apply → audit row → save.
///
/// Entitlement loss never rewrites configuration (the ST-07 doctrine):
/// a store whose plan drops the key keeps its published theme live on
/// the public profile; it simply cannot save or publish again until
/// the key returns. The read is deliberately NOT entitlement-gated —
/// the owner can always see their own configuration state.
///
/// Publish copies the draft JSON over the published JSON in the same
/// save. The public profile (StoreResolver) projects ONLY the
/// published column; the draft is reachable solely through this
/// tenant-plane surface.
/// </summary>
public sealed partial class StoreService
{
    private const string StorefrontNotEntitledCode = "store.storefront_not_entitled";
    private const string StorefrontNotEntitledMessage =
        "The tenant's plan does not include storefront customization (storefront.customization is not configured).";

    public async Task<StoreResult<StorefrontConfigDto>> GetStorefrontConfigAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StorefrontConfigDto>(StorePermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<StorefrontConfigDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<StorefrontConfigDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StorefrontConfigDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<StorefrontConfigDto>("store.not_found", "This tenant has no store yet.", 404);
        var row = await StorefrontConfigRowAsync(store.Id, ct);
        return StoreResult<StorefrontConfigDto>.Success(ToStorefrontConfigDto(row));
    }

    public async Task<StoreResult<StorefrontConfigDto>> SaveStorefrontConfigDraftAsync(
        SaveStorefrontConfigDraftRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StorefrontConfigDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StorefrontConfigDto>("store.validation", "Theme configuration is required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StorefrontConfigDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StorefrontConfigDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<StorefrontConfigDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StorefrontConfigDto>(store) is { } closed) return closed;

        // Entitlement BEFORE shape validation (the channel-enable order):
        // an unentitled tenant learns nothing about the allow-list from
        // error messages, and a denied save changes nothing.
        if (!await _entitlements.HasFeatureAsync(tenantId, StoreFeatureKeys.StorefrontCustomization, ct))
            return Fail<StorefrontConfigDto>(StorefrontNotEntitledCode, StorefrontNotEntitledMessage, 403);

        // Shape validation (FluentValidation): the validator delegates to
        // StorefrontThemeRules.Validate verbatim — anything outside the
        // allow-list is the canonical store.validation error.
        if (await FirstValidationErrorAsync(_saveStorefrontDraftValidator, request, ct) is { } validation)
            return Fail<StorefrontConfigDto>("store.validation", validation);

        var draftJson = SerializeThemeConfig(StorefrontThemeRules.Normalize(request.Config));
        var row = await StorefrontConfigRowAsync(store.Id, ct);
        if (row is not null && row.DraftJson == draftJson)
            return StoreResult<StorefrontConfigDto>.Success(ToStorefrontConfigDto(row)); // no change

        if (row is null)
        {
            row = new StorefrontConfig
            {
                Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.StorefrontConfigs.Add(row);
        }
        row.DraftJson = draftJson;
        Touch(row);
        StageAudit(store, "store.storefront_draft_saved", null);
        if (await TrySaveAsync<StorefrontConfigDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Storefront theme draft saved for store {StoreId} of tenant {TenantId}.", store.Id, tenantId);
        return StoreResult<StorefrontConfigDto>.Success(ToStorefrontConfigDto(row));
    }

    public async Task<StoreResult<StorefrontConfigDto>> PublishStorefrontConfigAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StorefrontConfigDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<StorefrontConfigDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StorefrontConfigDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<StorefrontConfigDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StorefrontConfigDto>(store) is { } closed) return closed;

        if (!await _entitlements.HasFeatureAsync(tenantId, StoreFeatureKeys.StorefrontCustomization, ct))
            return Fail<StorefrontConfigDto>(StorefrontNotEntitledCode, StorefrontNotEntitledMessage, 403);

        var row = await StorefrontConfigRowAsync(store.Id, ct);
        if (row?.DraftJson is null)
            return Fail<StorefrontConfigDto>("store.validation",
                "There is no draft theme to publish; save a draft first.");
        if (row.PublishedJson == row.DraftJson)
            return StoreResult<StorefrontConfigDto>.Success(ToStorefrontConfigDto(row)); // already live

        row.PublishedJson = row.DraftJson;
        Touch(row);
        StageAudit(store, "store.storefront_published", null);
        if (await TrySaveAsync<StorefrontConfigDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Storefront theme published for store {StoreId} of tenant {TenantId}.", store.Id, tenantId);
        return StoreResult<StorefrontConfigDto>.Success(ToStorefrontConfigDto(row));
    }

    private Task<StorefrontConfig?> StorefrontConfigRowAsync(Guid storeId, CancellationToken ct)
        => _db.StorefrontConfigs.FirstOrDefaultAsync(x => x.StoreId == storeId, ct);

    private void Touch(StorefrontConfig row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static StorefrontConfigDto ToStorefrontConfigDto(StorefrontConfig? row)
        => row is null
            ? new StorefrontConfigDto(null, null, null)
            : new StorefrontConfigDto(
                ParseThemeConfig(row.DraftJson), ParseThemeConfig(row.PublishedJson), row.UpdatedAtUtc);

    internal static string SerializeThemeConfig(StorefrontThemeConfig config)
        => JsonSerializer.Serialize(config, ThemeJsonOptions);

    /// <summary>Parses a stored config back; unparseable ⇒ null (the
    /// public profile then renders the default look — a corrupt row can
    /// never break the storefront). Internal: StoreResolver uses it for
    /// the public projection.</summary>
    internal static StorefrontThemeConfig? ParseThemeConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<StorefrontThemeConfig>(json, ThemeJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Stored JSON uses the contract's camelCase wire names, so the row
    // content and the API body are the same document.
    private static readonly JsonSerializerOptions ThemeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
