using CoreKit.Access.Contracts;
using CoreKit.Access.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Access.Tests.Support;

/// <summary>Default authority policy for tests: only fresh authority for manage permissions.</summary>
internal sealed class TestAuthorityPolicy : IAuthorityPolicy
{
    public bool RequiresFreshAuthority(string permission) => permission is
        AccessPermissionNames.RolesManage or
        AccessPermissionNames.AssignmentsManage or
        AccessPermissionNames.PlatformMembersManage;
}

/// <summary>
/// One real object graph on an in-memory SQLite database, built like a single web request.
/// Membership, the current user and the scope are fakes the test controls. Seed with one context and read
/// back with another, so nothing is served from a tracker.
/// </summary>
internal sealed class TestEnv : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AccessDbContext> _dbOptions;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public TestEnv(AccessOptions? options = null, Action<AccessCatalogBuilder>? catalog = null, IAccessUnitOfWork? unitOfWork = null, IAuthorityPolicy? authorityPolicy = null)
    {
        Config = options ?? new AccessOptions();

        _connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=True");
        _connection.Open();
        _connection.CreateFunction("chr", (int code) => char.ConvertFromUtf32(code), isDeterministic: true);

        _dbOptions = new DbContextOptionsBuilder<AccessDbContext>().UseSqlite(_connection).Options;

        using (var setup = NewContext())
            setup.Database.EnsureCreated();

        Db = NewContext();
        Time = new FixedTimeProvider(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        Scope = AccessScope.ForTenant(Guid.NewGuid());
        ScopeContext = new FakeScopeContext { Current = Scope };
        Membership = new FakeMembership();
        User = new FakeCurrentUser();
        Catalog = AccessCatalog.Build(new[] { new AccessCatalogContribution(catalog ?? DefaultCatalog) });
        Cache = new AccessCache(_memory, Options.Create(Config));

        Roles = new AccessRoleRepository(Db);
        Assignments = new AccessAssignmentRepository(Db);
        AuditRepo = new AccessAuditRepository(Db);
        UnitOfWork = unitOfWork ?? new AccessUnitOfWork(Db, NullLogger<AccessUnitOfWork>.Instance);
        Audit = new AccessAuditRecorder(AuditRepo, User, Time);
        // Use test authority policy if provided, otherwise default to false (no fresh authority required)
        var authPolicy = authorityPolicy ?? new TestAuthorityPolicy();
        Access = new AccessService(Membership, Assignments, Roles, Cache, Catalog, ScopeContext, User, authPolicy, UnitOfWork, Options.Create(Config),
            users: UserDirectory);
        Guard = new AccessGuard(ScopeContext, User, Access, authPolicy);
        ScopeProviders = new IScopeMembershipProvider[] { new FakeTenantScopeMembershipProvider(Membership) };
    }

    public static void DefaultCatalog(AccessCatalogBuilder b)
    {
        b.Add("sales.create", "Ring up a sale", isEnforced: false)
         .Add("sales.refund", "Refund a sale")
         .Add("products.view", "See products")
         .Add("products.manage", "Create and edit products")
         .Add("special.permission", "Test-only cross-tenant isolation permission");

        b.AddRoleTemplate(
            "Manager", "Runs the shop",
            "sales.create", "sales.refund", "products.view", "products.manage",
            AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);

        b.AddRoleTemplate("Cashier", "Rings up sales", "sales.create", "products.view");
    }

    public AccessOptions Config { get; }

    public AccessDbContext Db { get; }

    public FixedTimeProvider Time { get; }

    public AccessScope Scope { get; }

    public FakeScopeContext ScopeContext { get; }

    public FakeMembership Membership { get; }

    public FakeCurrentUser User { get; }

    public AccessCatalog Catalog { get; }

    public AccessCache Cache { get; }

    public AccessRoleRepository Roles { get; }

    public AccessAssignmentRepository Assignments { get; }

    public AccessAuditRepository AuditRepo { get; }

    public IAccessUnitOfWork UnitOfWork { get; }

    public AccessAuditRecorder Audit { get; }

    public AccessService Access { get; }

    /// <summary>T4-02/T4-06 directory fake wired into the services below.</summary>
    public FakeAccessUserDirectory UserDirectory { get; } = new();

    public AccessGuard Guard { get; }

    public IReadOnlyList<IScopeMembershipProvider> ScopeProviders { get; }

    public DateTime UtcNow => Time.GetUtcNow().UtcDateTime;

    public AccessDbContext NewContext() => new(_dbOptions);

    public AccessRoleService CreateRoleService() => new(
        Guard, Roles, Assignments, Audit, UnitOfWork, Cache, Catalog, Options.Create(Config), Time);

    /// <summary>D-154 seat limit the assignment service resolves;
    /// unlimited by default so pre-D-154 branch tests keep staffing.</summary>
    public BranchEmployeeLimit EmployeeLimit { get; set; } = BranchEmployeeLimit.Unlimited;

    private sealed class FakeEmployeeLimitPort(TestEnv env) : IBranchEmployeeLimitPort
    {
        public Task<BranchEmployeeLimit> ResolveAsync(Guid branchId, CancellationToken ct = default)
            => Task.FromResult(env.EmployeeLimit);
    }

    public AccessAssignmentService CreateAssignmentService() => new(
        Guard, Access, Membership, Roles, Assignments, Audit, UnitOfWork, Cache, Options.Create(Config), Time,
        employeeLimits: new FakeEmployeeLimitPort(this),
        users: UserDirectory);

    public PlatformMembershipService CreatePlatformMembershipService(
        IAccessUserDirectory? users = null, bool useDirectory = true) => new(
        Db, UnitOfWork, Audit, User, Cache, Time, Guard, Assignments,
        users: useDirectory ? users ?? UserDirectory : null);

    public AccessMaintenance CreateMaintenance() => new(Db, Roles, Assignments, Audit, UnitOfWork, Cache, Catalog, Time, ScopeProviders, Options.Create(Config));

    /// <summary>Builds the trusted bootstrap service directly (it is not registered in the general DI container).</summary>
    public AccessBootstrap CreateBootstrap() => new(Db, Roles, Assignments, Audit, UnitOfWork, Cache, Catalog, Time);

    public AccessAuditLog CreateAuditLog() => new(Guard, AuditRepo, UserDirectory);

    // ---- seeding and reading ----

    public void Seed(Action<AccessDbContext> action)
    {
        using var db = NewContext();
        action(db);
        db.SaveChanges();
    }

    public T Read<T>(Func<AccessDbContext, T> query)
    {
        using var db = NewContext();
        return query(db);
    }

    public AccessRole AddRole(string name, string[]? permissions = null, AccessScope? scope = null)
    {
        var s = scope ?? Scope;

        var role = new AccessRole
        {
            Id = Guid.NewGuid(),
            ScopeType = s.Type,
            ScopeId = s.Id,
            Name = name,
            NormalizedName = AccessValidation.NormalizeName(name),
            CreatedAt = UtcNow,
            ConcurrencyStamp = Guid.NewGuid()
        };

        foreach (var permission in permissions ?? Array.Empty<string>())
            role.Permissions.Add(new AccessRolePermission { RoleId = role.Id, Permission = permission });

        Seed(db => db.Roles.Add(role));
        return role;
    }

    public void Assign(Guid userId, AccessRole role, long membershipGeneration = 1)
        => Seed(db => db.Assignments.Add(new AccessAssignment
        {
            RoleId = role.Id,
            UserId = userId,
            ScopeType = role.ScopeType,
            ScopeId = role.ScopeId,
            MembershipGeneration = membershipGeneration,
            AssignedAt = UtcNow
        }));

    /// <summary>
    /// Re-stamps every assignment a user holds to a new membership generation, producing the
    /// state an authorized SetRoles call leaves behind when it refreshes a member's kept
    /// assignments after their membership generation has advanced. A test must build the
    /// current-generation state directly like this: the drifted member cannot re-stamp their
    /// own rows through the service, because generation-enforced resolution gives a
    /// stale-stamped assignment no authority (that is the removal/re-add protection).
    /// </summary>
    public void RestampAssignments(Guid userId, long membershipGeneration)
        => Seed(db =>
        {
            foreach (var assignment in db.Assignments.Where(a => a.UserId == userId))
                assignment.MembershipGeneration = membershipGeneration;
        });

    /// <summary>
    /// The production tenant "Owner" system role permission set (D-023). An owner is a member who
    /// holds this protected role; it grants role/assignment management and audit read so the owner
    /// can tailor custom roles, plus the baseline business permissions. This is the subset of the
    /// Owner template (defined once in the Web host's product catalog, D-045, and pinned in full
    /// by ProductionTemplateCatalogTests) that the Access suite exercises; the template's
    /// tenants.* and subscription.* grants are not declared in this test catalog.
    /// </summary>
    private static readonly string[] OwnerRolePermissions =
    {
        "sales.create", "sales.refund", "products.view", "products.manage",
        AccessPermissionNames.RolesRead, AccessPermissionNames.RolesManage,
        AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage,
        AccessPermissionNames.AuditRead
    };

    /// <summary>A person who belongs to the scope, optionally an owner, optionally holding roles.</summary>
    public Guid AddMember(bool isOwner = false, AccessRole[]? roles = null, AccessScope? scope = null)
    {
        var id = Guid.NewGuid();
        var s = scope ?? Scope;

        Membership.Set(s, id, isOwner);

        // D-023: an owner holds the protected "Owner" system role rather than implicit all-permissions.
        if (isOwner)
            Assign(id, AddRole("Owner", OwnerRolePermissions, s));

        foreach (var role in roles ?? Array.Empty<AccessRole>())
            Assign(id, role);

        return id;
    }

    public Guid SignIn(Guid userId)
    {
        User.UserId = userId;
        return userId;
    }

    public Guid SignInOwner() => SignIn(AddMember(isOwner: true));

    /// <summary>Signs in a member whose only role holds exactly these permissions.</summary>
    public Guid SignInAs(params string[] permissions)
    {
        var role = AddRole("Test role " + Guid.NewGuid().ToString("N")[..8], permissions);
        return SignIn(AddMember(roles: new[] { role }));
    }

    public void Dispose()
    {
        Db.Dispose();
        _memory.Dispose();
        _connection.Dispose();
    }
}

internal sealed class FakeTenantScopeMembershipProvider(FakeMembership membership) : IScopeMembershipProvider
{
    public string ScopeType => AccessScope.TenantType;

    // Audit A-10: the provider answers from the same membership registry
    // the rest of the harness uses, so sole-owner checks see real
    // per-member generations instead of a blanket null.
    public Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
        => membership.FindAsync(AccessScope.ForTenant(scopeId), userId, ct);

    public Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccessScope>>(Array.Empty<AccessScope>());
}
