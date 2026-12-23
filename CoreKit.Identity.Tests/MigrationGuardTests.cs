using System.Reflection;
using CoreKit.Identity.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Shape pins for the two destructive-edge migration guards (external
/// auth report F2/F3). The guards are hand-written SQL inside the
/// migrations, so pin their presence, their ordering (refuse BEFORE
/// anything is dropped or updated) and the absence of the silent-fill
/// default here. Real PostgreSQL enforcement is owner/sandbox
/// evidence, not claimed from these shape tests — the same honesty
/// line as the Delivery/Notifications migration SQL tests.
/// </summary>
public sealed class MigrationGuardTests
{
    /// <summary>
    /// F2: GoogleSignIn Down must refuse before dropping anything
    /// while a Google-only account (NULL PasswordHash) exists, and
    /// must not carry an empty-string default that would silently
    /// fill those rows when the column re-tightens to NOT NULL.
    /// </summary>
    [Fact]
    public void GoogleSignInDown_RefusesBeforeDroppingAnything_WhenPasswordlessAccountsExist()
    {
        var operations = Operations<GoogleSignIn>("Down");

        // Lock first, then the count-and-refuse guard, both before
        // the first table drop.
        var lockIndex = IndexOfSql(operations,
            "LOCK TABLE identity.\"Identity_Users\" IN ACCESS EXCLUSIVE MODE");
        var guardIndex = IndexOfSql(operations, "\"PasswordHash\" IS NULL");
        var firstDropIndex = operations
            .Select((operation, index) => (operation, index))
            .First(x => x.operation is DropTableOperation).index;
        Assert.Equal(0, lockIndex);
        Assert.True(guardIndex > lockIndex, "NULL-hash guard missing after the lock");
        Assert.True(guardIndex < firstDropIndex,
            "NULL-hash guard must run before any table is dropped");

        var guardSql = ((SqlOperation)operations[guardIndex]).Sql;
        Assert.Contains("RAISE EXCEPTION", guardSql);
        Assert.Contains("GoogleSignIn Down refused", guardSql);

        // No silent fill: the re-tightening carries no default at
        // all, so a NULL that slipped past the guard fails loud.
        var alter = operations.OfType<AlterColumnOperation>()
            .Single(o => o.Name == "PasswordHash");
        Assert.False(alter.IsNullable);
        Assert.Null(alter.DefaultValue);
        Assert.Null(alter.DefaultValueSql);
    }

    /// <summary>
    /// F3: the recanonicalize migration must refuse before any
    /// UPDATE while an ASCII Email carries non-space edge
    /// whitespace, because its space-only btrim would rewrite a
    /// correct NormalizedEmail (produced by .NET Trim, which strips
    /// tab/newline/etc.) to include that whitespace.
    /// </summary>
    [Fact]
    public void RecanonicalizeUp_RefusesBeforeAnyUpdate_WhenAsciiEmailHasNonSpaceEdgeWhitespace()
    {
        var operations = Operations<RecanonicalizeNormalizedEmailCheckConstraint>("Up");

        var lockIndex = IndexOfSql(operations,
            "LOCK TABLE identity.\"Identity_Users\" IN ACCESS EXCLUSIVE MODE");
        // Verbatim string: the backslashes are the literal SQL text.
        // Vertical tab must be the unicode escape — PostgreSQL E''
        // strings take a backslash-v literally as the letter v.
        var guardIndex = IndexOfSql(operations,
            @"btrim(""Email"") <> btrim(""Email"", E' \t\n\u000B\f\r')");
        var firstUpdateIndex = IndexOfSql(operations, "UPDATE identity.");
        var constraintIndex = operations
            .Select((operation, index) => (operation, index))
            .First(x => x.operation is AddCheckConstraintOperation).index;

        Assert.Equal(0, lockIndex);
        Assert.True(guardIndex > lockIndex, "whitespace guard missing after the lock");
        Assert.True(firstUpdateIndex > guardIndex,
            "whitespace guard must run before the first UPDATE");
        Assert.True(constraintIndex > guardIndex,
            "whitespace guard must run before the check constraint is added");

        var guardSql = ((SqlOperation)operations[guardIndex]).Sql;
        // ASCII-scoped like the UPDATE and constraint it protects:
        // non-ASCII emails are skipped by both, so they must not
        // block the migration either.
        Assert.Contains("octet_length(\"Email\") = length(\"Email\")", guardSql);
        Assert.Contains("RAISE EXCEPTION", guardSql);
        Assert.Contains(
            "RecanonicalizeNormalizedEmailCheckConstraint refused", guardSql);
        Assert.DoesNotContain(@"\v", guardSql);
    }

    private static IReadOnlyList<MigrationOperation> Operations<TMigration>(string method)
        where TMigration : Migration, new()
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var invoke = typeof(TMigration).GetMethod(
            method, BindingFlags.Instance | BindingFlags.NonPublic)!;
        invoke.Invoke(new TMigration(), new object[] { builder });
        return builder.Operations;
    }

    private static int IndexOfSql(
        IReadOnlyList<MigrationOperation> operations, string fragment)
        => operations
            .Select((operation, index) => (operation, index))
            .Where(x => x.operation is SqlOperation sql
                        && sql.Sql.Contains(fragment, StringComparison.Ordinal))
            .Select(x => x.index)
            .DefaultIfEmpty(-1)
            .First();
}
