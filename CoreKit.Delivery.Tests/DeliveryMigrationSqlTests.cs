using System.Reflection;
using CoreKit.Delivery.Persistence.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>H1 pin: the Initial migration puts the delivery tables under
/// FORCE RLS and then backfills from FORCE-RLS Store/Orders tables, so it
/// must enter system scope (SET LOCAL app.is_system) BEFORE the backfill
/// statements — otherwise the backfill is refused / reads zero rows
/// under the runtime role.</summary>
public sealed class DeliveryMigrationSqlTests
{
    [Fact]
    public void Initial_migration_enters_system_scope_before_backfill()
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var up = typeof(InitialDeliveryModule).GetMethod("Up",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        up.Invoke(new InitialDeliveryModule(), new object[] { builder });
        var sql = builder.Operations.OfType<SqlOperation>().Select(o => o.Sql).ToArray();

        var setLocal = Array.FindIndex(sql,
            s => s.Contains("SET LOCAL app.is_system = 'true'"));
        var backfill = Array.FindIndex(sql,
            s => s.Contains("INSERT INTO delivery."));
        Assert.True(setLocal >= 0, "SET LOCAL app.is_system missing");
        Assert.True(backfill > setLocal,
            "backfill must run after entering system scope");
    }
}
