using CoreKit.Identity.Common;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Models;
using CoreKit.Identity.Services;
using CoreKit.Identity.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Tests;

/// <summary>
/// B-21(b) (D-128): the self-service deactivation→deletion pipeline — the
/// request leg deactivates the filer's account and records a Pending
/// request; the platform leg executes it under the last-owner and
/// last-administrator protections. Built over the shared TestEnv; the
/// service under test is composed from the env's own fakes, with a
/// controllable deletion guard / administrator provider where a test needs
/// one.
/// </summary>
public sealed class AccountDeletionServiceTests : IDisposable
{
    private readonly TestEnv _env;

    public AccountDeletionServiceTests() => _env = new TestEnv();

    public void Dispose() => _env.Dispose();

    private AccountDeletionService Service(
        IUserDeletionGuard? deletionGuard = null,
        IAdministratorGuard? administratorGuard = null)
        => new(_env.Db, _env.UserRepository, _env.CurrentUser,
            administratorGuard ?? _env.AdministratorGuard,
            deletionGuard ?? _env.UserDeletionGuard,
            _env.Authorizer, _env.EventPublisher, _env.AuditRecorder, _env.Time);

    // A-08: filing requires the filer's current password (step-up).
    private static AccountDeletionRequestInput Input(string password) => new(password);
    private const string StaffPassword = "StaffPass123!";
    private const string OwnerPassword = "OwnerPass123!";

    private sealed class RefusingDeletionGuard : IUserDeletionGuard
    {
        public Task<bool> CanDeleteUserAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    [Fact]
    public async Task Request_deactivates_the_account_and_records_a_pending_request()
    {
        _env.SignInStaff();
        var service = Service();

        var result = await service.RequestAsync(Input(StaffPassword));

        var dto = ResultAssert.Ok(result);
        Assert.Equal(_env.StaffUserId, dto.UserId);
        Assert.Equal(AccountDeletionRequestStatus.Pending, dto.Status);

        // The deactivation leg: the account is inactive immediately. (Read
        // through a fresh context: the guarded deactivation is an
        // ExecuteUpdate, which the seeding context's tracker cannot see.)
        await using var read = _env.NewContext();
        var user = await read.Users.SingleAsync(u => u.Id == _env.StaffUserId);
        Assert.False(user.IsActive);

        // Idempotent: filing again returns the same pending request.
        var again = await service.RequestAsync(Input(StaffPassword));
        var againDto = ResultAssert.Ok(again);
        Assert.Equal(dto.Id, againDto.Id);
        Assert.Equal(1, await _env.Db.AccountDeletionRequests.CountAsync());
    }

    [Fact]
    public async Task Request_without_a_signed_in_user_is_refused()
    {
        _env.SignOut();
        var result = await Service().RequestAsync(Input(StaffPassword));
        ResultAssert.Fails(result, IdentityErrorKind.Forbidden, "access.denied");
    }

    [Fact]
    public async Task Execute_deletes_the_user_and_marks_the_request_executed()
    {
        _env.SignInStaff();
        var requested = await Service().RequestAsync(Input(StaffPassword));
        ResultAssert.Ok(requested);

        _env.SignInOwner();
        var service = Service();
        var pending = ResultAssert.Ok(await service.ListPendingAsync());
        Assert.Single(pending);

        var executed = await service.ExecuteAsync(_env.StaffUserId);
        var dto = ResultAssert.Ok(executed);
        Assert.Equal(AccountDeletionRequestStatus.Executed, dto.Status);
        Assert.Equal(_env.OwnerUserId, dto.ExecutedByUserId);
        Assert.NotNull(dto.ExecutedAtUtc);

        await using var read = _env.NewContext();
        Assert.False(await read.Users.AnyAsync(u => u.Id == _env.StaffUserId));
        // The owner is untouched.
        Assert.True(await read.Users.AnyAsync(u => u.Id == _env.OwnerUserId));
    }

    [Fact]
    public async Task Execute_without_a_pending_request_is_not_found()
    {
        _env.SignInOwner();
        var result = await Service().ExecuteAsync(_env.StaffUserId);
        ResultAssert.Fails(result, IdentityErrorKind.NotFound, "not_found");
        await using var read = _env.NewContext();
        Assert.True(await read.Users.AnyAsync(u => u.Id == _env.StaffUserId));
    }

    [Fact]
    public async Task Execute_is_refused_for_the_last_tenant_owner_and_the_request_stays_pending()
    {
        _env.SignInStaff();
        ResultAssert.Ok(await Service().RequestAsync(Input(StaffPassword)));

        _env.SignInOwner();
        var service = Service(deletionGuard: new RefusingDeletionGuard());
        var result = await service.ExecuteAsync(_env.StaffUserId);

        // §9: an owner of an active tenant cannot be deleted — ownership
        // transfers first. The user and the pending request both survive.
        ResultAssert.Fails(result, IdentityErrorKind.Conflict, "conflict");
        await using var read = _env.NewContext();
        Assert.True(await read.Users.AnyAsync(u => u.Id == _env.StaffUserId));
        var request = await read.AccountDeletionRequests.SingleAsync();
        Assert.Equal(AccountDeletionRequestStatus.Pending, request.Status);
    }

    [Fact]
    public async Task Execute_of_ones_own_deletion_is_forbidden()
    {
        _env.SignInStaff();
        ResultAssert.Ok(await Service().RequestAsync(Input(StaffPassword)));

        // Still signed in as the staff user: nobody executes their own deletion.
        var result = await Service().ExecuteAsync(_env.StaffUserId);
        ResultAssert.Fails(result, IdentityErrorKind.Forbidden, "forbidden");
        await using var read = _env.NewContext();
        Assert.True(await read.Users.AnyAsync(u => u.Id == _env.StaffUserId));
    }

    [Fact]
    public async Task The_last_active_administrator_cannot_request_deletion()
    {
        // The owner is the ONLY platform administrator and is active: the
        // request leg must refuse rather than lock the platform out.
        var provider = new FakePlatformAdministratorProvider
        {
            AdminIds = new[] { _env.OwnerUserId }
        };
        var guard = new AdministratorGuard(provider, _env.UserRepository, _env.Db);
        _env.SignInOwner();

        var result = await Service(administratorGuard: guard).RequestAsync(Input(OwnerPassword));

        ResultAssert.Fails(result, IdentityErrorKind.Conflict, "conflict");
        await using var read = _env.NewContext();
        var user = await read.Users.SingleAsync(u => u.Id == _env.OwnerUserId);
        Assert.True(user.IsActive);
        Assert.Equal(0, await _env.Db.AccountDeletionRequests.CountAsync());
    }
}
