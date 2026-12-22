using System.Collections.Concurrent;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Subscription.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// VER-STORE-001 regression coverage: branch creation must not exceed a plan
/// limit that was lowered while creates were queued behind the per-store
/// advisory lock. The entitlement answer that decides a create must therefore
/// be resolved INSIDE the lock (after acquiring it), never captured before
/// queueing — a captured pre-downgrade limit let every queued create serialize
/// against the old value.
///
/// Composition mirrors production: a scoped gate per request over ONE shared
/// IMemoryCache and ONE EntitlementGenerationTracker singleton, so a scripted
/// downgrade also raises the same post-commit generation signal Subscription
/// raises (D-101) and the next resolution cannot serve the cached old limit.
///
/// The queued/concurrent cases need the real PostgreSQL advisory lock (it is a
/// no-op on SQLite by design), so they run only when TestDb selected
/// PostgreSQL. CI's store job sets COREKIT_REQUIRE_POSTGRES=1 with a real
/// server, where TestDb throws rather than falling back — the PostgreSQL cases
/// cannot silently vacate there. The sequential downgrade/upgrade/fail-closed
/// cases run on both providers.
/// </summary>
public sealed class StoreBranchLimitConcurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly Guid _actor = Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, byte> _knownTenants = new();
    private readonly ScriptedEntitlementReader _reader = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly EntitlementGenerationTracker _generations = new();
    private int _setupCount;

    public StoreBranchLimitConcurrencyTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        using var db = NewDb(Guid.NewGuid());
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _connection.Dispose();
        _testDb.Dispose();
    }

    // ------------------------------------------------------------------
    // Harness: one DbContext + service + gate per request, shared cache /
    // generation tracker / reader (the production lifetimes).
    // ------------------------------------------------------------------

    private StoreDbContext NewDb(Guid tenantId)
        => new(_options, new TestTenant { Id = tenantId });

    private StoreService Service(StoreDbContext db, Guid tenantId) => new(
        db, new TestTenant { Id = tenantId }, new TestHttpContextAccessor(_actor),
        new TestTime { Now = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero) },
        new FakeTenantIdLookup(new HashSet<Guid>(_knownTenants.Keys)),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_reader, _cache, null, _generations),
        new FakeStoreTenantStatusChecker());

    private async Task<StoreResult<StoreBranchDto>> CreateBranchAsync(
        Guid tenantId, string name, string code, CancellationToken ct = default)
    {
        await using var db = NewDb(tenantId);
        return await Service(db, tenantId).CreateBranchAsync(new CreateBranchRequest(name, code), ct);
    }

    /// <summary>Registers a tenant, scripts its branch limit and creates its
    /// store plus <paramref name="existingBranches"/> branches.</summary>
    private async Task<(Guid TenantId, Guid StoreId)> SetupAsync(decimal limit, int existingBranches)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants[tenantId] = 0;
        _reader.SetLimit(tenantId, limit);
        Guid storeId;
        await using (var db = NewDb(tenantId))
        {
            var store = await Service(db, tenantId).CreateStoreAsync(
                new CreateStoreRequest("Karachi Kitchen", $"kk-{Interlocked.Increment(ref _setupCount)}-{tenantId:N}"));
            Assert.True(store.IsSuccess, store.Failure?.Message);
            storeId = store.Value!.Id;
        }
        for (var i = 0; i < existingBranches; i++)
        {
            var branch = await CreateBranchAsync(tenantId, $"Existing {i}", $"existing-{i}");
            Assert.True(branch.IsSuccess, branch.Failure?.Message);
        }
        return (tenantId, storeId);
    }

    /// <summary>Models a committed Subscription downgrade/upgrade: the new
    /// effective value plus the post-commit generation signal (D-101).</summary>
    private void ChangeLimit(Guid tenantId, decimal? limit)
    {
        _reader.SetLimit(tenantId, limit);
        _generations.NotifyTenantEntitlementChanged(tenantId);
    }

    private async Task<int> BranchCountAsync(Guid tenantId, Guid storeId)
    {
        await using var db = NewDb(tenantId);
        return await db.Branches.CountAsync(
            x => x.StoreId == storeId && x.Status != StoreBranchStatus.Closed);
    }

    private async Task<int> BranchCreatedAuditCountAsync(Guid tenantId, Guid storeId)
    {
        await using var db = NewDb(tenantId);
        return await db.AuditLogs.CountAsync(
            x => x.StoreId == storeId && x.Operation == "branch.created");
    }

    // ------------------------------------------------------------------
    // Sequential semantics (both providers)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Sequential_downgrade_blocks_creation_and_upgrade_reopens_it()
    {
        var (tenantId, storeId) = await SetupAsync(limit: 2, existingBranches: 2);

        ChangeLimit(tenantId, 1); // downgraded below the current count
        var refused = await CreateBranchAsync(tenantId, "One Too Many", "one-too-many");
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branch_limit_reached", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Equal(2, await BranchCountAsync(tenantId, storeId)); // existing untouched

        ChangeLimit(tenantId, 3); // upgraded: the cached refusal must not stick
        var allowed = await CreateBranchAsync(tenantId, "Now Allowed", "now-allowed");
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
        Assert.Equal(3, await BranchCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Sequential_downgrade_to_unconfigured_is_not_entitled_403()
    {
        var (tenantId, storeId) = await SetupAsync(limit: 3, existingBranches: 1);

        ChangeLimit(tenantId, null); // plan no longer grants branches at all
        var refused = await CreateBranchAsync(tenantId, "No Grant", "no-grant");
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branches_not_entitled", refused.Failure!.Code);
        Assert.Equal(403, refused.Failure.HttpStatus);
        Assert.Equal(1, await BranchCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Reader_failure_fails_closed_and_recovery_is_not_cached()
    {
        var (tenantId, storeId) = await SetupAsync(limit: 3, existingBranches: 1);

        _reader.ThrowOnRead = true;
        _generations.NotifyTenantEntitlementChanged(tenantId); // force re-resolution
        var refused = await CreateBranchAsync(tenantId, "During Outage", "during-outage");
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branches_not_entitled", refused.Failure!.Code);
        Assert.Equal(1, await BranchCountAsync(tenantId, storeId));

        _reader.ThrowOnRead = false;
        var recovered = await CreateBranchAsync(tenantId, "After Outage", "after-outage");
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.Equal(2, await BranchCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Refused_create_writes_no_branch_and_no_audit_row()
    {
        var (tenantId, storeId) = await SetupAsync(limit: 1, existingBranches: 1);

        var refused = await CreateBranchAsync(tenantId, "Existing 0 Again", "existing-0");
        Assert.False(refused.IsSuccess);
        Assert.Equal(1, await BranchCountAsync(tenantId, storeId));
        Assert.Equal(1, await BranchCreatedAuditCountAsync(tenantId, storeId));
    }

    // ------------------------------------------------------------------
    // PostgreSQL concurrency (real advisory lock)
    // ------------------------------------------------------------------

    /// <summary>Holds the per-store branch advisory lock from a raw
    /// transaction, exactly as a competing create/SetMain/close would, so
    /// test creates queue behind it deterministically.</summary>
    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Tx)> HoldBranchLockAsync(Guid storeId)
    {
        await using var probe = NewDb(Guid.NewGuid());
        var connection = new NpgsqlConnection(probe.Database.GetConnectionString());
        await connection.OpenAsync();
        var tx = await connection.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, tx);
        cmd.Parameters.AddWithValue("key", $"store:branches:{storeId:N}");
        await cmd.ExecuteNonQueryAsync();
        return (connection, tx);
    }

    private async Task WaitForAdvisoryWaitersAsync(int expected)
    {
        await using var probe = NewDb(Guid.NewGuid());
        await using var connection = new NpgsqlConnection(probe.Database.GetConnectionString());
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted " +
                "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
                connection);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) >= expected) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected {expected} queued advisory-lock waiter(s) within 30s.");
    }

    [Fact]
    public async Task Postgres_queued_creates_revalidate_against_downgraded_limit()
    {
        if (!_testDb.IsPostgres) return; // advisory lock is PostgreSQL-only; CI requires PG
        var (tenantId, storeId) = await SetupAsync(limit: 5, existingBranches: 1);

        var (holder, holderTx) = await HoldBranchLockAsync(storeId);
        await using (holder)
        {
            // Four creates queue behind the held lock. Under the defect each
            // had already captured limit 5 before queueing.
            var queued = Enumerable.Range(0, 4)
                .Select(i => Task.Run(() => CreateBranchAsync(tenantId, $"Queued {i}", $"queued-{i}")))
                .ToArray();
            await WaitForAdvisoryWaitersAsync(4);

            ChangeLimit(tenantId, 2); // downgrade commits while they queue
            await holderTx.CommitAsync();

            var results = await Task.WhenAll(queued);
            Assert.Equal(1, results.Count(r => r.IsSuccess)); // count 1 -> 2 only
            Assert.Equal(3, results.Count(r =>
                !r.IsSuccess && r.Failure!.Code == "store.branch_limit_reached" && r.Failure.HttpStatus == 409));
        }
        Assert.Equal(2, await BranchCountAsync(tenantId, storeId));
        Assert.Equal(2, await BranchCreatedAuditCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Postgres_queued_creates_revalidate_against_revoked_grant()
    {
        if (!_testDb.IsPostgres) return;
        var (tenantId, storeId) = await SetupAsync(limit: 5, existingBranches: 1);

        var (holder, holderTx) = await HoldBranchLockAsync(storeId);
        await using (holder)
        {
            var queued = Enumerable.Range(0, 3)
                .Select(i => Task.Run(() => CreateBranchAsync(tenantId, $"Queued {i}", $"queued-{i}")))
                .ToArray();
            await WaitForAdvisoryWaitersAsync(3);

            ChangeLimit(tenantId, null); // grant revoked while they queue
            await holderTx.CommitAsync();

            var results = await Task.WhenAll(queued);
            Assert.All(results, r =>
            {
                Assert.False(r.IsSuccess);
                Assert.Equal("store.branches_not_entitled", r.Failure!.Code);
                Assert.Equal(403, r.Failure.HttpStatus);
            });
        }
        Assert.Equal(1, await BranchCountAsync(tenantId, storeId));
        Assert.Equal(1, await BranchCreatedAuditCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Postgres_concurrent_creates_stop_exactly_at_the_limit()
    {
        if (!_testDb.IsPostgres) return;
        var (tenantId, storeId) = await SetupAsync(limit: 3, existingBranches: 1);

        var results = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(i => Task.Run(() => CreateBranchAsync(tenantId, $"Racer {i}", $"racer-{i}"))));

        Assert.Equal(2, results.Count(r => r.IsSuccess));
        Assert.Equal(4, results.Count(r =>
            !r.IsSuccess && r.Failure!.Code == "store.branch_limit_reached"));
        Assert.Equal(3, await BranchCountAsync(tenantId, storeId));
        Assert.Equal(3, await BranchCreatedAuditCountAsync(tenantId, storeId));
    }

    [Fact]
    public async Task Postgres_branch_lock_is_per_store_not_global()
    {
        if (!_testDb.IsPostgres) return;
        var (tenantA, storeA) = await SetupAsync(limit: 2, existingBranches: 1);
        var (tenantB, storeB) = await SetupAsync(limit: 2, existingBranches: 1);

        var (holder, holderTx) = await HoldBranchLockAsync(storeA);
        await using (holder)
        {
            var queuedA = Task.Run(() => CreateBranchAsync(tenantA, "A Second", "a-second"));
            await WaitForAdvisoryWaitersAsync(1);

            // Store B must not wait behind store A's lock.
            var createdB = await CreateBranchAsync(tenantB, "B Second", "b-second")
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(createdB.IsSuccess, createdB.Failure?.Message);
            Assert.False(queuedA.IsCompleted);

            await holderTx.CommitAsync();
            var createdA = await queuedA.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(createdA.IsSuccess, createdA.Failure?.Message);
        }
        Assert.Equal(2, await BranchCountAsync(tenantA, storeA));
        Assert.Equal(2, await BranchCountAsync(tenantB, storeB));
    }

    [Fact]
    public async Task Postgres_cancelled_queued_create_rolls_back_and_lock_recovers()
    {
        if (!_testDb.IsPostgres) return;
        var (tenantId, storeId) = await SetupAsync(limit: 3, existingBranches: 1);

        var (holder, holderTx) = await HoldBranchLockAsync(storeId);
        await using (holder)
        {
            using var cts = new CancellationTokenSource();
            var queued = Task.Run(() => CreateBranchAsync(tenantId, "Cancelled", "cancelled", cts.Token));
            await WaitForAdvisoryWaitersAsync(1);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            await holderTx.CommitAsync();
        }

        // Nothing partial survived, and the next create proceeds normally.
        Assert.Equal(1, await BranchCountAsync(tenantId, storeId));
        Assert.Equal(1, await BranchCreatedAuditCountAsync(tenantId, storeId));
        var after = await CreateBranchAsync(tenantId, "After Cancel", "after-cancel");
        Assert.True(after.IsSuccess, after.Failure?.Message);
        Assert.Equal(2, await BranchCountAsync(tenantId, storeId));
    }

    /// <summary>Thread-safe scripted reader: per-tenant numeric limit for
    /// store.max_branches (null = unconfigured), optional throw mode.</summary>
    private sealed class ScriptedEntitlementReader : ISubscriptionEntitlementReader
    {
        private readonly ConcurrentDictionary<Guid, decimal?> _limits = new();
        public volatile bool ThrowOnRead;

        public void SetLimit(Guid tenantId, decimal? limit) => _limits[tenantId] = limit;

        public Task<EffectiveEntitlementDto> GetEntitlementAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
        {
            if (ThrowOnRead) throw new InvalidOperationException("Scripted Subscription outage.");
            var limit = _limits.TryGetValue(tenantId, out var value) ? value : null;
            return Task.FromResult(limit is null
                ? new EffectiveEntitlementDto(featureKey, EntitlementType.Numeric, false, false, null, null)
                : new EffectiveEntitlementDto(featureKey, EntitlementType.Numeric, true, false, null, limit));
        }

        public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new NotSupportedException("Store resolves through GetEntitlementAsync only.");
        public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new NotSupportedException("Banned in Store code (STR-INT-002).");
        public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
            => throw new NotSupportedException("Store resolves through GetEntitlementAsync only.");
        public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
            => throw new NotSupportedException("Store resolves through GetEntitlementAsync only.");
    }
}
