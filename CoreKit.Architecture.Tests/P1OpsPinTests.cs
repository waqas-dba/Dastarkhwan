using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// P1 ops pins (audit I): the wiring that only fails silently in
/// production — compose env forwarding, the connection budget, JSON
/// logging, and the deploy script's backup/rollback guards — is pinned
/// so a future edit cannot drop it unnoticed.
/// </summary>
public sealed class P1OpsPinTests
{
    private static string Read(string relative)
    {
        var path = Path.Combine(SolutionInventory.SolutionDir,
            relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Compose_forwards_monitoring_and_database_budget()
    {
        var compose = Read("docker-compose.yml");
        // OPS-01: monitoring sender is wireable by .env alone, blank = off.
        Assert.Contains("Monitoring__IngestUrl: ${MONITORING_INGEST_URL:-}", compose);
        Assert.Contains("Monitoring__IngestKey: ${MONITORING_INGEST_KEY:-}", compose);
        // Pool budget: one shared pool cap forwarded + PG ceiling explicit.
        Assert.Contains("Database__MaxPoolSize: ${DATABASE_MAX_POOL_SIZE:-50}", compose);
        Assert.Contains("max_connections=${PG_MAX_CONNECTIONS:-100}", compose);
        var envExample = Read("docker-compose.env.example");
        foreach (var name in new[]
        {
            "MONITORING_INGEST_URL", "MONITORING_INGEST_KEY",
            "DATABASE_MAX_POOL_SIZE", "PG_MAX_CONNECTIONS",
        })
            Assert.Contains(name + "=", envExample);
    }

    [Fact]
    public void Structured_json_logging_with_scopes_is_configured()
    {
        var appsettings = Read("Dastarkhwan.Web/appsettings.json");
        Assert.Contains("\"FormatterName\": \"json\"", appsettings);
        Assert.Contains("\"IncludeScopes\": true", appsettings);
        var pipeline = Read("Dastarkhwan.Web/Composition/PipelineComposition.cs");
        Assert.Contains("CorrelationIdMiddleware", pipeline);
        Assert.Contains("TenantLogScopeMiddleware", pipeline);
    }

    [Fact]
    public void Deploy_script_backs_up_first_and_guards_migrated_rollback()
    {
        var script = Read("scripts/deploy-pair.sh");
        Assert.Contains("deploy/backup/backup.sh", script);
        Assert.Contains("pre-deploy backup failed; deploy aborted", script);
        Assert.Contains("DK_IMAGE", script);
        Assert.Contains("migrations-applied", script);
        Assert.Contains("ROLLBACK_CONFIRM=schema-compatible", script);
        // Review fix: the pending (new) release is recorded before the
        // health gate so auto-rollback judges ITS migration marker,
        // not the old pair still named by .releases/current; the
        // manifest records the backup set + image identity.
        Assert.Contains("MIGRATIONS_APPLIED", script);
        Assert.Contains("$REL/pending", script);
        Assert.Contains("backup_set", script);
        Assert.Contains("image_digest", script);
    }

    [Fact]
    public void Restore_script_regrants_mirror_create_app_role()
    {
        // Review F-1 (D-173): restore.sh step 3b is the grant mechanism
        // after pg_restore --no-privileges and must mirror
        // create-app-role.sql; it omitted the printing schema, so a
        // restored DB passed verification with no runtime access to
        // printing. Pin the mirror generically: every schema the role
        // script grants must appear on all three restore GRANT lines,
        // and every table it revokes from must appear in restore's
        // revoke arrays.
        var role = Read("docs/database/sql/create-app-role.sql");
        var restore = Read("deploy/backup/restore.sh");

        var schemaLine = role.Split('\n')
            .Single(l => l.StartsWith("GRANT USAGE ON SCHEMA ", StringComparison.Ordinal));
        var schemas = schemaLine["GRANT USAGE ON SCHEMA ".Length..]
            .Split(',').Select(s => s.Trim()).ToArray();
        Assert.NotEmpty(schemas);

        var grantLines = restore.Split('\n')
            .Where(l => l.StartsWith("GRANT ", StringComparison.Ordinal)
                        && l.Contains("SCHEMA", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(3, grantLines.Length);
        foreach (var schema in schemas)
            foreach (var line in grantLines)
                Assert.True(
                    Regex.IsMatch(line, $@"\b{Regex.Escape(schema)}\b"),
                    $"restore.sh GRANT line omits schema '{schema}': {line}");

        var revoked = Regex.Matches(role, @"REVOKE [A-Z, ]+ ON ([a-z]+\.""[^""]+"")")
            .Select(m => m.Groups[1].Value).Distinct().ToArray();
        Assert.NotEmpty(revoked);
        foreach (var table in revoked)
            Assert.Contains($"'{table}'", restore);
    }

    [Fact]
    public void Order_money_paths_serialize_tenant_key_under_advisory_lock()
    {
        // Review fix: tenant-scoped idempotency check-then-insert raced
        // across orders (unique index is only (OrderId, key)); all
        // three money paths must run under the tenant+key lock.
        var helper = Read("CoreKit.Orders/Services/OrderPaymentIdempotency.cs");
        Assert.Contains("pg_advisory_xact_lock(hashtextextended", helper);
        Assert.Contains("orders:payment-idempotency:", helper);
        var service = Read("CoreKit.Orders/Services/OrderService.cs");
        Assert.Equal(2, service.Split("RunTenantKeyLockedAsync").Length - 1);
        Assert.Contains("RunTenantKeyLockedAsync",
            Read("CoreKit.Orders/Services/OrderPaymentFactsReader.cs"));
    }

    [Fact]
    public void Money_idempotency_fingerprint_columns_exist()
    {
        Assert.Contains("CollectIdempotencyFingerprint",
            Read("CoreKit.Payments/Domain/PaymentsEntities.cs"));
        Assert.Contains("IdempotencyFingerprint",
            Read("CoreKit.Orders/Domain/OrderEntities.cs"));
        Assert.Contains("IdempotencyFingerprint",
            Read("CoreKit.Subscription/Domain/SubscriptionEntities.cs"));
    }
}
