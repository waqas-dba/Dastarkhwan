using CoreKit.Identity.Models;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Bilingual tutorials Phase B (design 04 §3): per-account tutorial
/// state/progress beside /me. What this protects: the no-row defaults
/// (welcome unseen, reading creates nothing), lazy upsert semantics for
/// language/welcome/remind/dismissed, progress upsert+complete+resume,
/// the validation bounds (language, welcome vocabulary, remind window,
/// key format, step range, per-user row cap), other-user isolation
/// (sub-claim scoping — one account never sees another's rows), and the
/// inactive/anonymous 401 (GetCurrentUser precedent).
/// </summary>
public sealed class UserTutorialServiceTests
{
    private static UserTutorialService Service(TestEnv env)
        => new(env.Db, env.CurrentUser, env.Time);

    private static DateTime Now(TestEnv env) => env.Time.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Get_WithNoRow_AnswersDefaults_AndCreatesNothing()
    {
        using var env = new TestEnv();
        env.SignInOwner();

        var result = await Service(env).GetMyTutorialsAsync();

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value.Language);
        Assert.Equal("unseen", result.Value.WelcomeState);
        Assert.Null(result.Value.WelcomeRemindAfterUtc);
        Assert.Empty(result.Value.Progress);
        Assert.Empty(await env.Db.UserTutorialStates.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Put_LanguageAndDismissed_PersistAndReturnFullState()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);

        var result = await service.UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            Language = "ur",
            WelcomeState = "dismissed"
        });

        Assert.True(result.IsSuccess);
        Assert.Equal("ur", result.Value.Language);
        Assert.Equal("dismissed", result.Value.WelcomeState);
        Assert.Null(result.Value.WelcomeRemindAfterUtc);

        var reread = await service.GetMyTutorialsAsync();
        Assert.Equal("ur", reread.Value.Language);
        Assert.Equal("dismissed", reread.Value.WelcomeState);
        var row = Assert.Single(await env.Db.UserTutorialStates.AsNoTracking().ToListAsync());
        Assert.Equal(Now(env), row.WelcomeUpdatedAtUtc);
    }

    [Fact]
    public async Task Put_PartialUpdate_LeavesOtherFieldsUnchanged()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);
        await service.UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            Language = "ur",
            WelcomeState = "dismissed"
        });

        var result = await service.UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { Language = "en" });

        Assert.True(result.IsSuccess);
        Assert.Equal("en", result.Value.Language);
        Assert.Equal("dismissed", result.Value.WelcomeState);
    }

    [Fact]
    public async Task Put_Remind_StoresTime_AndDismissedClearsIt()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);
        var remindAt = Now(env).AddDays(3);

        var reminded = await service.UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            WelcomeState = "remind",
            WelcomeRemindAfterUtc = remindAt
        });
        Assert.True(reminded.IsSuccess);
        Assert.Equal("remind", reminded.Value.WelcomeState);
        Assert.Equal(remindAt, reminded.Value.WelcomeRemindAfterUtc);

        var dismissed = await service.UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { WelcomeState = "dismissed" });
        Assert.True(dismissed.IsSuccess);
        Assert.Null(dismissed.Value.WelcomeRemindAfterUtc);
    }

    [Fact]
    public async Task Put_RemindTimeAlone_MeansRemind()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var remindAt = Now(env).AddHours(6);

        var result = await Service(env).UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { WelcomeRemindAfterUtc = remindAt });

        Assert.True(result.IsSuccess);
        Assert.Equal("remind", result.Value.WelcomeState);
        Assert.Equal(remindAt, result.Value.WelcomeRemindAfterUtc);
    }

    [Fact]
    public async Task Put_Unseen_ReoffersWelcome_AndClearsRemind()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);
        await service.UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            WelcomeState = "remind",
            WelcomeRemindAfterUtc = Now(env).AddDays(1)
        });

        var result = await service.UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { WelcomeState = "unseen" });

        Assert.True(result.IsSuccess);
        Assert.Equal("unseen", result.Value.WelcomeState);
        Assert.Null(result.Value.WelcomeRemindAfterUtc);
    }

    [Theory]
    [InlineData("fr", null, null)]                 // language outside en|ur
    [InlineData("EN", null, null)]                 // vocabulary is exact lowercase
    [InlineData(null, "later", null)]              // welcome state outside the vocabulary
    [InlineData(null, "remind", null)]             // remind without a time
    [InlineData(null, "dismissed", 3)]             // remind time with a non-remind state
    [InlineData(null, "remind", -1)]               // remind time in the past
    [InlineData(null, "remind", 31)]               // remind time beyond 30 days
    public async Task Put_InvalidState_IsRefused(
        string? language, string? welcomeState, int? remindDaysFromNow)
    {
        using var env = new TestEnv();
        env.SignInOwner();

        var result = await Service(env).UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            Language = language,
            WelcomeState = welcomeState,
            WelcomeRemindAfterUtc = remindDaysFromNow is { } days ? Now(env).AddDays(days) : null
        });

        Assert.True(result.IsFailure);
        Assert.Equal(IdentityErrorKind.Validation, result.Error!.Kind);
        Assert.Equal("validation.failed", result.Error.Code);
        Assert.Empty(await env.Db.UserTutorialStates.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Progress_UpsertCompleteResume_AndReopen()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);

        var started = await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 2 });
        Assert.True(started.IsSuccess);
        Assert.Equal("owner.create-menu.v1", started.Value.TutorialKey);
        Assert.Equal(2, started.Value.CurrentStep);
        Assert.Null(started.Value.CompletedAtUtc);
        Assert.Equal(Now(env), started.Value.LastViewedAtUtc);

        env.Time.Advance(TimeSpan.FromHours(1));
        var completed = await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 5, Completed = true });
        Assert.True(completed.IsSuccess);
        Assert.Equal(5, completed.Value.CurrentStep);
        Assert.Equal(Now(env), completed.Value.CompletedAtUtc);

        // A later completed write keeps the first completion time.
        env.Time.Advance(TimeSpan.FromHours(1));
        var again = await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 5, Completed = true });
        Assert.Equal(completed.Value.CompletedAtUtc, again.Value.CompletedAtUtc);
        Assert.Equal(Now(env), again.Value.LastViewedAtUtc);

        // Resume point is readable through the full state, one row only.
        var state = await service.GetMyTutorialsAsync();
        var row = Assert.Single(state.Value.Progress);
        Assert.Equal(5, row.CurrentStep);
        Assert.NotNull(row.CompletedAtUtc);

        // Completed=false reopens the tutorial at the given step.
        var reopened = await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 1, Completed = false });
        Assert.True(reopened.IsSuccess);
        Assert.Equal(1, reopened.Value.CurrentStep);
        Assert.Null(reopened.Value.CompletedAtUtc);
    }

    [Theory]
    [InlineData("Owner.CreateMenu", 1)]            // uppercase not allowed
    [InlineData("-leading-dash", 1)]               // must start alphanumeric
    [InlineData("has space", 1)]
    [InlineData("", 1)]
    [InlineData("ok.key", -1)]                    // step below range
    [InlineData("ok.key", 201)]                   // step above range
    public async Task Progress_InvalidKeyOrStep_IsRefused(string key, int step)
    {
        using var env = new TestEnv();
        env.SignInOwner();

        var result = await Service(env).UpdateMyTutorialProgressAsync(
            key, new UpdateUserTutorialProgressRequest { CurrentStep = step });

        Assert.True(result.IsFailure);
        Assert.Equal(IdentityErrorKind.Validation, result.Error!.Kind);
        Assert.Empty(await env.Db.UserTutorialProgress.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Progress_BeyondRowCap_NewKeyRefused_ExistingKeyStillUpdates()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var now = Now(env);
        env.Db.UserTutorialProgress.AddRange(Enumerable.Range(0, UserTutorialService.MaxProgressRowsPerUser)
            .Select(i => new UserTutorialProgress
            {
                UserId = env.OwnerUserId,
                TutorialKey = $"tutorial-{i}.v1",
                CurrentStep = 0,
                LastViewedAtUtc = now
            }));
        await env.Db.SaveChangesAsync();
        var service = Service(env);

        var refused = await service.UpdateMyTutorialProgressAsync(
            "one.too-many.v1", new UpdateUserTutorialProgressRequest { CurrentStep = 1 });
        Assert.True(refused.IsFailure);
        Assert.Equal(IdentityErrorKind.Validation, refused.Error!.Kind);

        var existing = await service.UpdateMyTutorialProgressAsync(
            "tutorial-0.v1", new UpdateUserTutorialProgressRequest { CurrentStep = 3 });
        Assert.True(existing.IsSuccess);
        Assert.Equal(3, existing.Value.CurrentStep);
    }

    [Fact]
    public async Task OtherUser_SeesOnlyTheirOwnStateAndProgress()
    {
        using var env = new TestEnv();
        var service = Service(env);

        env.SignInOwner();
        await service.UpdateMyTutorialsAsync(new UpdateUserTutorialsRequest
        {
            Language = "ur",
            WelcomeState = "dismissed"
        });
        await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 4, Completed = true });

        env.SignInStaff();
        var staff = await service.GetMyTutorialsAsync();
        Assert.True(staff.IsSuccess);
        Assert.Null(staff.Value.Language);
        Assert.Equal("unseen", staff.Value.WelcomeState);
        Assert.Empty(staff.Value.Progress);

        // The same key under the other account is a separate row and
        // never disturbs the owner's.
        await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 1 });

        env.SignInOwner();
        var owner = await service.GetMyTutorialsAsync();
        var row = Assert.Single(owner.Value.Progress);
        Assert.Equal(4, row.CurrentStep);
        Assert.NotNull(row.CompletedAtUtc);
    }

    [Fact]
    public async Task InactiveUser_AllOperationsRefused401()
    {
        using var env = new TestEnv();
        env.SignInWith(env.InactiveUserId, "inactive@example.com");
        var service = Service(env);

        var get = await service.GetMyTutorialsAsync();
        var put = await service.UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { Language = "ur" });
        var progress = await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 1 });

        foreach (var error in new[] { get.Error, put.Error, progress.Error })
        {
            Assert.NotNull(error);
            Assert.Equal(IdentityErrorKind.Unauthorized, error!.Kind);
            Assert.Equal("auth.not_authenticated", error.Code);
        }
        Assert.Empty(await env.Db.UserTutorialStates.AsNoTracking().ToListAsync());
        Assert.Empty(await env.Db.UserTutorialProgress.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Anonymous_AllOperationsRefused401()
    {
        using var env = new TestEnv();
        env.SignOut();
        var service = Service(env);

        Assert.Equal(IdentityErrorKind.Unauthorized,
            (await service.GetMyTutorialsAsync()).Error!.Kind);
        Assert.Equal(IdentityErrorKind.Unauthorized,
            (await service.UpdateMyTutorialsAsync(
                new UpdateUserTutorialsRequest { Language = "en" })).Error!.Kind);
        Assert.Equal(IdentityErrorKind.Unauthorized,
            (await service.UpdateMyTutorialProgressAsync(
                "owner.create-menu.v1",
                new UpdateUserTutorialProgressRequest { CurrentStep = 0 })).Error!.Kind);
    }

    [Fact]
    public async Task DeletingUser_CascadesTutorialRows()
    {
        using var env = new TestEnv();
        env.SignInOwner();
        var service = Service(env);
        await service.UpdateMyTutorialsAsync(
            new UpdateUserTutorialsRequest { Language = "ur" });
        await service.UpdateMyTutorialProgressAsync(
            "owner.create-menu.v1",
            new UpdateUserTutorialProgressRequest { CurrentStep = 2 });

        var user = await env.Db.Users.FirstAsync(u => u.Id == env.OwnerUserId);
        env.Db.Users.Remove(user);
        await env.Db.SaveChangesAsync();

        Assert.Empty(await env.Db.UserTutorialStates.AsNoTracking().ToListAsync());
        Assert.Empty(await env.Db.UserTutorialProgress.AsNoTracking().ToListAsync());
    }
}
