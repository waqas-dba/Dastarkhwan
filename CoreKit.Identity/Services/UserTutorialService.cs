using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Services;

/// <summary>
/// Per-account tutorial state (bilingual tutorials Phase B, design 04 §3).
/// Every query is scoped by the sub-claim user id — never a body/route id —
/// and a missing/inactive account answers NotAuthenticated, the
/// GetCurrentUser precedent. Writes are lazy upserts, last-write-wins;
/// reads never create rows (no row = welcome unseen). No audit: step
/// writes are high-frequency UX state, not account security.
/// </summary>
public sealed class UserTutorialService : IUserTutorialService
{
    /// <summary>Abuse guard (design 04 §3): unknown keys are accepted, but
    /// one account may hold at most this many progress rows. Updating an
    /// existing key is always allowed.</summary>
    public const int MaxProgressRowsPerUser = 200;

    private readonly IdentityDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly TimeProvider _time;
    private readonly IValidator<UpdateUserTutorialsRequest> _stateValidator;
    private readonly IValidator<UpdateUserTutorialProgressRequest> _progressValidator;

    public UserTutorialService(
        IdentityDbContext db,
        ICurrentUserService currentUser,
        TimeProvider time,
        IValidator<UpdateUserTutorialsRequest>? stateValidator = null,
        IValidator<UpdateUserTutorialProgressRequest>? progressValidator = null)
    {
        _db = db;
        _currentUser = currentUser;
        _time = time;
        // Optional so hand-built instances (tools, tests) keep working;
        // production composition supplies the registered validators.
        _stateValidator = stateValidator ?? new UpdateUserTutorialsRequestValidator(time);
        _progressValidator = progressValidator ?? new UpdateUserTutorialProgressRequestValidator();
    }

    public async Task<IdentityResult<UserTutorialsDto>> GetMyTutorialsAsync(CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId || !await IsActiveUserAsync(userId, ct))
            return IdentityErrors.NotAuthenticated;

        return Common.IdentityResult.Success(await LoadDtoAsync(userId, ct));
    }

    public async Task<IdentityResult<UserTutorialsDto>> UpdateMyTutorialsAsync(
        UpdateUserTutorialsRequest request, CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        var validation = await _stateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation);

        if (!await IsActiveUserAsync(userId, ct))
            return IdentityErrors.NotAuthenticated;

        var now = Now();
        await UpsertAsync(
            () => _db.UserTutorialStates.FirstOrDefaultAsync(s => s.UserId == userId, ct),
            () =>
            {
                var created = new UserTutorialState
                {
                    UserId = userId,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                _db.UserTutorialStates.Add(created);
                return created;
            },
            state => ApplyStateUpdate(state, request, now),
            ct);

        return Common.IdentityResult.Success(await LoadDtoAsync(userId, ct));
    }

    public async Task<IdentityResult<UserTutorialProgressDto>> UpdateMyTutorialProgressAsync(
        string tutorialKey, UpdateUserTutorialProgressRequest request, CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        // The key rides the request copy so one validator covers key+step;
        // the caller's object is never mutated.
        var candidate = new UpdateUserTutorialProgressRequest
        {
            TutorialKey = tutorialKey,
            CurrentStep = request.CurrentStep,
            Completed = request.Completed
        };
        var validation = await _progressValidator.ValidateAsync(candidate, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation);

        if (!await IsActiveUserAsync(userId, ct))
            return IdentityErrors.NotAuthenticated;

        var existing = await _db.UserTutorialProgress
            .AsNoTracking()
            .AnyAsync(p => p.UserId == userId && p.TutorialKey == tutorialKey, ct);
        if (!existing
            && await _db.UserTutorialProgress.CountAsync(p => p.UserId == userId, ct)
                >= MaxProgressRowsPerUser)
        {
            return IdentityErrors.Validation(
                "Too many tutorials are tracked for this account.");
        }

        var now = Now();
        var progress = await UpsertAsync(
            () => _db.UserTutorialProgress.FirstOrDefaultAsync(
                p => p.UserId == userId && p.TutorialKey == tutorialKey, ct),
            () =>
            {
                var created = new UserTutorialProgress
                {
                    UserId = userId,
                    TutorialKey = tutorialKey,
                    LastViewedAtUtc = now
                };
                _db.UserTutorialProgress.Add(created);
                return created;
            },
            row =>
            {
                row.CurrentStep = candidate.CurrentStep;
                row.LastViewedAtUtc = now;
                // First completion time is kept; Completed=false reopens.
                row.CompletedAtUtc = candidate.Completed
                    ? row.CompletedAtUtc ?? now
                    : null;
            },
            ct);

        return Common.IdentityResult.Success(ToDto(progress));
    }

    private static void ApplyStateUpdate(
        UserTutorialState state, UpdateUserTutorialsRequest request, DateTime now)
    {
        if (request.Language is not null)
            state.Language = request.Language;

        // A remind time without an explicit state means "remind".
        var welcomeState = request.WelcomeState
            ?? (request.WelcomeRemindAfterUtc is not null ? TutorialWelcomeStates.Remind : null);
        if (welcomeState is not null)
        {
            state.WelcomeState = welcomeState;
            state.WelcomeRemindAfterUtc = welcomeState == TutorialWelcomeStates.Remind
                ? TutorialTime.NormalizeUtc(request.WelcomeRemindAfterUtc!.Value)
                : null;
            state.WelcomeUpdatedAtUtc = now;
        }

        state.UpdatedAtUtc = now;
    }

    /// <summary>Lazy upsert, last-write-wins. Two concurrent first writes
    /// race on the primary key: the loser clears its tracker, reloads the
    /// winner's row and applies its update on top — the write still lands,
    /// no 409 for UX state.</summary>
    private async Task<TEntity> UpsertAsync<TEntity>(
        Func<Task<TEntity?>> load,
        Func<TEntity> create,
        Action<TEntity> apply,
        CancellationToken ct)
        where TEntity : class
    {
        var entity = await load() ?? create();
        apply(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return entity;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            var winner = await load()
                ?? throw new InvalidOperationException(
                    "Tutorial upsert conflicted but no row exists to update.");
            apply(winner);
            await _db.SaveChangesAsync(ct);
            return winner;
        }
    }

    private async Task<UserTutorialsDto> LoadDtoAsync(Guid userId, CancellationToken ct)
    {
        var state = await _db.UserTutorialStates
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == userId, ct);
        var progress = await _db.UserTutorialProgress
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderBy(p => p.TutorialKey)
            .ToListAsync(ct);

        return new UserTutorialsDto(
            state?.Language,
            state?.WelcomeState ?? TutorialWelcomeStates.Unseen,
            state?.WelcomeRemindAfterUtc,
            progress.Select(ToDto).ToArray());
    }

    private static UserTutorialProgressDto ToDto(UserTutorialProgress progress) => new(
        progress.TutorialKey,
        progress.CurrentStep,
        progress.CompletedAtUtc,
        progress.LastViewedAtUtc);

    private Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct)
        => _db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive, ct);

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
