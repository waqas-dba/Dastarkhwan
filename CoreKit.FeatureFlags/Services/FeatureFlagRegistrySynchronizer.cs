using System.Text.Json;
using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Domain;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Validation;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.FeatureFlags.Services;

/// <summary>Idempotently applies code-owned flag metadata after database
/// migrations. It inserts missing definitions with safe defaults and only
/// synchronizes registry-owned descriptive fields on existing rows; operator
/// settings, overrides, and history are retained. RetiredInRelease is
/// validated here (release-id format + ordering) and exposed through the
/// DTO/registry read, but deliberately never auto-forces the lifecycle to
/// Retired: removing code in a release and an operator turning the flag
/// off are separate acts, and a metadata sync must not silently change
/// evaluation.</summary>
public sealed class FeatureFlagRegistrySynchronizer(
    FeatureFlagsDbContext db,
    TimeProvider time,
    IFeatureFlagRegistry registry,
    IRlsSystemScope? rls = null)
{
    public async Task SynchronizeAsync(CancellationToken ct = default)
    {
        using var scope = rls?.EnterSystem();
        var definitions = registry.All;
        if (definitions.Count == 0) return;

        foreach (var definition in definitions)
        {
            // Reserved route-segment keys (registry/audit) are named
            // separately so a developer adding one learns why startup
            // refused, instead of a generic invalid-metadata failure.
            if (FeatureFlagShape.IsReservedKey(definition.Key))
                throw new InvalidOperationException(
                    $"Registered feature flag key '{definition.Key}' is reserved: "
                    + "registry and audit are platform feature-flag routes, not flag keys.");
            // A subscription entitlement key can never be a flag key:
            // the two gates are orthogonal (flag = released,
            // entitlement = purchased), and mirroring one as the
            // other would make a plan fact look like a release
            // switch. KnownEntitlementKeys is the source of truth —
            // every key it knows is refused here, with no hand-copied
            // list to drift.
            if (KnownEntitlementKeys.IsKnown(definition.Key))
                throw new InvalidOperationException(
                    $"Registered feature flag key '{definition.Key}' is a subscription "
                    + "entitlement key, not a feature flag key. Entitlements and "
                    + "feature flags are separate gates; register a distinct flag "
                    + "key and declare the entitlement as its dependency instead.");
            if (!FeatureFlagShapeValid(definition))
                throw new InvalidOperationException(
                    $"Registered feature flag '{definition.Key}' has invalid metadata.");
            if (definition.EntitlementKeyDependency is { } dependency)
            {
                if (!KnownEntitlementKeys.TryGet(dependency, out var knownDependency))
                    throw new InvalidOperationException(
                        $"Registered feature flag '{definition.Key}' references unknown entitlement '{dependency}'.");
                // A numeric entitlement (a limit such as branches or
                // employees per branch) is not an on/off gate: read
                // as a boolean it is on for nearly every entitled
                // tenant, a silently wrong gate. Only a Boolean
                // entitlement may be a flag dependency.
                if (knownDependency.Type != EntitlementType.Boolean)
                    throw new InvalidOperationException(
                        $"Registered feature flag '{definition.Key}' depends on numeric "
                        + $"entitlement '{dependency}'. Only an on/off (Boolean) "
                        + "entitlement can be a feature flag dependency.");
            }
        }

        // The flags tables carry FORCE RLS with a system/platform-only
        // policy, and this synchronizer is system work in every
        // environment. The ambient scope above only reaches the
        // database when Access:Rls:Enabled registered the interceptors;
        // with the flag off (the shipped base default, and Development
        // without a local override) rls is null, no GUC is ever set,
        // existing rows are invisible to the read below and the audit
        // insert is rejected 42501 at startup (owner live failure
        // 2026-12-21). Set the system GUC explicitly on this context's
        // own connection so synchronization does not depend on the
        // optional registration; when the interceptors ARE active they
        // sync the same system state and this is a no-op in effect.
        if (!db.Database.IsNpgsql())
        {
            await SynchronizeCoreAsync(definitions, ct);
            return;
        }

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync(SystemGucSql, ct);
            await SynchronizeCoreAsync(definitions, ct);
        }
        finally
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(ResetGucSql, CancellationToken.None);
            }
            catch
            {
                // Connection may be broken; the pool resets it anyway.
                // Never mask the synchronization outcome with cleanup.
            }
            await db.Database.CloseConnectionAsync();
        }
    }

    private const string SystemGucSql =
        "SELECT set_config('app.current_user_id', '', false), "
        + "set_config('app.current_tenant_id', '', false), "
        + "set_config('app.is_platform_admin', 'false', false), "
        + "set_config('app.is_system', 'true', false), "
        + "set_config('app.platform_scope', 'false', false)";

    private const string ResetGucSql =
        "SELECT set_config('app.current_user_id', '', false), "
        + "set_config('app.current_tenant_id', '', false), "
        + "set_config('app.is_platform_admin', 'false', false), "
        + "set_config('app.is_system', 'false', false), "
        + "set_config('app.platform_scope', 'false', false)";

    private async Task SynchronizeCoreAsync(
        IReadOnlyList<RegisteredFeatureFlag> definitions, CancellationToken ct)
    {
        var keys = definitions.Select(x => x.Key).ToArray();
        var rows = await db.Features.Where(x => keys.Contains(x.Key)).ToListAsync(ct);
        var byKey = rows.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var changed = false;
        var now = time.GetUtcNow().UtcDateTime;

        foreach (var definition in definitions)
        {
            if (!byKey.TryGetValue(definition.Key, out var row))
            {
                row = new FeatureFlag
                {
                    Key = definition.Key,
                    Name = definition.Name,
                    Description = definition.Description,
                    OwningModule = definition.OwningModule,
                    Lifecycle = FeatureFlagLifecycle.Proposed,
                    DefaultEnabled = false,
                    Environments = string.Join(",", definition.SupportedEnvironments),
                    EntitlementKeyDependency = definition.EntitlementKeyDependency,
                    IntroducedInRelease = definition.IntroducedInRelease,
                    ConfigRevision = 1,
                    CreatedAtUtc = now,
                    ConcurrencyStamp = Guid.NewGuid(),
                };
                db.Features.Add(row);
                byKey.Add(row.Key, row);
                changed = true;
                db.AuditLogs.Add(new FeatureFlagAuditLog
                {
                    Id = Guid.NewGuid(),
                    FeatureKey = row.Key,
                    Operation = "feature_flag.registered",
                    Reason = "Added automatically from the application feature registry.",
                    AfterJson = Snapshot(row, definition.RetiredInRelease),
                    OccurredAtUtc = now,
                });
                continue;
            }

            var before = Snapshot(row, definition.RetiredInRelease);
            var metadataChanged = row.Name != definition.Name
                || row.Description != definition.Description
                || row.OwningModule != definition.OwningModule
                || row.EntitlementKeyDependency != definition.EntitlementKeyDependency
                || row.IntroducedInRelease != definition.IntroducedInRelease;
            if (!metadataChanged) continue;

            row.Name = definition.Name;
            row.Description = definition.Description;
            row.OwningModule = definition.OwningModule;
            row.EntitlementKeyDependency = definition.EntitlementKeyDependency;
            row.IntroducedInRelease = definition.IntroducedInRelease;
            row.ConfigRevision++;
            row.UpdatedAtUtc = now;
            row.ConcurrencyStamp = Guid.NewGuid();
            db.AuditLogs.Add(new FeatureFlagAuditLog
            {
                Id = Guid.NewGuid(),
                FeatureKey = row.Key,
                Operation = "feature_flag.definition_synchronized",
                Reason = "Updated automatically from the application feature registry.",
                BeforeJson = before,
                AfterJson = Snapshot(row, definition.RetiredInRelease),
                OccurredAtUtc = now,
            });
            changed = true;
        }

        if (!changed) return;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two instances can start together. A racing insert is already
            // synchronized by the winner; accept that case only when every
            // registry key and registry-owned metadata now match. Other
            // database failures still stop startup.
            db.ChangeTracker.Clear();
            var present = await db.Features.AsNoTracking()
                .Where(x => keys.Contains(x.Key)).ToDictionaryAsync(x => x.Key, ct);
            var synchronized = definitions.All(definition => present.TryGetValue(definition.Key, out var row)
                && row.Name == definition.Name
                && row.Description == definition.Description
                && row.OwningModule == definition.OwningModule
                && row.EntitlementKeyDependency == definition.EntitlementKeyDependency
                && row.IntroducedInRelease == definition.IntroducedInRelease);
            if (!synchronized) throw;
        }
    }

    private static bool FeatureFlagShapeValid(RegisteredFeatureFlag definition)
        => FeatureFlagShape.IsValidKey(definition.Key)
           && !string.IsNullOrWhiteSpace(definition.Name)
           && FeatureFlagShape.OwningModules.Contains(definition.OwningModule, StringComparer.Ordinal)
           && !string.IsNullOrWhiteSpace(definition.IntroducedInRelease)
           && definition.SupportedEnvironments.Count > 0
           && definition.SupportedEnvironments.All(FeatureFlagShape.IsValidEnvironment)
           // RetiredInRelease is optional metadata; when present it
           // must be a real release-train id, not free text, and must
           // not precede the introducing release (when that parses).
           && (definition.RetiredInRelease is null
               || FeatureFlagShape.IsValidReleaseId(definition.RetiredInRelease))
           && FeatureFlagShape.ReleaseOrderValid(
               definition.IntroducedInRelease, definition.RetiredInRelease);

    private static string Snapshot(FeatureFlag row, string? retiredInRelease)
        => JsonSerializer.Serialize(new
        {
            key = row.Key,
            name = row.Name,
            description = row.Description,
            owningModule = row.OwningModule,
            lifecycle = row.Lifecycle.ToString(),
            defaultEnabled = row.DefaultEnabled,
            environments = row.Environments,
            killSwitch = row.KillSwitch,
            entitlementKeyDependency = row.EntitlementKeyDependency,
            introducedInRelease = row.IntroducedInRelease,
            retiredInRelease,
            configRevision = row.ConfigRevision,
        });
}
