using System.Text.RegularExpressions;

namespace CoreKit.Access.Catalog;

/// <summary>One declared permission. <paramref name="IsEnforced"/> is
/// false only for legacy/intent names that no product endpoint or service
/// checks (they stay declared so existing role assignments keep
/// resolving); clients must hide them in role editors and never gate
/// navigation on them — the enforced equivalent is named in the
/// description.</summary>
public sealed record AccessPermissionDefinition(
    string Name, string Description, AccessPermissionScope Scope = AccessPermissionScope.Both,
    bool PlatformAdministratorGrant = false, bool IsEnforced = true);

public sealed record AccessRoleTemplate(string Name, string? Description, IReadOnlyList<string> Permissions, string ScopeType = AccessScope.TenantType);

public sealed class AccessCatalogBuilder
{
    internal static readonly Regex PermissionPattern = new(
        "^[a-z0-9]+([._-][a-z0-9]+)*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, AccessPermissionDefinition> _permissions = new(StringComparer.Ordinal);
    private readonly List<AccessRoleTemplate> _templates = new();

    internal IReadOnlyCollection<AccessPermissionDefinition> Permissions => _permissions.Values;

    internal IReadOnlyList<AccessRoleTemplate> Templates => _templates;

    public AccessCatalogBuilder Add(string name, string description,
        AccessPermissionScope scope = AccessPermissionScope.Both, bool platformAdministratorGrant = false,
        bool isEnforced = true)
    {
        var normalized = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized.Length > 100 || !PermissionPattern.IsMatch(normalized))
            throw new ArgumentException(
                $"'{name}' is not a valid permission name. Use lower-case letters, digits and . _ - (for example 'sales.refund').",
                nameof(name));
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope));
        // Audit A-17: an identical re-declaration is harmless, but a
        // CONFLICTING one (different scope or platform-admin grant) must
        // fail composition loudly instead of first-wins silently.
        var definition = new AccessPermissionDefinition(
            normalized, description ?? string.Empty, scope, platformAdministratorGrant, isEnforced);
        if (_permissions.TryGetValue(normalized, out var existing))
        {
            if (existing.Scope != definition.Scope
                || existing.PlatformAdministratorGrant != definition.PlatformAdministratorGrant
                || existing.IsEnforced != definition.IsEnforced)
                throw new InvalidOperationException(
                    $"Permission '{normalized}' is declared twice with conflicting scope/grant " +
                    $"({existing.Scope}/{existing.PlatformAdministratorGrant}/{existing.IsEnforced} vs " +
                    $"{definition.Scope}/{definition.PlatformAdministratorGrant}/{definition.IsEnforced}).");
            return this;
        }
        _permissions.Add(normalized, definition);
        return this;
    }

    public AccessCatalogBuilder AddRoleTemplate(string name, string? description, params string[] permissions)
        => AddRoleTemplateForScope(name, description, AccessScope.TenantType, permissions);

    public AccessCatalogBuilder AddRoleTemplateForScope(string name, string? description, string scopeType, params string[] permissions)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A role template needs a name.", nameof(name));
        if (string.IsNullOrWhiteSpace(scopeType))
            throw new ArgumentException("A role template needs a scope type.", nameof(scopeType));
        if (scopeType.Length > AccessScope.MaxTypeLength)
            throw new ArgumentException(
                $"The scope type '{scopeType}' is too long (max {AccessScope.MaxTypeLength} characters).",
                nameof(scopeType));
        var normalizedName = name.Trim().ToUpperInvariant();
        var normalizedScope = scopeType.Trim();
        var normalizedPermissions = permissions.Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        var existingIndex = _templates.FindIndex(template =>
            string.Equals(template.Name.Trim().ToUpperInvariant(), normalizedName, StringComparison.Ordinal)
            && string.Equals(template.ScopeType, normalizedScope, StringComparison.Ordinal));

        if (existingIndex >= 0)
        {
            var existing = _templates[existingIndex];
            _templates[existingIndex] = existing with
            {
                Description = existing.Description ?? description,
                Permissions = existing.Permissions.Concat(normalizedPermissions)
                    .Distinct(StringComparer.Ordinal).ToList()
            };
        }
        else
        {
            _templates.Add(new AccessRoleTemplate(
                name.Trim(), description, normalizedPermissions, normalizedScope));
        }
        return this;
    }
}

internal sealed record AccessCatalogContribution(Action<AccessCatalogBuilder> Configure);

public sealed class AccessCatalog
{
    private readonly HashSet<string> _names;

    private AccessCatalog(IReadOnlyList<AccessPermissionDefinition> permissions, IReadOnlyList<AccessRoleTemplate> templates)
    {
        Permissions = permissions;
        RoleTemplates = templates;
        _names = permissions.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<AccessPermissionDefinition> Permissions { get; }

    public IReadOnlyList<AccessRoleTemplate> RoleTemplates { get; }

    public IReadOnlySet<string> Names => _names;

    public IReadOnlySet<string> PlatformAdministratorPermissions => Permissions
        .Where(p => p.PlatformAdministratorGrant).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    public IReadOnlySet<string> TenantPermissions => Permissions
        .Where(p => p.Scope is AccessPermissionScope.TenantOnly or AccessPermissionScope.Both)
        .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    public IReadOnlyList<AccessPermissionDefinition> ForScope(AccessScope scope)
        => Permissions.Where(p => IsAllowedInScope(p.Name, scope)).ToList();

    public bool IsAllowedInScope(string permission, AccessScope scope)
    {
        var definition = Permissions.FirstOrDefault(p => p.Name == permission);
        if (definition is null) return false;
        return scope.Type switch
        {
            AccessScope.TenantType => definition.Scope is AccessPermissionScope.TenantOnly or AccessPermissionScope.Both,
            AccessScope.PlatformType => definition.Scope is AccessPermissionScope.PlatformOnly or AccessPermissionScope.Both,
            // D-153: branch scope admits only the closed branch-allowable set,
            // and only when the permission is tenant-declared (never platform-only).
            AccessScope.BranchType => definition.Scope != AccessPermissionScope.PlatformOnly
                && AccessScopePolicy.IsBranchAllowable(permission),
            _ => false
        };
    }

    public bool Contains(string permission) => _names.Contains(permission);

    internal static AccessCatalog Build(IEnumerable<AccessCatalogContribution> contributions)
    {
        var builder = new AccessCatalogBuilder();
        foreach (var permission in AccessPermissionNames.All)
            builder.Add(permission.Name, permission.Description, permission.Scope, permission.PlatformAdministratorGrant);
        foreach (var contribution in contributions)
            contribution.Configure(builder);

        var names = builder.Permissions.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var template in builder.Templates)
        {
            var unknown = template.Permissions.FirstOrDefault(p => !names.Contains(p));
            if (unknown is not null)
                throw new InvalidOperationException(
                    $"The role template '{template.Name}' uses the permission '{unknown}', which was never declared.");

            foreach (var permissionName in template.Permissions)
            {
                var permission = builder.Permissions.First(p => p.Name == permissionName);
                if (string.Equals(template.ScopeType, AccessScope.TenantType, StringComparison.Ordinal)
                    && permission.Scope == AccessPermissionScope.PlatformOnly)
                    throw new InvalidOperationException(
                        $"The tenant role template '{template.Name}' uses the platform-only permission '{permissionName}'.");
                if (string.Equals(template.ScopeType, AccessScope.PlatformType, StringComparison.Ordinal)
                    && permission.Scope == AccessPermissionScope.TenantOnly)
                    throw new InvalidOperationException(
                        $"The platform role template '{template.Name}' uses the tenant-only permission '{permissionName}'.");
                if (string.Equals(template.ScopeType, AccessScope.BranchType, StringComparison.Ordinal)
                    && (permission.Scope == AccessPermissionScope.PlatformOnly
                        || !AccessScopePolicy.IsBranchAllowable(permissionName)))
                    throw new InvalidOperationException(
                        $"The branch role template '{template.Name}' uses the permission '{permissionName}', which is not branch-allowable.");
            }
        }

        return new AccessCatalog(
            builder.Permissions.OrderBy(p => p.Name, StringComparer.Ordinal).ToList(),
            builder.Templates.ToList());
    }
}
