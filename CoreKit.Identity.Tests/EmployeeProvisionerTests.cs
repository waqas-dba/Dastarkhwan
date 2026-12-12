namespace CoreKit.Identity.Tests;

/// <summary>D-154 employee provisioning dedupe matrix + activation token
/// lifecycle (hash-only, 72h, single-use, newest-only, generic errors).</summary>
public sealed class EmployeeProvisionerTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenant = Guid.NewGuid();

    public void Dispose() => _env.Dispose();

    // Membership guard fake: the token tenant is an active member
    // unless a test flips AllowMembership (removed/suspended, M5).
    private bool _allowMembership = true;

    private sealed class Guard(Func<Guid, Guid, bool> allow)
        : CoreKit.Identity.Contracts.IEmployeeActivationMembershipGuard
    {
        public Task<bool> IsActiveMemberAsync(
            Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(allow(tenantId, userId));
    }

    private EmployeeAccountProvisioner Svc(IdentityDbContext? db = null)
        => new(db ?? _env.Db, _env.Hasher, _env.AuditRecorder, _env.Time,
            membershipGuard: new Guard((tenantId, _) =>
                _allowMembership && tenantId == _tenant));

    [Fact]
    public async Task Create_PendingAccount_HashOnlyToken_ActivateSetsPasswordAndConfirms()
    {
        var result = await Svc().ProvisionAsync(
            "Ali Cook", "ali@example.com", "0300 1234567", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.Created, result.Status);
        Assert.NotNull(result.ActivationToken);
        Assert.Equal(_env.Time.GetUtcNow().UtcDateTime.AddHours(72), result.ActivationExpiresAt);

        using var read = _env.NewContext();
        var user = await read.Users.SingleAsync(u => u.Id == result.UserId);
        Assert.False(user.EmailConfirmed);
        Assert.True(user.MustChangePassword);
        Assert.True(user.IsActive);
        Assert.Equal("+923001234567", user.NormalizedMobile);
        var tokenRow = await read.AccountActivationTokens.SingleAsync();
        Assert.NotEqual(result.ActivationToken, tokenRow.TokenHash);
        Assert.Equal(OpaqueToken.Hash(result.ActivationToken!), tokenRow.TokenHash);
        Assert.Equal(_tenant, tokenRow.TenantId);
        var versionBefore = user.SecurityVersion;

        var activated = await Svc(_env.NewContext()).ActivateAsync(
            result.ActivationToken!, "MyNewPass123!");
        Assert.True(activated.IsSuccess, activated.Error?.Message);

        using var read2 = _env.NewContext();
        var after = await read2.Users.SingleAsync(u => u.Id == result.UserId);
        Assert.True(after.EmailConfirmed);
        Assert.False(after.MustChangePassword);
        Assert.Equal(versionBefore + 1, after.SecurityVersion);
        Assert.Equal(PasswordCheckResult.Success,
            _env.Hasher.Verify(after.PasswordHash, "MyNewPass123!"));

        // Single-use: replay answers the generic error.
        var replay = await Svc(_env.NewContext()).ActivateAsync(
            result.ActivationToken!, "AnotherPass123!");
        Assert.True(replay.IsFailure);
        Assert.Equal("employee.activation_invalid", replay.Error!.Code);
    }

    [Fact]
    public async Task Dedupe_ExactConfirmedReused_ExactPendingNoToken_CrossMatchConflict_Inactive()
    {
        // Seeded staff: staff@example.com / +923001000002, confirmed.
        var reused = await Svc().ProvisionAsync(
            "Other Name", "staff@example.com", "03001000002", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.ReusedActive, reused.Status);
        Assert.Equal(_env.StaffUserId, reused.UserId);
        Assert.Null(reused.ActivationToken);

        // Cross-match: staff email + owner mobile.
        var cross = await Svc().ProvisionAsync(
            "X", "staff@example.com", "03001000001", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.ContactConflict, cross.Status);
        Assert.Null(cross.UserId);

        // One-match-other-differs.
        var mismatch = await Svc().ProvisionAsync(
            "X", "staff@example.com", "03009998888", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.ContactConflict, mismatch.Status);

        // Inactive exact match.
        var inactive = await Svc().ProvisionAsync(
            "X", "inactive@example.com", "03001000003", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.InactiveAccount, inactive.Status);

        // Pending exact match: no token from provision (takeover guard).
        var created = await Svc().ProvisionAsync(
            "Pending Person", "pending@example.com", "03001112223", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.Created, created.Status);
        var again = await Svc(_env.NewContext()).ProvisionAsync(
            "Pending Person", "pending@example.com", "03001112223", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.ReusedPending, again.Status);
        Assert.Equal(created.UserId, again.UserId);
        Assert.Null(again.ActivationToken);
    }

    [Fact]
    public async Task Reissue_RevokesPrior_ExpiredAndWeakPasswordRejected()
    {
        var created = await Svc().ProvisionAsync(
            "Re Issue", "reissue@example.com", "03004445556", _actor, _tenant);
        var link = await Svc(_env.NewContext()).ReissueActivationAsync(
            created.UserId!.Value, _actor, _tenant);
        Assert.NotNull(link);
        Assert.NotEqual(created.ActivationToken, link!.Token);

        // Old link dead, weak password rejected without consuming new link.
        Assert.True((await Svc(_env.NewContext()).ActivateAsync(
            created.ActivationToken!, "StrongPass123!")).IsFailure);
        var weak = await Svc(_env.NewContext()).ActivateAsync(link.Token, "short");
        Assert.True(weak.IsFailure);
        Assert.Equal("validation.failed", weak.Error!.Code);
        Assert.True((await Svc(_env.NewContext()).ActivateAsync(
            link.Token, "StrongPass123!")).IsSuccess);

        // Activated account gets no further links.
        Assert.Null(await Svc(_env.NewContext()).ReissueActivationAsync(
            created.UserId.Value, _actor, _tenant));
    }

    [Fact]
    public async Task ExpiredToken_GenericError_AndValidation()
    {
        var created = await Svc().ProvisionAsync(
            "Ex Piry", "expiry@example.com", "03007778889", _actor, _tenant);
        _env.Time.Advance(TimeSpan.FromHours(73));
        var result = await Svc(_env.NewContext()).ActivateAsync(
            created.ActivationToken!, "StrongPass123!");
        Assert.True(result.IsFailure);
        Assert.Equal("employee.activation_invalid", result.Error!.Code);

        var invalid = await Svc(_env.NewContext()).ProvisionAsync(
            "", "not-an-email", "123", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.ValidationFailed, invalid.Status);
    }

    [Fact]
    public async Task ConfirmedMustChangePassword_NotPending_NoReissueNoRedemption()
    {
        // Review M4: admin-created account, email verified, password
        // not yet changed (MustChangePassword still set). Pending is
        // strictly !EmailConfirmed — no manager reissue/redemption.
        var created = await Svc().ProvisionAsync(
            "Must Change", "mustchange@example.com", "03005556667", _actor, _tenant);
        Assert.Equal(EmployeeProvisionStatus.Created, created.Status);
        using (var db = _env.NewContext())
        {
            var user = await db.Users.SingleAsync(u => u.Id == created.UserId);
            user.EmailConfirmed = true; // MustChangePassword stays true
            await db.SaveChangesAsync();
        }
        Assert.Null(await Svc(_env.NewContext()).ReissueActivationAsync(
            created.UserId!.Value, _actor, _tenant));
        var redeem = await Svc(_env.NewContext()).ActivateAsync(
            created.ActivationToken!, "TakeoverPass123!");
        Assert.True(redeem.IsFailure);
        Assert.Equal("employee.activation_invalid", redeem.Error!.Code);
    }

    [Fact]
    public async Task Redemption_RequiresLiveMembershipInTokenTenant()
    {
        // Review M5: removed/suspended after issue (guard denies),
        // wrong-tenant binding, and unwired guard all fail closed
        // with the generic error; the link stays redeemable once
        // membership is live again (not consumed by the denial).
        var created = await Svc().ProvisionAsync(
            "Removed Person", "removed@example.com", "03006667778", _actor, _tenant);
        _allowMembership = false;
        var denied = await Svc(_env.NewContext()).ActivateAsync(
            created.ActivationToken!, "StrongPass123!");
        Assert.True(denied.IsFailure);
        Assert.Equal("employee.activation_invalid", denied.Error!.Code);

        var unwired = new EmployeeAccountProvisioner(
            _env.NewContext(), _env.Hasher, _env.AuditRecorder, _env.Time);
        Assert.True((await unwired.ActivateAsync(
            created.ActivationToken!, "StrongPass123!")).IsFailure);

        _allowMembership = true;
        Assert.True((await Svc(_env.NewContext()).ActivateAsync(
            created.ActivationToken!, "StrongPass123!")).IsSuccess);
    }

    [Fact]
    public async Task UpdateDetails_MobileUniqueness()
    {
        var created = await Svc().ProvisionAsync(
            "Up Date", "update@example.com", "03001239876", _actor, _tenant);
        var conflict = await Svc(_env.NewContext()).UpdateDetailsAsync(
            created.UserId!.Value, null, "03001000002", _actor);
        Assert.True(conflict.IsFailure);
        Assert.Equal("employee.contact_conflict", conflict.Error!.Code);

        var ok = await Svc(_env.NewContext()).UpdateDetailsAsync(
            created.UserId.Value, "Updated Name", "03001239877", _actor);
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        using var read = _env.NewContext();
        var user = await read.Users.SingleAsync(u => u.Id == created.UserId);
        Assert.Equal("Updated Name", user.DisplayName);
        Assert.Equal("+923001239877", user.NormalizedMobile);
    }
}
