using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Custom domains (completion program, A5b): the store's own public
/// hostnames, registered and proven by DNS TXT, promoted to primary by
/// an explicit act. Domain is a Store CAPABILITY, not a module: the
/// rows live beside the store, and the /s/{slug} URL stays the store's
/// canonical address unless an Active primary domain exists (the
/// canonical rule the frontend/host applies — the backend only exposes
/// the data).
///
/// Discipline, mirroring the module's standing rules:
///  - Every operation resolves strictly inside the caller's own store:
///    a domain id from another store or tenant is indistinguishable
///    from a missing one (store.not_found, STR-SEC-002).
///  - Reads need store.view; writes need FRESH store.manage (the D-030
///    service re-check, on top of the endpoint's own requirement).
///  - The host is normalized by StoreDomainHostRules (the one funnel
///    registration and resolution share) and is GLOBALLY unique —
///    checked across tenants by design (the slug-namespace precedent)
///    with UNIQUE(Host) as the race backstop.
///  - The verification token follows the QR doctrine (TableQrToken):
///    256-bit CSPRNG, SHA-256 hash stored, raw value disclosed exactly
///    once in the registration response. Verification hashes each TXT
///    string DNS returns and compares hashes — the raw token never
///    needs to be stored or re-read, and a TXT record that merely
///    CONTAINS the token among other text does not verify (exact match
///    only, so a proof cannot be smuggled into an unrelated record).
///  - Verify distinguishes "DNS answered, proof absent"
///    (store.domain_not_verified 409, state unchanged) from "DNS could
///    not be asked" (store.domain_dns_unreachable 502, state
///    unchanged): a resolver outage must never read as a failed proof.
///  - SetPrimary is the Verified → Active transition: it promotes the
///    domain and demotes the previous primary to Verified in the same
///    save (the partial unique index makes a second primary
///    structurally impossible). Deleting the primary promotes nobody —
///    the store falls back to its slug URL until the owner promotes
///    another domain (no silent canonical change).
/// </summary>
public sealed partial class StoreService
{
    /// <summary>The DNS name the TXT proof is published under.</summary>
    internal static string VerificationRecordName(string host) => $"_dastarkhwan.{host}";

    public async Task<StoreResult<IReadOnlyList<StoreDomainDto>>> ListDomainsAsync(CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<IReadOnlyList<StoreDomainDto>>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await StoreStoreAsync<IReadOnlyList<StoreDomainDto>>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var rows = await _db.StoreDomains.AsNoTracking()
            .Where(x => x.StoreId == store!.Id)
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        return StoreResult<IReadOnlyList<StoreDomainDto>>.Success(rows.Select(ToDomainDto).ToArray());
    }

    public async Task<StoreResult<CreateStoreDomainResult>> CreateDomainAsync(
        CreateStoreDomainRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<CreateStoreDomainResult>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<CreateStoreDomainResult>("store.validation", "Domain details are required.");
        var (store, storeFailure) = await StoreStoreAsync<CreateStoreDomainResult>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;

        if (await FirstValidationErrorAsync(_createDomainValidator, request, ct) is { } validation)
            return Fail<CreateStoreDomainResult>("store.validation", validation);
        var host = StoreDomainHostRules.TryNormalize(request.Host, out var normalized) ? normalized : null;
        if (host is null) return Fail<CreateStoreDomainResult>("store.validation", "The domain is not a valid hostname.");

        // Global uniqueness (the slug-namespace precedent): another
        // tenant's domain blocks registration exactly like this store's
        // own duplicate — one answer, store.domain_taken, either way.
        if (await _db.StoreDomains.AsPlatformAdmin().AnyAsync(x => x.Host == host, ct))
            return Fail<CreateStoreDomainResult>("store.domain_taken",
                "That domain is already registered to a store.", 409);

        var rawToken = TableQrToken.Generate();
        var row = new StoreDomain
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store!.Id, Host = host,
            VerificationTokenHash = TableQrToken.Hash(rawToken),
            Status = StoreDomainStatus.Pending, IsPrimary = false,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.StoreDomains.Add(row);
        StageAudit(store, "store.domain_created", $"Domain '{host}' registered.");
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<CreateStoreDomainResult>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A registration that raced past the check lost to UNIQUE(Host).
            _db.ChangeTracker.Clear();
            return Fail<CreateStoreDomainResult>("store.domain_taken",
                "That domain is already registered to a store.", 409);
        }
        _logger?.LogInformation("Custom domain {Host} registered for store {StoreId} of tenant {TenantId}.",
            host, store.Id, tenantId);
        return StoreResult<CreateStoreDomainResult>.Success(new CreateStoreDomainResult(
            ToDomainDto(row),
            new StoreDomainVerificationDto("TXT", VerificationRecordName(host), rawToken)));
    }

    public async Task<StoreResult<StoreDomainDto>> VerifyDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        // Already proven: verify is idempotent — an Active or Verified
        // domain answers success without another DNS round-trip.
        if (row.Status is StoreDomainStatus.Verified or StoreDomainStatus.Active)
            return StoreResult<StoreDomainDto>.Success(ToDomainDto(row));

        if (_txtResolver is null)
            return Fail<StoreDomainDto>("store.domain_dns_unreachable",
                "Domain verification is unavailable right now; try again later.", 502);
        IReadOnlyList<string> records;
        try
        {
            records = await _txtResolver.GetTxtRecordsAsync(VerificationRecordName(row.Host), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning("DNS TXT lookup failed for domain {DomainId} (host {Host}): {Error}",
                row.Id, row.Host, ex.GetType().Name);
            return Fail<StoreDomainDto>("store.domain_dns_unreachable",
                "The domain's DNS records could not be checked right now; try again later.", 502);
        }

        // Hash comparison: the raw token is never stored, so each
        // published string is hashed and compared against the stored
        // hash. Exact match only.
        var proven = records.Any(record => TableQrToken.Hash(record.Trim()) == row.VerificationTokenHash);
        if (!proven)
            return Fail<StoreDomainDto>("store.domain_not_verified",
                "The verification TXT record was not found yet; DNS changes can take a while to propagate.", 409);

        row.Status = StoreDomainStatus.Verified;
        row.VerifiedAtUtc = UtcNow;
        Touch(row);
        StageAudit(store!, "store.domain_verified", $"Domain '{row.Host}' verified.");
        if (await TrySaveAsync<StoreDomainDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Custom domain {Host} verified for store {StoreId} of tenant {TenantId}.",
            row.Host, store!.Id, tenantId);
        return StoreResult<StoreDomainDto>.Success(ToDomainDto(row));
    }

    public async Task<StoreResult<StoreDomainDto>> SetPrimaryDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        if (row.Status == StoreDomainStatus.Pending)
            return Fail<StoreDomainDto>("store.invalid_transition",
                "Verify the domain before making it primary.", 409);
        if (row.IsPrimary && row.Status == StoreDomainStatus.Active)
            return StoreResult<StoreDomainDto>.Success(ToDomainDto(row)); // no change

        // Demote-then-promote as TWO saves inside one transaction (the
        // SetMainBranchAsync pattern): the partial unique index on
        // (StoreId) WHERE IsPrimary is checked per statement, so a
        // single save carrying both flips can violate it mid-flight.
        // The outgoing primary falls back to Verified (still proven —
        // resolution honours Active only, so it stops resolving when
        // this transaction commits).
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var current = await _db.StoreDomains
                    .FirstOrDefaultAsync(x => x.StoreId == store!.Id && x.IsPrimary && x.Id != row.Id, ct);
                if (current is not null)
                {
                    current.IsPrimary = false;
                    current.Status = StoreDomainStatus.Verified;
                    Touch(current);
                    await _db.SaveChangesAsync(ct);
                }
                row.IsPrimary = true;
                row.Status = StoreDomainStatus.Active;
                Touch(row);
                StageAudit(store!, "store.domain_primary_set", $"Domain '{row.Host}' set as primary.");
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return StoreResult<StoreDomainDto>.Success(ToDomainDto(row));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreDomainDto>();
        }
    }

    public async Task<StoreResult<StoreDomainDto>> DeleteDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        var dto = ToDomainDto(row);
        _db.StoreDomains.Remove(row);
        // Deleting the primary promotes nobody (see the class comment):
        // the audit row is the record of the canonical change.
        StageAudit(store!, "store.domain_deleted", $"Domain '{row.Host}' deleted.");
        if (await TrySaveAsync<StoreDomainDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreDomainDto>.Success(dto);
    }

    // Store resolution for the domain surface: like BranchStoreAsync but
    // WITHOUT the Closed-store freeze — a Closed store's domains are its
    // public identity records, and the owner must be able to release a
    // hostname (delete) or inspect it after closing; registration on a
    // Closed store is harmless configuration that resolves nothing
    // (resolution also requires the storefront's own visibility rules
    // to serve the slug — a Closed store's profile never resolves).

    private async Task<(Domain.Store? Row, StoreResult<T>? Failure)> StoreStoreAsync<T>(
        Guid tenantId, CancellationToken ct)
    {
        var store = await CurrentStoreRowAsync(tenantId, ct);
        return store is null
            ? (null, Fail<T>("store.not_found", "This tenant has no store yet.", 404))
            : (store, null);
    }

    /// <summary>Store-scoped domain resolution (STR-SEC-002): by
    /// (StoreId, DomainId) with StoreId from the caller's own store — a
    /// foreign domain answers exactly like a missing one.</summary>
    private Task<StoreDomain?> DomainRowAsync(Domain.Store store, Guid domainId, CancellationToken ct)
        => _db.StoreDomains.FirstOrDefaultAsync(x => x.Id == domainId && x.StoreId == store.Id, ct);

    private static StoreResult<StoreDomainDto> DomainNotFound()
        => Fail<StoreDomainDto>("store.not_found", "Domain was not found.", 404);

    private void Touch(StoreDomain row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static StoreDomainDto ToDomainDto(StoreDomain row) => new(
        row.Id, row.Host, row.Status, row.IsPrimary, row.CreatedAtUtc, row.VerifiedAtUtc);
}
