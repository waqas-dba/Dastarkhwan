using System.Text.Json;
using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>Scripted DNS for domain verification: per-name TXT answers, or
/// a transport failure — so the verify path is exercised end-to-end with
/// no live DNS (the production resolver is DnsClient-based).</summary>
public sealed class FakeDomainTxtResolver : IDomainTxtResolver
{
    public Dictionary<string, IReadOnlyList<string>> Records { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ThrowOnLookup { get; set; }
    public List<string> Lookups { get; } = new();

    public Task<IReadOnlyList<string>> GetTxtRecordsAsync(string recordName, CancellationToken ct = default)
    {
        Lookups.Add(recordName);
        if (ThrowOnLookup) throw new InvalidOperationException("Fake DNS outage (ThrowOnLookup).");
        return Task.FromResult(Records.TryGetValue(recordName, out var records)
            ? records
            : (IReadOnlyList<string>)Array.Empty<string>());
    }
}

/// <summary>
/// Custom domains (completion program, A5b): the full lifecycle —
/// register (token disclosed once, hash-only storage), verify through
/// the injected TXT resolver (proof absent ≠ DNS down), promote to
/// primary (with demotion of the previous primary), delete — plus the
/// security rules: global host uniqueness, foreign-domain ≡ missing,
/// the list shape never carrying token material, and anonymous
/// resolution answering the SAME null for unknown, malformed,
/// lookalike, Pending and Verified-but-not-primary hosts. Same harness
/// shape as StoreDeliverySettingsTests (TestDb, D-062).
/// </summary>
public sealed class StoreDomainTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private readonly FakeDomainTxtResolver _dns = new();
    private int _setupCount;

    public StoreDomainTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IAccessService? access = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus, txtResolver: _dns,
        access: access);

    /// <summary>Scripted owner leg for the owner-only domain writes:
    /// IsOwner answers as scripted, everything else is inert.</summary>
    private sealed class FakeAccess(bool isOwner) : IAccessService
    {
        private EffectiveAccess Access() => new(
            IsMember: true, IsOwner: isOwner,
            new HashSet<string>(), Array.Empty<string>());
        public Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => Task.FromResult(Access());
        public Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => Task.FromResult(Access());
        public Task<bool> HasPermissionAsync(Guid userId, AccessScope scope, string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default)
            => Task.FromResult(AccessResult<EffectiveAccess>.Success(Access()));
        public Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
        public Task<bool> UserHasRoleAsync(AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccessRoleDto>>(Array.Empty<AccessRoleDto>());
    }

    private StoreResolver Resolver() => new(_db, _tenantStatus, new StoreEntitlementGate(_entitlements), time: _time);

    /// <summary>Creates a store for a fresh tenant; ambient tenant left
    /// on it. Returns the store slug.</summary>
    private async Task<string> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        _entitlements.ScriptBoolean(StoreFeatureKeys.CustomDomain, true); // D-150 entitlement gate
        var slug = $"domain-store-{++_setupCount}";
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Karachi Kitchen", slug));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        // C-A11: host resolution requires an Active+public store; flip the row
        // directly (activation completeness is covered by its own suite).
        var row = await _db.Stores.FirstAsync(x => x.Slug == slug);
        row.Status = StoreStatus.Active; row.IsPublic = true;
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        return slug;
    }

    private async Task<CreateStoreDomainResult> RegisterAsync(string host)
    {
        var result = await Service().CreateDomainAsync(new CreateStoreDomainRequest(host));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    private async Task<CreateStoreDomainResult> RegisterVerifiedAsync(string host)
    {
        var created = await RegisterAsync(host);
        _dns.Records[created.Verification.RecordName] = new[] { created.Verification.RecordValue };
        var verified = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.True(verified.IsSuccess, verified.Failure?.Message);
        return created;
    }

    [Fact]
    public async Task Registration_normalizes_the_host_and_discloses_the_token_once()
    {
        await SetupAsync();
        var created = await RegisterAsync("Shop.Example.COM.");

        Assert.Equal("shop.example.com", created.Domain.Host);
        Assert.Equal(StoreDomainStatus.Pending, created.Domain.Status);
        Assert.False(created.Domain.IsPrimary);
        Assert.Equal("TXT", created.Verification.RecordType);
        Assert.Equal("_dastarkhwan.shop.example.com", created.Verification.RecordName);
        Assert.Equal(43, created.Verification.RecordValue.Length); // 256-bit base64url

        // Hash-only storage: the persisted row holds the token's SHA-256
        // (64 hex chars), never the raw value.
        var row = await _db.StoreDomains.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(64, row.VerificationTokenHash.Length);
        Assert.NotEqual(created.Verification.RecordValue, row.VerificationTokenHash);
    }

    [Fact]
    public async Task The_domain_list_never_carries_token_material()
    {
        await SetupAsync();
        var created = await RegisterAsync("shop.example.com");
        var list = await Service().ListDomainsAsync();
        Assert.True(list.IsSuccess, list.Failure?.Message);
        var json = JsonSerializer.Serialize(list.Value);
        Assert.DoesNotContain(created.Verification.RecordValue, json);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://shop.example.com")] // scheme
    [InlineData("shop.example.com:8080/path")] // port + path in a registration body
    [InlineData("localhost")] // single label
    [InlineData("shop_example.com")] // underscore
    [InlineData("-shop.example.com")] // leading hyphen label
    [InlineData("127.0.0.1")] // IP literal
    public async Task An_invalid_host_is_a_validation_error(string host)
    {
        await SetupAsync();
        var result = await Service().CreateDomainAsync(new CreateStoreDomainRequest(host));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task A_host_registered_by_another_tenant_is_taken_globally()
    {
        await SetupAsync();
        await RegisterAsync("shop.example.com");
        await SetupAsync(); // a second tenant, its own store
        var result = await Service().CreateDomainAsync(new CreateStoreDomainRequest("shop.example.com"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.domain_taken", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Verify_succeeds_only_with_the_exact_token_in_txt()
    {
        await SetupAsync();
        var created = await RegisterAsync("shop.example.com");

        // Proof absent: DNS answers, nothing published yet.
        var absent = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.Equal("store.domain_not_verified", absent.Failure!.Code);
        Assert.Equal(409, absent.Failure.HttpStatus);

        // A record that merely CONTAINS the token among other text is
        // not the proof (exact match only).
        _dns.Records["_dastarkhwan.shop.example.com"] = new[] { $"prefix {created.Verification.RecordValue} suffix" };
        var smuggled = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.Equal("store.domain_not_verified", smuggled.Failure!.Code);

        _dns.Records["_dastarkhwan.shop.example.com"] = new[] { "some-other-record", created.Verification.RecordValue };
        var verified = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.True(verified.IsSuccess, verified.Failure?.Message);
        Assert.Equal(StoreDomainStatus.Verified, verified.Value!.Status);
        Assert.NotNull(verified.Value.VerifiedAtUtc);
        Assert.Contains("_dastarkhwan.shop.example.com", _dns.Lookups);
    }

    [Fact]
    public async Task A_dns_outage_is_unreachable_never_not_verified()
    {
        await SetupAsync();
        var created = await RegisterAsync("shop.example.com");
        _dns.ThrowOnLookup = true;
        var result = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.False(result.IsSuccess);
        Assert.Equal("store.domain_dns_unreachable", result.Failure!.Code);
        Assert.Equal(502, result.Failure.HttpStatus);
        // State unchanged: still Pending once DNS recovers.
        _dns.ThrowOnLookup = false;
        var list = await Service().ListDomainsAsync();
        Assert.Equal(StoreDomainStatus.Pending, list.Value![0].Status);
    }

    [Fact]
    public async Task Primary_requires_verified_and_demotes_the_previous_primary()
    {
        var slug = await SetupAsync();
        var first = await RegisterVerifiedAsync("shop.example.com");
        var second = await RegisterVerifiedAsync("www.example.com");

        var pending = await RegisterAsync("pending.example.com");
        var tooEarly = await Service().SetPrimaryDomainAsync(pending.Domain.Id);
        Assert.Equal("store.invalid_transition", tooEarly.Failure!.Code);

        var promoted = await Service().SetPrimaryDomainAsync(first.Domain.Id);
        Assert.True(promoted.IsSuccess, promoted.Failure?.Message);
        Assert.Equal(StoreDomainStatus.Active, promoted.Value!.Status);
        Assert.True(promoted.Value.IsPrimary);
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        var repromoted = await Service().SetPrimaryDomainAsync(second.Domain.Id);
        Assert.True(repromoted.IsSuccess, repromoted.Failure?.Message);
        var list = await Service().ListDomainsAsync();
        var byHost = list.Value!.ToDictionary(d => d.Host);
        Assert.Equal(StoreDomainStatus.Verified, byHost["shop.example.com"].Status);
        Assert.False(byHost["shop.example.com"].IsPrimary);
        Assert.Equal(StoreDomainStatus.Active, byHost["www.example.com"].Status);
        // Resolution follows the promotion in the same breath.
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("www.example.com"));
    }

    [Fact]
    public async Task Resolution_answers_the_same_null_for_every_non_active_state()
    {
        var slug = await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");

        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com")); // Verified, not primary
        Assert.Null(await Resolver().ResolveSlugByHostAsync("unknown.example.com"));
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com.evil.test")); // suffix lookalike
        Assert.Null(await Resolver().ResolveSlugByHostAsync("not a host"));
        Assert.Null(await Resolver().ResolveSlugByHostAsync(null));
        Assert.Null(await Resolver().ResolveSlugByHostAsync(""));

        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        // The one success — and normalization (case, trailing dot, port)
        // still lands on the same exact host.
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("SHOP.example.com."));
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com:443"));
    }

    [Fact]
    public async Task A_foreign_domain_is_indistinguishable_from_a_missing_one()
    {
        await SetupAsync();
        var created = await RegisterAsync("shop.example.com");

        await SetupAsync(); // second tenant
        var verify = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.Equal("store.not_found", verify.Failure!.Code);
        Assert.Equal(404, verify.Failure.HttpStatus);
        var primary = await Service().SetPrimaryDomainAsync(created.Domain.Id);
        Assert.Equal("store.not_found", primary.Failure!.Code);
        var delete = await Service().DeleteDomainAsync(created.Domain.Id);
        Assert.Equal("store.not_found", delete.Failure!.Code);
        var list = await Service().ListDomainsAsync();
        Assert.Empty(list.Value!);
    }

    [Fact]
    public async Task Deleting_the_primary_promotes_nobody_and_stops_resolution()
    {
        await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        Assert.NotNull(await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        var deleted = await Service().DeleteDomainAsync(created.Domain.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));
        var list = await Service().ListDomainsAsync();
        Assert.Empty(list.Value!);
    }

    [Fact]
    public async Task The_platform_read_lists_domains_across_tenants_with_their_stores()
    {
        var slug = await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        await SetupAsync();
        await RegisterAsync("other.example.com");

        var all = await Resolver().ListAllDomainsAsync();
        Assert.Equal(2, all.TotalCount);
        Assert.Equal(2, all.Items.Count);
        var mine = Assert.Single(all.Items, d => d.Host == "shop.example.com");
        Assert.Equal(slug, mine.StoreSlug);
        Assert.Equal(StoreDomainStatus.Active, mine.Status);
        Assert.True(mine.IsPrimary);

        // B8: bounded pages with house clamps — pageSize 1 returns one
        // row but the true total; out-of-range page/size are clamped.
        var first = await Resolver().ListAllDomainsAsync(page: 1, pageSize: 1);
        Assert.Single(first.Items);
        Assert.Equal(2, first.TotalCount);
        var second = await Resolver().ListAllDomainsAsync(page: 2, pageSize: 1);
        Assert.Single(second.Items);
        Assert.NotEqual(first.Items[0].Id, second.Items[0].Id);
        var clamped = await Resolver().ListAllDomainsAsync(page: 0, pageSize: 5000);
        Assert.Equal(1, clamped.Page);
        Assert.Equal(100, clamped.PageSize);
        Assert.Equal(2, clamped.Items.Count);

        // G-1: optional tenantId filter returns only that business's domains.
        var onlyFirst = await Resolver().ListAllDomainsAsync(tenantId: mine.TenantId, page: 1, pageSize: 50);
        Assert.Equal(1, onlyFirst.TotalCount);
        Assert.Equal(mine.Host, Assert.Single(onlyFirst.Items).Host);
    }

    // ---- Review R3 C-2/H-4/M-3 ----
    [Fact]
    public async Task Serving_truth_follows_the_resolver_legs()
    {
        await SetupAsync();
        var created = await RegisterAsync("shop.example.com");
        Assert.False(created.Domain.IsServing);
        Assert.Equal("pending_verification", created.Domain.NotServingReason);

        _dns.Records[created.Verification.RecordName] = new[] { created.Verification.RecordValue };
        var verified = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.True(verified.IsSuccess, verified.Failure?.Message);
        Assert.False(verified.Value!.IsServing);
        Assert.Equal("not_primary", verified.Value.NotServingReason);

        var primary = await Service().SetPrimaryDomainAsync(created.Domain.Id);
        Assert.True(primary.IsSuccess, primary.Failure?.Message);
        Assert.True(primary.Value!.IsServing);
        Assert.Null(primary.Value.NotServingReason);

        // Losing the entitlement flips serving truth (and resolution).
        _entitlements.ScriptBoolean(StoreFeatureKeys.CustomDomain, false);
        var list = await Service().ListDomainsAsync();
        var dto = Assert.Single(list.Value!);
        Assert.False(dto.IsServing);
        Assert.Equal("not_entitled", dto.NotServingReason);
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        // Phase 0: when the plan cannot be read, serving truth says
        // plan_unreadable — never a false "not in your plan" claim.
        _entitlements.ThrowOnRead = true;
        var unreadable = Assert.Single((await Service().ListDomainsAsync()).Value!);
        Assert.False(unreadable.IsServing);
        Assert.Equal("plan_unreadable", unreadable.NotServingReason);
    }

    [Fact]
    public async Task Create_prunes_only_own_expired_pending_domains()
    {
        await SetupAsync();
        var mine = await RegisterAsync("mine.example.com");
        var myTenant = _tenant.Id!.Value;
        await SetupAsync(); // second tenant/store, ambient switches
        var theirs = await RegisterAsync("theirs.example.com");
        // Age both pending rows past the 7-day TTL.
        foreach (var row in await _db.StoreDomains.IgnoreQueryFilters().ToListAsync())
            row.CreatedAtUtc = _time.Now.UtcDateTime.AddDays(-8);
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();

        // Creating in tenant 2 prunes tenant 2's expired row only (M-3):
        // tenant 1's expired pending domain must survive untouched.
        var created = await Service().CreateDomainAsync(new CreateStoreDomainRequest("fresh.example.com"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var remaining = await _db.StoreDomains.IgnoreQueryFilters()
            .Select(x => x.Host).ToListAsync();
        Assert.Contains("mine.example.com", remaining);
        Assert.DoesNotContain("theirs.example.com", remaining);
        Assert.Contains("fresh.example.com", remaining);
        _ = mine; _ = theirs; _ = myTenant;
    }

    [Fact]
    public async Task Ownership_revalidation_grace_then_lapse_Q08()
    {
        var slug = await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        // Proof disappears: verify now re-checks DNS (no idempotent
        // success), stamps the failure, warns — serving continues
        // inside the grace window.
        _dns.Records.Remove(created.Verification.RecordName);
        var atRisk = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.False(atRisk.IsSuccess);
        Assert.Equal("store.domain_ownership_at_risk", atRisk.Failure!.Code);
        var list = await Service().ListDomainsAsync();
        var dto = Assert.Single(list.Value!);
        Assert.NotNull(dto.OwnershipCheckFailedSinceUtc);
        Assert.True(dto.IsServing);
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        // Past grace: verify demotes and resolution stops.
        var row = await _db.StoreDomains.IgnoreQueryFilters().SingleAsync();
        row.OwnershipCheckFailedSinceUtc = _time.Now.UtcDateTime.AddDays(-8);
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        var lapsed = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.Equal("store.domain_ownership_lapsed", lapsed.Failure!.Code);
        list = await Service().ListDomainsAsync();
        dto = Assert.Single(list.Value!);
        Assert.Equal(StoreDomainStatus.Verified, dto.Status);
        Assert.False(dto.IsPrimary);
        Assert.False(dto.IsServing);
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));

        // Proof returns: re-verify clears the failure, owner can
        // promote again.
        _dns.Records[created.Verification.RecordName] = new[] { created.Verification.RecordValue };
        var reproven = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.True(reproven.IsSuccess, reproven.Failure?.Message);
        Assert.Null(reproven.Value!.OwnershipCheckFailedSinceUtc);
        Assert.NotNull(reproven.Value.LastOwnershipCheckAtUtc);
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com"));
    }

    [Fact]
    public async Task Resolver_refuses_lapsed_domain_even_before_demotion_Q08()
    {
        await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        var row = await _db.StoreDomains.IgnoreQueryFilters().SingleAsync();
        row.OwnershipCheckFailedSinceUtc = _time.Now.UtcDateTime.AddDays(-8);
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));
    }

    [Fact]
    public async Task Dns_outage_never_starts_the_lapse_clock_Q08()
    {
        await SetupAsync();
        var created = await RegisterVerifiedAsync("shop.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(created.Domain.Id)).IsSuccess);
        _dns.ThrowOnLookup = true;
        var result = await Service().VerifyDomainAsync(created.Domain.Id);
        Assert.Equal("store.domain_dns_unreachable", result.Failure!.Code);
        var row = await _db.StoreDomains.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Null(row.OwnershipCheckFailedSinceUtc);
        Assert.Equal(StoreDomainStatus.Active, row.Status);
    }

    // ---- Clean-address rule (2027-01-02) ----

    [Fact]
    public async Task Primary_switch_makes_the_old_address_redirect_not_open()
    {
        var slug = await SetupAsync();
        var first = await RegisterVerifiedAsync("shop.example.com");
        var second = await RegisterVerifiedAsync("www.example.com");
        var provedOnly = await RegisterVerifiedAsync("proved.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(first.Domain.Id)).IsSuccess);
        Assert.True((await Service().SetPrimaryDomainAsync(second.Domain.Id)).IsSuccess);

        // Old main address: no longer resolves as the shop, but the
        // redirect lookup names the current main address.
        Assert.Null(await Resolver().ResolveSlugByHostAsync("shop.example.com"));
        var redirect = await Resolver().ResolveHostRedirectAsync("shop.example.com");
        Assert.NotNull(redirect);
        Assert.Equal(slug, redirect!.Slug);
        Assert.Equal("www.example.com", redirect.PrimaryHost);
        // DTO truth: former stamp on the old address only.
        var list = await Service().ListDomainsAsync();
        var byHost = list.Value!.ToDictionary(d => d.Host);
        Assert.NotNull(byHost["shop.example.com"].FormerPrimaryAtUtc);
        Assert.Null(byHost["www.example.com"].FormerPrimaryAtUtc);
        Assert.Null(byHost["proved.example.com"].FormerPrimaryAtUtc);

        // Proved-but-never-main: does not open, does not redirect.
        Assert.Null(await Resolver().ResolveSlugByHostAsync("proved.example.com"));
        Assert.Null(await Resolver().ResolveHostRedirectAsync("proved.example.com"));
        // Current main is not a redirect source; unknown/lookalike neither.
        Assert.Null(await Resolver().ResolveHostRedirectAsync("www.example.com"));
        Assert.Null(await Resolver().ResolveHostRedirectAsync("shop.example.com.evil.test"));
        _ = provedOnly;

        // Switching back clears the stamp on the re-promoted address
        // and stamps the outgoing one.
        Assert.True((await Service().SetPrimaryDomainAsync(first.Domain.Id)).IsSuccess);
        var back = await Resolver().ResolveHostRedirectAsync("www.example.com");
        Assert.Equal("shop.example.com", back!.PrimaryHost);
        Assert.Null(await Resolver().ResolveHostRedirectAsync("shop.example.com"));
        Assert.Equal(slug, await Resolver().ResolveSlugByHostAsync("shop.example.com"));
    }

    [Fact]
    public async Task Former_main_redirect_stops_without_plan_or_after_proof_lapse()
    {
        await SetupAsync();
        var first = await RegisterVerifiedAsync("shop.example.com");
        var second = await RegisterVerifiedAsync("www.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(first.Domain.Id)).IsSuccess);
        Assert.True((await Service().SetPrimaryDomainAsync(second.Domain.Id)).IsSuccess);
        Assert.NotNull(await Resolver().ResolveHostRedirectAsync("shop.example.com"));

        // Plan without store.custom_domain: neither address opens.
        _entitlements.ScriptBoolean(StoreFeatureKeys.CustomDomain, false);
        Assert.Null(await Resolver().ResolveSlugByHostAsync("www.example.com"));
        Assert.Null(await Resolver().ResolveHostRedirectAsync("shop.example.com"));
        _entitlements.ScriptBoolean(StoreFeatureKeys.CustomDomain, true);

        // Proof absent past grace on the OLD address: no redirect —
        // a transferred domain must not keep sending customers.
        var row = await _db.StoreDomains.IgnoreQueryFilters()
            .SingleAsync(x => x.Host == "shop.example.com");
        row.OwnershipCheckFailedSinceUtc = _time.Now.UtcDateTime.AddDays(-8);
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        Assert.Null(await Resolver().ResolveHostRedirectAsync("shop.example.com"));
    }

    [Fact]
    public async Task Host_resolution_is_exact_and_cross_tenant_safe()
    {
        var slugA = await SetupAsync();
        var a = await RegisterVerifiedAsync("a.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(a.Domain.Id)).IsSuccess);
        var slugB = await SetupAsync(); // second tenant/store
        var b = await RegisterVerifiedAsync("b.example.com");
        Assert.True((await Service().SetPrimaryDomainAsync(b.Domain.Id)).IsSuccess);

        // Each host names exactly its own tenant's slug — never the other's.
        Assert.Equal(slugA, await Resolver().ResolveSlugByHostAsync("a.example.com"));
        Assert.Equal(slugB, await Resolver().ResolveSlugByHostAsync("b.example.com"));
        Assert.NotEqual(slugA, slugB);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("platform")]
    [InlineData("login")]
    [InlineData("pricing")]
    [InlineData("features")]
    [InlineData("contact")]
    [InlineData("privacy")]
    [InlineData("terms")]
    // Storefront sub-pages + auth routes at the root (review fix):
    // each is refused at create/rename and a legacy row carrying it
    // never resolves publicly (assertions in the body below).
    [InlineData("menu")]
    [InlineData("checkout")]
    [InlineData("order")]
    [InlineData("branches")]
    [InlineData("hours")]
    [InlineData("about")]
    [InlineData("ordering-terms")]
    [InlineData("faq")]
    [InlineData("how-it-works")]
    [InlineData("design-system")]
    [InlineData("verify-email")]
    [InlineData("forgot-password")]
    [InlineData("reset-password")]
    [InlineData("activate-employee")]
    [InlineData("change-password")]
    [InlineData("google")]
    public async Task Reserved_names_refused_at_slug_create_and_rename(string reserved)
    {
        // Create: explicit reserved slug refused with the dedicated code.
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var created = await Service().CreateStoreAsync(
            new CreateStoreRequest("Reserved Shop", reserved));
        Assert.False(created.IsSuccess);
        Assert.Equal("store.slug_reserved", created.Failure!.Code);

        // Rename: same refusal, slug unchanged.
        await SetupAsync();
        var renamed = await Service().ChangeSlugAsync(new ChangeStoreSlugRequest(reserved));
        Assert.False(renamed.IsSuccess);
        Assert.Equal("store.slug_reserved", renamed.Failure!.Code);

        // Resolution never clashes: even a legacy row carrying the
        // reserved slug does not resolve as a shop.
        var row = await _db.Stores.IgnoreQueryFilters()
            .OrderByDescending(x => x.CreatedAtUtc).FirstAsync();
        row.Slug = reserved;
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        Assert.Null(await Resolver().GetPublicProfileAsync(
            reserved, _time.Now.UtcDateTime));
    }

    [Fact]
    public async Task Domain_writes_are_owner_only()
    {
        await SetupAsync();
        var manager = Service(new FakeAccess(isOwner: false));
        var refused = await manager.CreateDomainAsync(
            new CreateStoreDomainRequest("shop.example.com"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.forbidden", refused.Failure!.Code);
        Assert.Equal(403, refused.Failure.HttpStatus);

        var owner = Service(new FakeAccess(isOwner: true));
        var created = await owner.CreateDomainAsync(
            new CreateStoreDomainRequest("shop.example.com"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        _dns.Records[created.Value!.Verification.RecordName] =
            new[] { created.Value.Verification.RecordValue };

        // Verify / primary / delete are owner-only too.
        Assert.Equal("store.forbidden",
            (await manager.VerifyDomainAsync(created.Value.Domain.Id)).Failure!.Code);
        Assert.True((await owner.VerifyDomainAsync(created.Value.Domain.Id)).IsSuccess);
        Assert.Equal("store.forbidden",
            (await manager.SetPrimaryDomainAsync(created.Value.Domain.Id)).Failure!.Code);
        Assert.True((await owner.SetPrimaryDomainAsync(created.Value.Domain.Id)).IsSuccess);
        Assert.Equal("store.forbidden",
            (await manager.DeleteDomainAsync(created.Value.Domain.Id)).Failure!.Code);
        Assert.True((await owner.DeleteDomainAsync(created.Value.Domain.Id)).IsSuccess);
    }
}
