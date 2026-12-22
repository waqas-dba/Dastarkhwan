using CoreKit.Identity.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Legacy-account login (left to the auth mission by Phase 2): accounts
/// created before IdentityNormalizer became the single writer can carry
/// a lowercase NormalizedEmail. Login resolves an email identifier as
/// upper(trim(email)) (D-044), so such a row is unreachable by email
/// while mobile login still works — the exact failure the owner hit on
/// his existing account. Migration
/// 20261212133651_CanonicalizeNormalizedEmail rewrites the row to the
/// canonical form; after it, BOTH identifiers sign in. Fresh-account
/// tests cannot prove this, so the legacy shape is seeded directly.
/// Since 20261221191100 the CHECK constraint
/// CK_Identity_Users_NormalizedEmailCanonical makes the legacy shape
/// unrepresentable on a migrated database; seeding it here uses
/// SQLite's ignore_check_constraints pragma to simulate the
/// pre-migration database the repair migration runs against.
/// </summary>
public sealed class LegacyLoginTests : IDisposable
{
    private const string LegacyEmail = "Legacy.Owner@Example.com";
    private const string LegacyMobile = "+923001000077";
    private const string LegacyPassword = "LegacyPass123!";

    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Legacy_lowercase_normalized_email_refuses_email_until_canonicalized_then_both_identifiers_work()
    {
        await SeedLegacyUserAsync();

        // Pre-migration shape: mobile works, email does not (the bug).
        Assert.True((await LoginAsync("03001000077")).IsSuccess);
        Assert.True((await LoginAsync(LegacyEmail)).IsFailure);
        Assert.True((await LoginAsync(LegacyEmail.ToLowerInvariant())).IsFailure);

        // The migration's rewrite, verbatim in effect (SQLite spelling):
        // NormalizedEmail := upper(trim(Email)) where non-canonical.
        using (var db = _env.NewContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                """UPDATE "Identity_Users" SET "NormalizedEmail" = upper(trim("Email")) WHERE "NormalizedEmail" <> upper(trim("Email"))""");
        }

        // Post-migration: both identifiers sign in, any email casing.
        Assert.True((await LoginAsync(LegacyEmail)).IsSuccess);
        Assert.True((await LoginAsync(LegacyEmail.ToLowerInvariant())).IsSuccess);
        Assert.True((await LoginAsync("03001000077")).IsSuccess);
        Assert.True((await LoginAsync(LegacyMobile)).IsSuccess);
    }

    [Fact]
    public async Task CheckConstraint_RefusesNonCanonicalAscii_ButAllowsNonAscii()
    {
        // A-1: the database itself now refuses the legacy shape for
        // ASCII addresses...
        using (var db = _env.NewContext())
        {
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Email = "Mixed.Case@Example.com",
                NormalizedEmail = "mixed.case@example.com",
                Mobile = "+923001000078",
                NormalizedMobile = "+923001000078",
                PasswordHash = _env.Hasher.Hash(LegacyPassword),
                DisplayName = "Non Canonical",
                IsActive = true,
                EmailConfirmed = true,
                CreatedAt = _env.Time.GetUtcNow().UtcDateTime
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        // ...while a non-ASCII address passes the ASCII-scoped
        // constraint (PG upper() collation vs .NET invariant casing
        // can differ); IdentityNormalizer remains its writer.
        using (var db = _env.NewContext())
        {
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Email = "üser@example.com",
                NormalizedEmail = IdentityNormalizer.NormalizeEmail("üser@example.com"),
                Mobile = "+923001000079",
                NormalizedMobile = "+923001000079",
                PasswordHash = _env.Hasher.Hash(LegacyPassword),
                DisplayName = "Non Ascii",
                IsActive = true,
                EmailConfirmed = true,
                CreatedAt = _env.Time.GetUtcNow().UtcDateTime
            });
            await db.SaveChangesAsync();
        }
    }

    private async Task SeedLegacyUserAsync()
    {
        using var db = _env.NewContext();
        // Pre-migration database shape: the canonical constraint does
        // not exist yet there (see class summary).
        await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON;");
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Email = LegacyEmail,
            // The legacy defect: lowercase, not IdentityNormalizer output.
            NormalizedEmail = LegacyEmail.ToLowerInvariant(),
            Mobile = LegacyMobile,
            NormalizedMobile = LegacyMobile,
            PasswordHash = _env.Hasher.Hash(LegacyPassword),
            DisplayName = "Legacy Owner",
            IsActive = true,
            EmailConfirmed = true,
            CreatedAt = _env.Time.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesAsync();
    }

    private Task<IdentityResult<LoginResponse>> LoginAsync(string identifier)
        => _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = identifier,
            Password = LegacyPassword
        });
}
