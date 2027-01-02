using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.PostgresSecurity.Tests.Support;
using NpgsqlTypes;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Lane B assurance (2026-12-22): machine inventory of every policied
/// table (109) across the twelve module schemas, with executed CRUD
/// probes as the restricted runtime role for each one — tenant A
/// positive, tenant B negative (and vice versa), no context, unknown
/// tenant guid, and malformed tenant GUC — plus platform/system legs.
///
/// Seeding is generic and metadata-driven (columns, PKs, FKs, check
/// constraints read from the catalogs of the real migrated scratch
/// database): existing two-tenant fixture rows are classified and
/// reused where they already occupy a tenant slot, every other table
/// gets a synthesized row per tenant (or a platform row where the
/// policy has no tenant leg), recursing into FK parents in the same
/// tenant. A table that cannot be seeded, or a probe whose outcome is
/// masked by a unique/FK constraint instead of decided by RLS, must be
/// named in the exact allowlists below with its reason — anything else
/// fails. Set COREKIT_RLS_INVENTORY_OUT=&lt;path&gt; to dump the full
/// machine inventory + per-table probe outcomes as JSON.
/// </summary>
public sealed class AllPolicyTablesRlsTests : PgSecurityTestBase
{
    private static readonly string[] Schemas =
    {
        "identity", "tenant", "access", "subscription", "delivery", "printing",
        "store", "catalog", "orders", "payments", "flags", "notifications",
    };

    // Exact seeding gaps: table -> reason. Empty means every policied
    // table was seeded for both tenants (or platform where tenantless).
    private static readonly Dictionary<string, string> SeedGapAllowlist = new();

    // Exact probe-masking gaps: "table:probe" -> reason, for outcomes a
    // unique/FK constraint decided before RLS could (never a success
    // where RLS should refuse — that always fails).
    private static readonly Dictionary<string, string> MaskedProbeAllowlist = new();

    private sealed record Column(string Name, string Type, bool NotNull, bool Generated);
    private sealed record ForeignKey(string[] Columns, string RefSchema, string RefTable, string[] RefColumns);
    private sealed record Policy(string Name, string Cmd, string Qual, string WithCheck);
    private sealed class TableInfo
    {
        public required string Schema;
        public required string Name;
        public string Qualified => $"{Schema}.{Name}";
        public bool RlsEnabled;
        public bool RlsForced;
        public List<Column> Columns = new();
        public string[] PrimaryKey = Array.Empty<string>();
        public List<ForeignKey> ForeignKeys = new();
        public List<string> Checks = new();
        public List<Policy> Policies = new();
        public Dictionary<string, bool> Grants = new();
        public bool Policied => Policies.Count > 0;

        public bool Leg(string command, bool check, string guc) => Policies.Any(p =>
            (p.Cmd is "ALL" or "*" || p.Cmd == command)
            && (check ? p.WithCheck : p.Qual).Contains(guc, StringComparison.Ordinal));
        public bool TenantLeg(string command, bool check) => Leg(command, check, "app.current_tenant_id");
        public bool AnyTenantLeg => Policies.Any(p =>
            p.Qual.Contains("app.current_tenant_id", StringComparison.Ordinal)
            || p.WithCheck.Contains("app.current_tenant_id", StringComparison.Ordinal));
    }

    private readonly Dictionary<string, TableInfo> _tables = new(StringComparer.Ordinal);
    // (table, tenantKey A/B/P) -> full row values (existing or synthesized)
    private readonly Dictionary<(string, string), Dictionary<string, object?>> _registry = new();
    private readonly List<string> _failures = new();
    private readonly List<object> _inventoryDump = new();
    private NpgsqlConnection _owner = null!;
    private NpgsqlTransaction _seedTx = null!;
    private bool _seeding;
    private int _buildCounter;
    private readonly Dictionary<(string, string), Dictionary<string, object?>?> _probeValues = new();

    private static Guid TenantOf(string key) => key == "B" ? SeedData.TenantB : SeedData.TenantA;
    private static Guid StoreOf(string key) => key == "B" ? SeedData.StoreB : SeedData.StoreA;
    private static Guid BranchOf(string key) => key == "B" ? SeedData.BranchB : SeedData.BranchA;

    [Fact]
    public async Task EveryPolicyTable_TenantAB_NoAndInvalidContext_CrudProbes()
    {
        RequireAvailable();

        await LoadMetadataAsync();
        var policied = _tables.Values.Where(t => t.Policied)
            .OrderBy(t => t.Schema).ThenBy(t => t.Name).ToList();
        var unpolicied = _tables.Values.Where(t => !t.Policied)
            .Select(t => t.Qualified).OrderBy(x => x, StringComparer.Ordinal).ToList();

        // Machine inventory: exactly the startup probe's contract.
        // 90 + SUB_CommissionRates (BILL-03) + 4 BILL-04 commission
        // tables (enablements/accruals/exceptions split policies,
        // sync states system-only) + SUB_CommissionAdjustments
        // (BILL-05 split policies) + 5 BILL-06 commission tables
        // (statements/tenant states/credits/applications split
        // policies, refund drives system-only) + SUB_Agreements
        // (J-09 split policies) + SUB_CommissionDisclosures
        // (CT-03 split policies) + SUB_DefaultPlan +
        // SUB_DefaultPlanChanges (DP, split policies)
        // + NOT_PlatformNotificationReads (platform read state:
        // scope_isolation FOR ALL + platform SELECT leg, FORCE RLS
        // in its migration — the sixth notifications scope table)
        // + CAT_BranchDifferenceBatches (Prices smart batch
        // idempotency record, tenant-direct tenant_isolation)
        // + CAT_MenuActivityEvents + CAT_MenuActivitySeen (menu
        // activity, tenant-direct tenant_isolation).
        Assert.Equal(109, policied.Count);
        Assert.Equal(new[]
        {
            "identity.Identity_AccountDeletionRequests",
            "identity.Identity_AuditLogs",
            "identity.Identity_EmailOutboxMessages",
            "identity.Identity_EmailVerificationTokens",
            "identity.Identity_OutboxMessages",
            "identity.Identity_RefreshTokens",
            "identity.Identity_UserTutorialProgress",
            "identity.Identity_UserTutorialStates",
            "identity.Identity_Users",
            "subscription.SUB_Features",
            "subscription.SUB_PaymentInstructions",
            "subscription.SUB_PlanEntitlements",
            "subscription.SUB_PlanVersions",
            "subscription.SUB_Plans",
            "tenant.TENANT_Tenants",
        }, unpolicied);
        foreach (var table in policied)
        {
            if (!table.RlsEnabled || !table.RlsForced)
                _failures.Add($"{table.Qualified}: ENABLE={table.RlsEnabled} FORCE={table.RlsForced}");
            if (!table.Grants["SELECT"])
                _failures.Add($"{table.Qualified}: runtime role lacks SELECT grant");
        }

        await SeedAllAsync(policied);

        var seededTables = 0;
        foreach (var table in policied)
        {
            var keys = table.AnyTenantLeg ? new[] { "A", "B" } : new[] { "P" };
            var rows = keys.ToDictionary(k => k,
                k => _registry.GetValueOrDefault((table.Qualified, k)));
            if (rows.Values.All(r => r is not null)) seededTables++;
            else if (!SeedGapAllowlist.ContainsKey(table.Qualified))
                _failures.Add($"{table.Qualified}: seeding gap not allowlisted " +
                              $"(missing {string.Join(",", rows.Where(r => r.Value is null).Select(r => r.Key))})");
            await ProbeTableAsync(table, rows);
        }

        var dumpPath = Environment.GetEnvironmentVariable("COREKIT_RLS_INVENTORY_OUT");
        if (!string.IsNullOrWhiteSpace(dumpPath))
        {
            await File.WriteAllTextAsync(dumpPath, JsonSerializer.Serialize(new
            {
                policiedTables = policied.Count,
                unpoliciedByDesign = unpolicied,
                seededTables,
                seedGaps = SeedGapAllowlist,
                maskedProbes = MaskedProbeAllowlist,
                failures = _failures,
                tables = _inventoryDump,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }

        Assert.True(_failures.Count == 0,
            $"{_failures.Count} all-policy-table RLS failure(s); seeded {seededTables}/109:\n"
            + string.Join("\n", _failures));
        Assert.Equal(109 - SeedGapAllowlist.Count, seededTables);
    }

    // ------------------------------------------------------------------
    // Metadata
    // ------------------------------------------------------------------

    private async Task LoadMetadataAsync()
    {
        await using var owner = await Db!.OpenOwnerAsync();

        async Task Query(string sql, Action<NpgsqlDataReader> read)
        {
            await using var cmd = new NpgsqlCommand(sql, owner);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) read(reader);
        }

        var schemaList = string.Join(",", Schemas.Select(s => $"'{s}'"));
        await Query($"""
            SELECT n.nspname, c.relname, c.relrowsecurity, c.relforcerowsecurity
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r','p') AND n.nspname IN ({schemaList})
              AND c.relname NOT LIKE '\_\_%MigrationsHistory'
            """, r =>
        {
            var t = new TableInfo { Schema = r.GetString(0), Name = r.GetString(1),
                RlsEnabled = r.GetBoolean(2), RlsForced = r.GetBoolean(3) };
            _tables[t.Qualified] = t;
        });

        await Query($"""
            SELECT schemaname, tablename, policyname, cmd,
                   COALESCE(qual,''), COALESCE(with_check,'')
            FROM pg_policies WHERE schemaname IN ({schemaList})
            """, r =>
        {
            if (_tables.TryGetValue($"{r.GetString(0)}.{r.GetString(1)}", out var t))
                t.Policies.Add(new Policy(r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        });

        await Query($"""
            SELECT n.nspname, c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
                   a.attnotnull, a.attidentity <> '' OR a.attgenerated <> ''
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE a.attnum > 0 AND NOT a.attisdropped AND n.nspname IN ({schemaList})
            ORDER BY n.nspname, c.relname, a.attnum
            """, r =>
        {
            if (_tables.TryGetValue($"{r.GetString(0)}.{r.GetString(1)}", out var t))
                t.Columns.Add(new Column(r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetBoolean(5)));
        });

        await Query($"""
            SELECT n.nspname, c.relname, array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum
            WHERE i.indisprimary AND n.nspname IN ({schemaList})
            GROUP BY n.nspname, c.relname
            """, r =>
        {
            if (_tables.TryGetValue($"{r.GetString(0)}.{r.GetString(1)}", out var t))
                t.PrimaryKey = r.GetFieldValue<string[]>(2);
        });

        await Query($"""
            SELECT n.nspname, c.relname,
                   (SELECT array_agg(a.attname ORDER BY k.ord)
                      FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                      JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum),
                   rn.nspname, rc.relname,
                   (SELECT array_agg(a.attname ORDER BY k.ord)
                      FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                      JOIN pg_attribute a ON a.attrelid = rc.oid AND a.attnum = k.attnum)
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_class rc ON rc.oid = con.confrelid
            JOIN pg_namespace rn ON rn.oid = rc.relnamespace
            WHERE con.contype = 'f' AND n.nspname IN ({schemaList})
            """, r =>
        {
            if (_tables.TryGetValue($"{r.GetString(0)}.{r.GetString(1)}", out var t))
                t.ForeignKeys.Add(new ForeignKey(
                    r.GetFieldValue<string[]>(2), r.GetString(3), r.GetString(4),
                    r.GetFieldValue<string[]>(5)));
        });

        await Query($"""
            SELECT n.nspname, c.relname, pg_get_constraintdef(con.oid)
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE con.contype = 'c' AND n.nspname IN ({schemaList})
            """, r =>
        {
            if (_tables.TryGetValue($"{r.GetString(0)}.{r.GetString(1)}", out var t))
                t.Checks.Add(r.GetString(2));
        });

        foreach (var table in _tables.Values)
            foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT has_table_privilege('dastarkhwan_app', @t, @p)", owner);
                cmd.Parameters.AddWithValue("t", $"\"{table.Schema}\".\"{table.Name}\"");
                cmd.Parameters.AddWithValue("p", privilege);
                table.Grants[privilege] = (bool)(await cmd.ExecuteScalarAsync())!;
            }
    }

    // ------------------------------------------------------------------
    // Seeding (owner, one transaction, savepoint per attempt)
    // ------------------------------------------------------------------

    private async Task SeedAllAsync(List<TableInfo> policied)
    {
        _owner = await Db!.OpenOwnerAsync();
        _seedTx = await _owner.BeginTransactionAsync();
        _seeding = true;
        try
        {
            await PreloadExistingAsync();
            foreach (var table in policied)
            {
                var keys = table.AnyTenantLeg ? new[] { "A", "B" } : new[] { "P" };
                foreach (var key in keys)
                {
                    if (_registry.ContainsKey((table.Qualified, key))) continue;
                    var row = await SynthesizeAsync(table, key, new HashSet<string>());
                    if (row is not null)
                        _registry[(table.Qualified, key)] = row;
                }
            }
            // Prebuild INSERT-probe rows while the owner transaction is
            // open: fresh FK parents (probe-salted) so unique parent-pair
            // constraints do not mask the RLS verdict.
            foreach (var table in policied)
            {
                var keys = table.AnyTenantLeg ? new[] { "A", "B" } : new[] { "P" };
                foreach (var key in keys)
                    _probeValues[(table.Qualified, key)] = await BuildRowAsync(
                        table, key, attempt: 41, new HashSet<string>(), probe: true);
            }
            await _seedTx.CommitAsync();
        }
        finally
        {
            _seeding = false;
            await _seedTx.DisposeAsync();
            await _owner.DisposeAsync();
        }
    }

    private async Task PreloadExistingAsync()
    {
        foreach (var table in _tables.Values)
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT * FROM \"{table.Schema}\".\"{table.Name}\" LIMIT 50", _owner, _seedTx);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = new Dictionary<string, object?>();
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                var key = Classify(table, row);
                if (key is not null)
                    _registry.TryAdd((table.Qualified, key), row);
                _registry.TryAdd((table.Qualified, "P"), row);
            }
        }
    }

    private static string? Classify(TableInfo table, Dictionary<string, object?> row)
    {
        object? Get(string name) => row.GetValueOrDefault(name);
        if (Get("TenantId") is Guid tenant)
            return tenant == SeedData.TenantA ? "A" : tenant == SeedData.TenantB ? "B" : null;
        if (Get("ScopeType") as string == "tenant" && Get("ScopeId") is Guid scope)
            return scope == SeedData.TenantA ? "A" : scope == SeedData.TenantB ? "B" : null;
        if (Get("ScopeType") as string == "branch" && Get("ScopeId") is Guid branchScope)
            return branchScope == SeedData.BranchA ? "A" : branchScope == SeedData.BranchB ? "B" : null;
        if (Get("StoreId") is Guid store)
            return store == SeedData.StoreA ? "A" : store == SeedData.StoreB ? "B" : null;
        if (Get("BranchId") is Guid branch)
            return branch == SeedData.BranchA ? "A" : branch == SeedData.BranchB ? "B" : null;
        return null;
    }

    private async Task<Dictionary<string, object?>?> SynthesizeAsync(
        TableInfo table, string key, HashSet<string> stack,
        string? registryKey = null, bool probe = false)
    {
        registryKey ??= key;
        if (_registry.TryGetValue((table.Qualified, registryKey), out var existing))
            return existing;
        if (!_seeding) return null;
        if (!stack.Add(table.Qualified + ":" + registryKey))
            return null;
        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var values = await BuildRowAsync(table, key,
                    probe ? 41 + attempt : attempt, stack, probe);
                if (values is null)
                {
                    _seedErrors[table.Qualified] =
                        LastSeedError ?? $"{table.Qualified}: row build failed";
                    return null;
                }
                var inserted = await TryInsertOwnerAsync(table, values);
                if (inserted is not null)
                {
                    _registry[(table.Qualified, registryKey)] = inserted;
                    return inserted;
                }
            }
            return null;
        }
        finally { stack.Remove(table.Qualified + ":" + registryKey); }
    }

    private async Task<Dictionary<string, object?>?> TryInsertOwnerAsync(
        TableInfo table, Dictionary<string, object?> values)
    {
        await using (var sp = new NpgsqlCommand("SAVEPOINT seed_attempt", _owner, _seedTx))
            await sp.ExecuteNonQueryAsync();
        try
        {
            var row = await InsertReturningAsync(_owner, _seedTx, table, values);
            await using var release = new NpgsqlCommand("RELEASE seed_attempt", _owner, _seedTx);
            await release.ExecuteNonQueryAsync();
            return row;
        }
        catch (PostgresException ex) when (ex.SqlState is "23505" or "23514" or "23503" or "22P02" or "22001")
        {
            await using var rollback = new NpgsqlCommand(
                "ROLLBACK TO seed_attempt", _owner, _seedTx);
            await rollback.ExecuteNonQueryAsync();
            await using var release = new NpgsqlCommand("RELEASE seed_attempt", _owner, _seedTx);
            await release.ExecuteNonQueryAsync();
            LastSeedError = $"{table.Qualified}: {ex.SqlState} {ex.ConstraintName} {ex.MessageText}";
            _seedErrors[table.Qualified] = LastSeedError;
            return null;
        }
    }

    private string? LastSeedError;
    private readonly Dictionary<string, string> _seedErrors = new();

    private async Task<Dictionary<string, object?>?> BuildRowAsync(
        TableInfo table, string key, int attempt, HashSet<string> stack, bool probe)
    {
        var salt = $"{table.Name}-{(probe ? "probe" : "seed")}{key}-{attempt}-{++_buildCounter}";
        var values = new Dictionary<string, object?>();
        var fkColumns = new Dictionary<string, (ForeignKey Fk, int Index)>();
        foreach (var fk in table.ForeignKeys)
            for (var i = 0; i < fk.Columns.Length; i++)
                fkColumns[fk.Columns[i]] = (fk, i);

        foreach (var column in table.Columns)
        {
            if (column.Generated) continue;
            if (fkColumns.TryGetValue(column.Name, out var fkRef))
            {
                var (fk, index) = fkRef;
                var refQualified = $"{fk.RefSchema}.{fk.RefTable}";
                if (refQualified == "tenant.TENANT_Tenants")
                {
                    values[column.Name] = TenantOf(key);
                    continue;
                }
                if (fk.Columns.Length > 1
                    && fk.Columns.Any(c => !table.Columns.First(x => x.Name == c).NotNull)
                    && fk.Columns.Where(c => table.Columns.First(x => x.Name == c).NotNull)
                        .All(c => c is "TenantId" or "StoreId" or "BranchId")
                    // BILL-06 credit applications: the XOR shape
                    // check requires StatementId+InvoiceId set
                    // (issuance shape) with MoneyCorrectionId null,
                    // so those two nullable composite legs must
                    // synthesize same-tenant parents instead of
                    // nulling like a current-version pointer.
                    && !(table.Name == "SUB_CommissionCreditApplications"
                        && column.Name is "StatementId" or "InvoiceId"))
                {
                    // Composite FK with a nullable leg (current-version
                    // pointer shape): pointer null, other legs keep
                    // their own tenant/store values; synthesizing a
                    // parent would mismatch the composite key.
                    values[column.Name] = column.NotNull
                        ? ValueFor(table, column, key, attempt, salt) : null;
                    continue;
                }
                if (!column.NotNull && (IsOptionalForeignKey(column.Name)
                    || (column.Name == "BranchId"
                        && table.Columns.Any(c => c.Name == "Scope"))))
                {
                    values[column.Name] = null;
                    continue;
                }
                if (!_tables.TryGetValue(refQualified, out var refTable))
                {
                    values[column.Name] = null;
                    continue;
                }
                var refKey = refTable.AnyTenantLeg && key != "P" ? key : "P";
                if (refTable.AnyTenantLeg && key == "P") refKey = "A";
                Dictionary<string, object?>? parent = null;
                if ((probe || attempt == 2) && _seeding)
                {
                    // Fresh parent chain for INSERT probes; fall back to
                    // the registered parent when a fresh one cannot exist
                    // (e.g. one store per tenant).
                    parent = await SynthesizeAsync(refTable, refKey, stack,
                        registryKey: refKey + (probe ? "-probe" : $"-retry{attempt}"),
                        probe: probe);
                }
                if (parent is null
                    && _registry.TryGetValue((refQualified, refKey), out var registered))
                    parent = registered;
                else if (parent is null && !stack.Contains(refQualified + ":" + refKey))
                    parent = await SynthesizeAsync(refTable, refKey, stack);
                if (parent is null || !parent.TryGetValue(fk.RefColumns[index], out var parentValue)
                    || parentValue is null)
                {
                    if (!column.NotNull) { values[column.Name] = null; continue; }
                    if (fk.Columns.Any(c => !table.Columns.First(x => x.Name == c).NotNull))
                    {
                        // Composite FK with a nullable leg (e.g. customer
                        // policy current-version pointer): the pointer
                        // stays null, the tenant/store legs keep their
                        // own values.
                        values[column.Name] = ValueFor(table, column, key, attempt, salt);
                        continue;
                    }
                    LastSeedError = $"{table.Qualified}.{column.Name}: FK parent {refQualified} unavailable";
                    return null;
                }
                values[column.Name] = parentValue;
                continue;
            }
            values[column.Name] = ValueFor(table, column, key, attempt, salt);
        }
        return values;
    }

    private static bool IsOptionalForeignKey(string name) =>
        name.StartsWith("Parent", StringComparison.Ordinal)
        // BILL-06: invoice-line commission leg stays null on the
        // synthesized Subscription line (shape check pin above).
        || name is "CategoryId" or "RiderId" or "AssignedRiderId"
            or "CommissionStatementId";

    private async Task<Dictionary<string, object?>> InsertReturningAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        TableInfo table, Dictionary<string, object?> values)
    {
        var columns = values.Keys.ToList();
        var sql = $"INSERT INTO \"{table.Schema}\".\"{table.Name}\" " +
                  $"({string.Join(",", columns.Select(c => $"\"{c}\""))}) " +
                  $"VALUES ({string.Join(",", columns.Select((_, i) => $"@p{i}"))}) RETURNING *";
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        for (var i = 0; i < columns.Count; i++)
            AddParameter(cmd, $"p{i}", table.Columns.First(c => c.Name == columns[i]).Type,
                values[columns[i]]);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var row = new Dictionary<string, object?>();
        for (var i = 0; i < reader.FieldCount; i++)
            row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        return row;
    }

    private static void AddParameter(NpgsqlCommand cmd, string name, string pgType, object? value)
    {
        var parameter = cmd.Parameters.Add(name, pgType switch
        {
            "jsonb" => NpgsqlDbType.Jsonb,
            "json" => NpgsqlDbType.Json,
            "uuid" => NpgsqlDbType.Uuid,
            "bytea" => NpgsqlDbType.Bytea,
            "boolean" => NpgsqlDbType.Boolean,
            "smallint" => NpgsqlDbType.Smallint,
            "integer" => NpgsqlDbType.Integer,
            "bigint" => NpgsqlDbType.Bigint,
            _ when pgType.StartsWith("numeric", StringComparison.Ordinal) => NpgsqlDbType.Numeric,
            "double precision" => NpgsqlDbType.Double,
            "real" => NpgsqlDbType.Real,
            "timestamp with time zone" => NpgsqlDbType.TimestampTz,
            "timestamp without time zone" => NpgsqlDbType.Timestamp,
            "date" => NpgsqlDbType.Date,
            "time without time zone" => NpgsqlDbType.Time,
            "interval" => NpgsqlDbType.Interval,
            "inet" => NpgsqlDbType.Inet,
            _ when pgType.StartsWith("character", StringComparison.Ordinal)
                => NpgsqlDbType.Varchar,
            "text" => NpgsqlDbType.Text,
            _ when pgType.EndsWith("[]", StringComparison.Ordinal)
                => NpgsqlDbType.Array | NpgsqlDbType.Text,
            _ => NpgsqlDbType.Unknown,
        });
        parameter.Value = value switch
        {
            null => DBNull.Value,
            long l when pgType is "smallint" or "integer" => (int)l,
            _ => value,
        };
    }

    // ------------------------------------------------------------------
    // Value synthesis
    // ------------------------------------------------------------------

    private object? ValueFor(TableInfo table, Column column, string key, int attempt, string salt)
    {
        var name = column.Name;
        var offset = key == "B" ? 2 : 1;

        if (!column.NotNull && IsNullByDefault(name))
            return null;
        if (!column.NotNull && name is "PolygonJson" or "ActorSource")
            return null;
        if (table.Name == "STO_StoreQrs" && name == "BranchId")
            return null;
        // BILL-03 SUB_CommissionRates: the scope-shape check ties Scope
        // to which key columns are set; synthesize a Branch row (both
        // TenantId and BranchId are populated below) with an open
        // interval, so seed and INSERT-probe rows satisfy the shape,
        // interval and partial-unique constraints and RLS alone
        // decides the probe outcomes.
        if (table.Name == "SUB_CommissionRates" && name == "Scope")
            return "Branch";
        if (table.Name == "SUB_CommissionRates" && name == "EffectiveToUtc")
            return null;
        // BILL-04 SUB_CommissionEnablements: synthesize a CLOSED
        // interval ending after every synthesized FromUtc, so the
        // interval check and the one-open-per-tenant partial unique
        // never mask RLS probe outcomes.
        if (table.Name == "SUB_CommissionEnablements" && name == "ToUtc")
            return new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        // BILL-04 SUB_CommissionAccruals: RateId is synthesized from
        // a parent rate row, so the source must be a table-row leg
        // for the RateId-shape check (null iff PlanVersion/
        // RecoveryOverride) on every attempt.
        if (table.Name == "SUB_CommissionAccruals" && name == "RateSource")
            return "Branch";
        // BILL-05 SUB_CommissionAdjustments: synthesize a
        // ManualCredit row on every attempt. A RefundReversal row
        // cannot seed here: the composite (TenantId, AccrualId) FK
        // has a nullable leg, so the builder above nulls AccrualId
        // (current-version pointer shape) and the reversal-links
        // check then refuses every attempt. Manual shape needs
        // Reason + IdempotencyKey (synthesized text), IsShadow
        // false (BoolFor default) and OrderPaymentId null
        // (refund-shape check), so pin those two and RLS alone
        // decides probes. Reversal-row RLS legs are proven
        // directly in CommissionAdjustmentPgTests.
        if (table.Name == "SUB_CommissionAdjustments" && name == "Kind")
            return "ManualCredit";
        if (table.Name == "SUB_CommissionAdjustments" && name == "OrderPaymentId")
            return null;
        // BILL-06 SUB_CommissionStatements: synthesize a zero-net
        // Canonical statement (totals foot at zero, NotRequired
        // issuance, no invoice/source interval) so the totals/
        // issuance/source shape checks pass and RLS alone
        // decides probes. PeriodEnd pinned after every
        // synthesized PeriodStart.
        if (table.Name == "SUB_CommissionStatements")
        {
            if (name == "Kind") return "Canonical";
            if (name == "Status") return "Issued";
            if (name == "IssuanceState") return "NotRequired";
            if (name == "PeriodEndUtc")
                return new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
            if (name == "DueAtUtc") return null;
            if (name is "GrossCommission" or "ReversalTotal"
                or "ManualAdjustmentNet" or "PreCreditNetAmount"
                or "CommissionCreditApplied" or "OverpaymentCreditApplied"
                or "CreditEarned" or "AmountDueAtIssue"
                or "TrialGrossCommission" or "NonTrialGrossCommission")
                return 0m;
            // CT-08: unique-where-set number nulls so probes are
            // decided by RLS, not the number unique.
            if (name == "StatementNumber") return null;
        }
        // BILL-06 SUB_CommissionCredits: the only source kind;
        // SourceStatementId nulls as a composite pointer leg
        // (unique-where-not-null), Amount synthesizes positive.
        if (table.Name == "SUB_CommissionCredits" && name == "SourceKind")
            return "NegativeStatement";
        // BILL-06 SUB_CommissionTenantStates: stored pattern
        // cycle vocabulary (or null); Monthly keeps the check
        // satisfied on every attempt.
        if (table.Name == "SUB_CommissionTenantStates"
            && name == "SlicePatternCycle")
            return "Monthly";
        // BILL-06 SUB_InvoiceLines commission shape: synthesize
        // the existing Subscription line (no statement leg) so
        // CK_SUB_InvoiceLines_CommissionShape passes and RLS
        // alone decides probes; the commission shape itself is
        // proven in CommissionStatementPgTests.
        if (table.Name == "SUB_InvoiceLines" && name == "LineKind")
            return "Subscription";
        if (table.Name == "SUB_InvoiceLines" && name == "CommissionStatementId")
            return null;
        // J-09 SUB_Agreements: synthesize an open-ended Active
        // agreement. The generic timestamp synthesis gives
        // ValidFromUtc and ValidUntilUtc the same instant, which
        // CK_SUB_Agreements_Validity (ValidUntilUtc > ValidFromUtc)
        // refuses on every attempt — the seeding gap that left this
        // table unseeded for both tenants. Null ValidUntilUtc is
        // the open-ended shape; EndedAtUtc/EndReason stay null to
        // match the Active status the check vocabulary picks first,
        // so RLS alone decides probes.
        if (table.Name == "SUB_Agreements"
            && name is "ValidUntilUtc" or "EndedAtUtc" or "EndReason")
            return null;
        // D-175 SUB_DefaultPlan: singleton config — CK_SUB_DefaultPlan_
        // Singleton pins Id = 1, so seed and INSERT-probe rows must
        // both synthesize 1 (the probe pre-deletes the seeded row
        // under system scope, so the PK cannot mask the RLS verdict;
        // tenant-context inserts still meet the WITH CHECK first).
        if (table.Name == "SUB_DefaultPlan" && name == "Id")
            return 1;
        // CT-03 SUB_CommissionDisclosures (D-176): synthesize a
        // TrialStart consent at a real rate/version so kind/rate/
        // version checks pass and RLS alone decides probes.
        // SubscriptionId nulls (composite pointer leg).
        if (table.Name == "SUB_CommissionDisclosures")
        {
            if (name == "Kind") return "TrialStart";
            if (name == "DisclosureVersion") return 1;
            if (name == "RatePercent") return 3m;
            if (name == "RateSource") return "Plan";
            if (name == "EnablementMode") return "None";
            if (name == "SubscriptionId") return null;
        }

        // Check-constraint vocabulary first for text columns.
        if (IsText(column.Type))
        {
            var allowed = AllowedValues(table, name);
            if (allowed.Count > 0)
            {
                if (name is "ScopeType" or "Scope" && allowed.Contains("tenant"))
                    return key == "P" ? "platform" : "tenant";
                if (name == "ShapeType" && allowed.Contains("circle"))
                    return "circle";
                if (name == "AreaMode" && allowed.Contains("radius"))
                    return "radius";
                return allowed[attempt >= 40 ? 0 : Math.Min(attempt, allowed.Count - 1)];
            }
        }

        switch (name)
        {
            case "TenantId": return TenantOf(key);
            case "StoreId":
                return salt.Contains("-probe", StringComparison.Ordinal)
                    && table.Columns.Any(c => c.Name == "TenantId")
                    ? DeterministicGuid(salt + name) : StoreOf(key);
            case "BranchId":
                return salt.Contains("-probe", StringComparison.Ordinal)
                    && table.Columns.Any(c => c.Name == "TenantId")
                    ? DeterministicGuid(salt + name) : BranchOf(key);
            case "ScopeType": case "Scope": return key == "P" ? "platform" : "tenant";
            case "ScopeId": return key == "P" ? SeedData.PlatformScopeId : TenantOf(key);
            case "PlatformId": return SeedData.PlatformScopeId;
            case "Currency": case "DefaultCurrency": return "PKR";
            case "DefaultLocale": case "Locale": return "en-PK";
            case "Timezone": case "TimeZone": return "Asia/Karachi";
            case "Country": case "CountryCode": return "PK";
            case "Language": return "en";
            case "Email": return $"{Slug(salt)}@dastarkhwan.pk";
            case "NormalizedEmail": return $"{Slug(salt).ToUpperInvariant()}@DASTARKHWAN.PK";
            case "Slug": case "OldSlug": return Slug(salt);
            case "Host": case "Domain": return $"{Slug(salt)}.dastarkhwan.pk";
            case "Phone": case "CustomerPhone": case "Mobile": case "ContactPhone":
                return $"0300123456{offset + attempt % 3}";
            case "Latitude": case "CenterLatitude": return 33.7294m;
            case "Longitude": case "CenterLongitude": return 73.0931m;
            case "ShapeType": return "circle";
            case "RadiusKm": return 5m;
            case "ActorType": return "User";
        }
        if ((name.EndsWith("Hash", StringComparison.Ordinal)
                || name.Contains("Sha256", StringComparison.Ordinal)) && IsText(column.Type))
            return HexHash(salt + name);
        if (name is "Key" or "FeatureKey" && IsText(column.Type))
            return $"pgsec.{Slug(salt)}";
        if (name.StartsWith("Normalized", StringComparison.Ordinal) && IsText(column.Type))
            return Truncate($"PGSEC {salt}".ToUpperInvariant(), column.Type);
        if (name.Contains("Email", StringComparison.Ordinal) && IsText(column.Type))
            return $"{Slug(salt)}@dastarkhwan.pk";
        if (name.Contains("Slug", StringComparison.Ordinal) && IsText(column.Type))
            return Slug(salt);
        if (name.Contains("Url", StringComparison.Ordinal) && IsText(column.Type))
            return $"https://{Slug(salt)}.dastarkhwan.pk/";

        return column.Type switch
        {
            "uuid" => DeterministicGuid(salt + name),
            "boolean" => BoolFor(name, attempt),
            "smallint" or "integer" or "bigint" => IntFor(name, attempt, offset),
            _ when column.Type.StartsWith("numeric", StringComparison.Ordinal)
                || column.Type is "double precision" or "real" => NumericFor(name, offset),
            "timestamp with time zone" => new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
                .AddDays(offset + attempt),
            "timestamp without time zone" => new DateTime(2026, 12, 1).AddDays(offset + attempt),
            "date" => new DateOnly(2026, 12, 1).AddDays(offset + attempt * 7),
            "time without time zone" => name.Contains("Close", StringComparison.Ordinal)
                || name.Contains("End", StringComparison.Ordinal)
                ? new TimeOnly(22, 0) : new TimeOnly(9, 0),
            "interval" => TimeSpan.FromDays(1),
            "jsonb" or "json" => name.Contains("Content", StringComparison.Ordinal) ? "[]" : "{}",
            "bytea" => new byte[] { 1, 2, 3 },
            "inet" => System.Net.IPAddress.Parse("127.0.0.1"),
            _ when column.Type.EndsWith("[]", StringComparison.Ordinal) =>
                column.Type.StartsWith("text", StringComparison.Ordinal)
                || column.Type.StartsWith("character", StringComparison.Ordinal)
                    ? new[] { Slug(salt) } : Array.Empty<string>(),
            _ when IsText(column.Type) => Truncate(TextFor(name, salt, attempt), column.Type),
            _ => Truncate(Slug(salt), column.Type),
        };
    }

    private static bool IsText(string type) =>
        type.StartsWith("character", StringComparison.Ordinal) || type == "text";

    private static bool IsNullByDefault(string name) =>
        name.StartsWith("Deleted", StringComparison.Ordinal)
        || name.StartsWith("Revoked", StringComparison.Ordinal)
        || name.StartsWith("Cancelled", StringComparison.Ordinal)
        || name.StartsWith("Canceled", StringComparison.Ordinal)
        || name is "CompletedAtUtc" or "DeliveredAtUtc" or "PaidAtUtc" or "ReadAtUtc"
            or "AcknowledgedAtUtc" or "ConsumedAtUtc" or "UsedAtUtc" or "ExpiredAtUtc"
            or "ParentId" or "ParentCategoryId";

    private static bool BoolFor(string name, int attempt) => name switch
    {
        "IsActive" or "Enabled" or "IsAvailable" or "IsPublic" or "EmailConfirmed"
            or "DineIn" or "Takeaway" or "DineInEnabled" or "TakeawayEnabled"
            or "WhatsAppOrderingEnabled" or "ReceiptPrintingEnabled" or "ShowLogoOnReceipt"
            or "Active" or "PubliclyDisplayed" or "UnlimitedAllowed" => true,
        _ => false,
    };

    private static long IntFor(string name, int attempt, int offset)
    {
        if (name.Contains("Version", StringComparison.Ordinal)) return 900 + (attempt % 8) * 10 + offset;
        if (name.Contains("Sequence", StringComparison.Ordinal)) return 900 + (attempt % 8) * 10 + offset;
        if (name.Contains("Year", StringComparison.Ordinal)) return 2026;
        if (name.Contains("Month", StringComparison.Ordinal)) return 12;
        if (name.Contains("Port", StringComparison.Ordinal)) return 587;
        if (name.Contains("Accuracy", StringComparison.Ordinal)) return 100;
        if (name.StartsWith("Min", StringComparison.Ordinal)) return 0;
        if (name.StartsWith("Max", StringComparison.Ordinal)) return 3;
        if (name.Contains("Grace", StringComparison.Ordinal)) return 7;
        if (name.Contains("Trial", StringComparison.Ordinal)) return 14;
        if (name.Contains("Radius", StringComparison.Ordinal)) return 5000;
        if (name.Contains("DisplayOrder", StringComparison.Ordinal)) return attempt;
        if (name.Contains("Attempt", StringComparison.Ordinal)) return 0;
        if (name.Contains("Quantity", StringComparison.Ordinal)) return offset;
        if (name.Contains("Day", StringComparison.Ordinal)) return 1;
        if (name.Contains("Hour", StringComparison.Ordinal)) return 9;
        return offset + attempt;
    }

    private static decimal NumericFor(string name, int offset)
    {
        if (name.Contains("Percent", StringComparison.Ordinal)
            || name.Contains("Rate", StringComparison.Ordinal)) return 10m;
        if (name.Contains("Latitude", StringComparison.Ordinal)) return 33.7294m;
        if (name.Contains("Longitude", StringComparison.Ordinal)) return 73.0931m;
        return 100m * offset;
    }

    private static string TextFor(string name, string salt, int attempt) => name switch
    {
        "Status" => "Active",
        "Channel" => "Staff",
        "OrderType" => "Takeaway",
        "PaymentStatus" => "Paid",
        "FulfillmentStatus" => "AwaitingPickup",
        "BillingCycle" => "Monthly",
        "Purpose" => "Renewal",
        "Method" => "Cash",
        "Provider" => "Google",
        "AreaType" => "radius",
        "Type" => "Standard",
        "Kind" => "NewOrder",
        "Code" => Slug(salt),
        "Number" or "OrderNumber" or "InvoiceNumber" => $"PGSEC-{Slug(salt)}",
        _ => $"PgSec {salt}",
    };

    private static List<string> AllowedValues(TableInfo table, string column)
    {
        var values = new List<string>();
        foreach (var check in table.Checks)
        {
            // "Col" = ANY (ARRAY['a'::character varying, 'b'::text]) / "Col" IN (...)
            var match = Regex.Match(check,
                $@"[""']?{Regex.Escape(column)}[""']?\)?(?:::\w+)?\s*(?:=\s*ANY\s*\(\s*\(?\s*ARRAY\[|IN\s*\()([^\])]*)",
                RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            foreach (Match literal in Regex.Matches(match.Groups[1].Value, @"'([^']*)'"))
                if (!values.Contains(literal.Groups[1].Value))
                    values.Add(literal.Groups[1].Value);
        }
        return values;
    }

    private static string Slug(string value) =>
        Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static string Truncate(string value, string pgType)
    {
        var match = Regex.Match(pgType, @"\((\d+)\)");
        if (!match.Success) return value;
        var max = int.Parse(match.Groups[1].Value);
        return value.Length <= max ? value : value[..max];
    }

    private static Guid DeterministicGuid(string seed) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes(seed)));

    private static string HexHash(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    // ------------------------------------------------------------------
    // Probes (runtime role, one rolled-back transaction each)
    // ------------------------------------------------------------------

    private enum Context { TenantA, TenantB, None, InvalidGuid, InvalidFormat, Platform, System }

    private enum PreDelete { None, Children, RowAndChildren }

    private async Task<(long Rows, string? SqlState)> ProbeAsync(
        Context context, string sql, TableInfo table,
        Dictionary<string, object?>? pkRow = null,
        Dictionary<string, object?>? insertValues = null,
        PreDelete preDelete = PreDelete.None,
        Dictionary<string, object?>? seededRow = null)
    {
        await using var connection = await Db!.OpenAppAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task SetContext(Context ctx)
        {
            async Task Set(string name, string value)
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT set_config(@n, @v, true)", connection, transaction);
                cmd.Parameters.AddWithValue("n", name);
                cmd.Parameters.AddWithValue("v", value);
                await cmd.ExecuteNonQueryAsync();
            }
            await Set("app.current_tenant_id", ctx switch
            {
                Context.TenantA => SeedData.TenantA.ToString(),
                Context.TenantB => SeedData.TenantB.ToString(),
                Context.InvalidGuid => Guid.NewGuid().ToString(),
                Context.InvalidFormat => "not-a-guid",
                _ => "",
            });
            await Set("app.is_platform_admin", ctx == Context.Platform ? "true" : "false");
            await Set("app.is_system", ctx == Context.System ? "true" : "false");
            await Set("app.platform_scope", "false");
            await Set("app.current_user_id", SeedData.UserA.ToString());
        }

        if (preDelete != PreDelete.None && seededRow is not null)
        {
            // Clear the seeded row's FK children (and optionally the row
            // itself) under system scope inside this rolled-back
            // transaction, so a unique/FK constraint cannot mask the
            // RLS verdict of the probe that follows. The probe itself
            // then runs under the target context only.
            await SetContext(Context.System);
            await DeleteChildrenAsync(connection, transaction, table, seededRow,
                new HashSet<string>(), depth: 0);
            if (preDelete == PreDelete.RowAndChildren)
            {
                await TryDeleteRowAsync(connection, transaction, table, seededRow);
                if (insertValues is not null)
                    await DeleteMatchingFkRowsAsync(connection, transaction, table, insertValues);
            }
        }
        await SetContext(context);

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        if (pkRow is not null)
            for (var i = 0; i < table.PrimaryKey.Length; i++)
            {
                var column = table.Columns.First(c => c.Name == table.PrimaryKey[i]);
                AddParameter(command, $"pk{i}", column.Type, pkRow[table.PrimaryKey[i]]);
            }
        if (insertValues is not null)
        {
            var columns = insertValues.Keys.ToList();
            for (var i = 0; i < columns.Count; i++)
                AddParameter(command, $"p{i}",
                    table.Columns.First(c => c.Name == columns[i]).Type, insertValues[columns[i]]);
        }
        try
        {
            if (sql.StartsWith("SELECT count", StringComparison.Ordinal))
                return ((long)(await command.ExecuteScalarAsync())!, null);
            return (await command.ExecuteNonQueryAsync(), null);
        }
        catch (PostgresException ex)
        {
            return (-1, ex.ConstraintName is null ? ex.SqlState : $"{ex.SqlState}:{ex.ConstraintName}");
        }
    }

    private async Task DeleteChildrenAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        TableInfo table, Dictionary<string, object?> row,
        HashSet<string> visited, int depth)
    {
        if (depth > 6) return;
        foreach (var child in _tables.Values)
        foreach (var fk in child.ForeignKeys)
        {
            if ($"{fk.RefSchema}.{fk.RefTable}" != table.Qualified) continue;
            if (fk.RefColumns.Any(c => !row.TryGetValue(c, out var v) || v is null)) continue;
            var predicate = string.Join(" AND ",
                fk.Columns.Select((c, i) => $"\"{c}\" = @fk{i}"));
            var childRows = new List<Dictionary<string, object?>>();
            await using (var select = new NpgsqlCommand(
                $"SELECT * FROM \"{child.Schema}\".\"{child.Name}\" WHERE {predicate}",
                connection, transaction))
            {
                for (var i = 0; i < fk.Columns.Length; i++)
                    AddParameter(select, $"fk{i}",
                        child.Columns.First(c => c.Name == fk.Columns[i]).Type,
                        row[fk.RefColumns[i]]);
                try
                {
                    await using var reader = await select.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var childRow = new Dictionary<string, object?>();
                        for (var i = 0; i < reader.FieldCount; i++)
                            childRow[reader.GetName(i)] =
                                reader.IsDBNull(i) ? null : reader.GetValue(i);
                        childRows.Add(childRow);
                    }
                }
                catch (PostgresException) { continue; }
            }
            foreach (var childRow in childRows)
            {
                var identity = child.Qualified + ":"
                    + string.Join(",", child.PrimaryKey.Select(
                        c => childRow.GetValueOrDefault(c)?.ToString() ?? "null"));
                if (!visited.Add(identity)) continue;
                await DeleteChildrenAsync(connection, transaction, child, childRow,
                    visited, depth + 1);
                await TryDeleteRowAsync(connection, transaction, child, childRow);
            }
        }
    }

    /// <summary>
    /// Deletes existing rows of the probe table whose FK columns match
    /// the probe row's FK values (unique parent-pair/triple indexes),
    /// children first, under the system scope already set by the caller.
    /// </summary>
    private async Task DeleteMatchingFkRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        TableInfo table, Dictionary<string, object?> insertValues)
    {
        var fkColumns = table.ForeignKeys
            .Where(fk => fk.Columns.Length == 1
                || fk.Columns.All(c => table.Columns.First(x => x.Name == c).NotNull))
            .SelectMany(fk => fk.Columns)
            .Distinct().Where(c => insertValues.GetValueOrDefault(c) is not null).ToList();
        if (fkColumns.Count == 0) return;
        var predicate = string.Join(" AND ",
            fkColumns.Select((c, i) => $"\"{c}\" = @fk{i}"));
        var rows = new List<Dictionary<string, object?>>();
        await using (var select = new NpgsqlCommand(
            $"SELECT * FROM \"{table.Schema}\".\"{table.Name}\" WHERE {predicate}",
            connection, transaction))
        {
            for (var i = 0; i < fkColumns.Count; i++)
                AddParameter(select, $"fk{i}",
                    table.Columns.First(c => c.Name == fkColumns[i]).Type,
                    insertValues[fkColumns[i]]);
            try
            {
                await using var reader = await select.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var row = new Dictionary<string, object?>();
                    for (var i = 0; i < reader.FieldCount; i++)
                        row[reader.GetName(i)] =
                            reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
            }
            catch (PostgresException) { return; }
        }
        foreach (var row in rows)
        {
            await DeleteChildrenAsync(connection, transaction, table, row,
                new HashSet<string>(), depth: 0);
            await TryDeleteRowAsync(connection, transaction, table, row);
        }
    }

    private async Task TryDeleteRowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        TableInfo table, Dictionary<string, object?> row)
    {
        if (table.PrimaryKey.Length == 0) return;
        await using (var sp = new NpgsqlCommand("SAVEPOINT pre_delete", connection, transaction))
            await sp.ExecuteNonQueryAsync();
        try
        {
            var predicate = string.Join(" AND ",
                table.PrimaryKey.Select((c, i) => $"\"{c}\" = @pk{i}"));
            await using var cmd = new NpgsqlCommand(
                $"DELETE FROM \"{table.Schema}\".\"{table.Name}\" WHERE {predicate}",
                connection, transaction);
            for (var i = 0; i < table.PrimaryKey.Length; i++)
                AddParameter(cmd, $"pk{i}",
                    table.Columns.First(c => c.Name == table.PrimaryKey[i]).Type,
                    row[table.PrimaryKey[i]]);
            await cmd.ExecuteNonQueryAsync();
            await using var release = new NpgsqlCommand(
                "RELEASE pre_delete", connection, transaction);
            await release.ExecuteNonQueryAsync();
        }
        catch (PostgresException)
        {
            await using var rollback = new NpgsqlCommand(
                "ROLLBACK TO pre_delete", connection, transaction);
            await rollback.ExecuteNonQueryAsync();
            await using var release = new NpgsqlCommand(
                "RELEASE pre_delete", connection, transaction);
            await release.ExecuteNonQueryAsync();
        }
    }

    private async Task ProbeTableAsync(
        TableInfo table, Dictionary<string, Dictionary<string, object?>?> rows)
    {
        var outcomes = new Dictionary<string, string>();
        var pkPredicate = string.Join(" AND ",
            table.PrimaryKey.Select((c, i) => $"\"{c}\" = @pk{i}"));
        var qualified = $"\"{table.Schema}\".\"{table.Name}\"";
        var updateColumn = table.Columns.FirstOrDefault(c =>
            !c.Generated && !table.PrimaryKey.Contains(c.Name))?.Name
            ?? table.PrimaryKey.FirstOrDefault();

        void Check(string probe, bool ok, string detail)
        {
            outcomes[probe] = detail;
            if (!ok) _failures.Add($"{table.Qualified}:{probe} {detail}");
        }
        bool Masked(string probe, string? sqlState) =>
            (sqlState?.StartsWith("23505") == true || sqlState?.StartsWith("23503") == true
             || sqlState?.StartsWith("23001") == true)
            && MaskedProbeAllowlist.ContainsKey($"{table.Qualified}:{probe}");

        foreach (var (key, row) in rows)
        {
            if (row is null) { outcomes[$"seed{key}"] = _seedErrors.GetValueOrDefault(table.Qualified) ?? "not seeded"; continue; }
            var own = key == "B" ? Context.TenantB : Context.TenantA;
            var other = key == "B" ? Context.TenantA : Context.TenantB;
            var tenantVisible = key != "P" && table.TenantLeg("SELECT", check: false);

            // SELECT: own / other / none / invalid guid / invalid format / platform / system
            var selectSql = $"SELECT count(*) FROM {qualified} WHERE {pkPredicate}";
            var (ownRows, ownState) = await ProbeAsync(own, selectSql, table, row);
            Check($"select-own-{key}", ownState is null && ownRows == (tenantVisible ? 1 : 0),
                $"rows={ownRows} state={ownState} expected={(tenantVisible ? 1 : 0)}");
            if (key != "P")
            {
                var (otherRows, otherState) = await ProbeAsync(other, selectSql, table, row);
                Check($"select-other-{key}", otherState is null && otherRows == 0,
                    $"rows={otherRows} state={otherState} expected=0");
            }
            foreach (var (context, label) in new[]
            {
                (Context.None, "none"), (Context.InvalidGuid, "invalid-guid"),
                (Context.InvalidFormat, "invalid-format"),
            })
            {
                var (rowsSeen, state) = await ProbeAsync(context, selectSql, table, row);
                Check($"select-{label}-{key}",
                    (state is null && rowsSeen == 0) || state?.StartsWith("22P02") == true,
                    $"rows={rowsSeen} state={state} expected=0-or-22P02");
            }
            var (platformRows, platformState) = await ProbeAsync(Context.Platform, selectSql, table, row);
            var platformExpected = table.Leg("SELECT", false, "app.is_platform_admin") ? 1 : 0;
            Check($"select-platform-{key}",
                platformState is null && platformRows == platformExpected,
                $"rows={platformRows} state={platformState} expected={platformExpected}");
            var (systemRows, systemState) = await ProbeAsync(Context.System, selectSql, table, row);
            var systemExpected = table.Leg("SELECT", false, "app.is_system") ? 1 : 0;
            Check($"select-system-{key}",
                systemState is null && systemRows == systemExpected,
                $"rows={systemRows} state={systemState} expected={systemExpected}");

            if (updateColumn is not null)
            {
                var updateSql = $"UPDATE {qualified} SET \"{updateColumn}\" = \"{updateColumn}\" WHERE {pkPredicate}";
                var (updOwn, updOwnState) = await ProbeAsync(own, updateSql, table, row);
                var updExpected = !table.Grants["UPDATE"] ? "42501"
                    : key != "P" && table.TenantLeg("UPDATE", false) && table.TenantLeg("UPDATE", true) ? "1"
                    : key != "P" && table.TenantLeg("UPDATE", false) ? "42501" : "0-or-42501";
                Check($"update-own-{key}",
                    updExpected == "1" ? updOwn == 1 && updOwnState is null
                    : updExpected == "42501" ? updOwnState?.StartsWith("42501") == true
                    : (updOwn == 0 && updOwnState is null) || updOwnState?.StartsWith("42501") == true,
                    $"rows={updOwn} state={updOwnState} expected={updExpected}");
                foreach (var (context, label) in new[]
                    { (other, "other"), (Context.None, "none"), (Context.InvalidGuid, "invalid-guid") })
                {
                    if (key == "P" && label == "other") continue;
                    var (rowsHit, state) = await ProbeAsync(context, updateSql, table, row);
                    Check($"update-{label}-{key}",
                        (rowsHit == 0 && state is null) || state?.StartsWith("42501") == true || state?.StartsWith("22P02") == true,
                        $"rows={rowsHit} state={state} expected=0-or-denied");
                }
            }

            var deleteSql = $"DELETE FROM {qualified} WHERE {pkPredicate}";
            var (delOwn, delOwnState) = await ProbeAsync(own, deleteSql, table, row,
                preDelete: PreDelete.Children, seededRow: row);
            var delExpected = !table.Grants["DELETE"] ? "42501"
                : key != "P" && table.TenantLeg("DELETE", false) ? "1" : "0-or-42501";
            Check($"delete-own-{key}",
                delExpected == "1"
                    ? (delOwn == 1 && delOwnState is null) || Masked($"delete-own-{key}", delOwnState)
                    : delExpected == "42501" ? delOwnState?.StartsWith("42501") == true
                    : (delOwn == 0 && delOwnState is null) || delOwnState?.StartsWith("42501") == true,
                $"rows={delOwn} state={delOwnState} expected={delExpected}");
            foreach (var (context, label) in new[]
                { (other, "other"), (Context.None, "none"), (Context.InvalidGuid, "invalid-guid") })
            {
                if (key == "P" && label == "other") continue;
                var (rowsHit, state) = await ProbeAsync(context, deleteSql, table, row);
                Check($"delete-{label}-{key}",
                    (rowsHit == 0 && state is null) || state?.StartsWith("42501") == true || state?.StartsWith("22P02") == true,
                    $"rows={rowsHit} state={state} expected=0-or-denied");
            }

            // INSERT: fresh synthesized row owned by this tenant/platform.
            var probeValues = _probeValues.GetValueOrDefault((table.Qualified, key));
            if (probeValues is null)
            {
                Check($"insert-build-{key}", MaskedProbeAllowlist.ContainsKey($"{table.Qualified}:insert-own-{key}"),
                    LastSeedError ?? "probe row build failed");
                continue;
            }
            var insertColumns = probeValues.Keys.ToList();
            var insertSql = $"INSERT INTO {qualified} " +
                $"({string.Join(",", insertColumns.Select(c => $"\"{c}\""))}) " +
                $"VALUES ({string.Join(",", insertColumns.Select((_, i) => $"@p{i}"))})";
            var (insOwn, insOwnState) = await ProbeAsync(own, insertSql, table, insertValues: probeValues,
                preDelete: PreDelete.RowAndChildren, seededRow: row);
            var insExpected = !table.Grants["INSERT"] ? "42501"
                : key != "P" && table.TenantLeg("INSERT", true) ? "1" : "42501";
            Check($"insert-own-{key}",
                insExpected == "1"
                    ? (insOwn == 1 && insOwnState is null) || Masked($"insert-own-{key}", insOwnState)
                    : insOwnState?.StartsWith("42501") == true || Masked($"insert-own-{key}", insOwnState),
                $"rows={insOwn} state={insOwnState} expected={insExpected}");
            foreach (var (context, label) in new[]
                { (other, "other"), (Context.None, "none"), (Context.InvalidGuid, "invalid-guid") })
            {
                if (key == "P" && label == "other") continue;
                var (rowsHit, state) = await ProbeAsync(context, insertSql, table, insertValues: probeValues,
                    preDelete: PreDelete.RowAndChildren, seededRow: row);
                Check($"insert-{label}-{key}",
                    state?.StartsWith("42501") == true || Masked($"insert-{label}-{key}", state),
                    $"rows={rowsHit} state={state} expected=42501");
            }
            var (insSystem, insSystemState) = await ProbeAsync(Context.System, insertSql, table, insertValues: probeValues,
                preDelete: PreDelete.RowAndChildren, seededRow: row);
            var insSystemExpected = table.Grants["INSERT"] && table.Leg("INSERT", true, "app.is_system")
                ? "1" : "42501";
            Check($"insert-system-{key}",
                insSystemExpected == "1"
                    ? (insSystem == 1 && insSystemState is null) || Masked($"insert-system-{key}", insSystemState)
                    : insSystemState?.StartsWith("42501") == true || Masked($"insert-system-{key}", insSystemState),
                $"rows={insSystem} state={insSystemState} expected={insSystemExpected}");
        }

        _inventoryDump.Add(new
        {
            table = table.Qualified,
            policies = table.Policies.Select(p => new { p.Name, p.Cmd }),
            grants = table.Grants,
            tenantLeg = table.AnyTenantLeg,
            outcomes,
        });
    }
}
