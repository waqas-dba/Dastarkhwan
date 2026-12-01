using CoreKit.Access.Contracts;

namespace CoreKit.Access.Services;

/// <summary>
/// Unified membership lookup across all registered scope types (platform and any host-registered
/// scopes such as tenant or store). Fails closed (returns null) for unknown scope types.
/// </summary>
internal sealed class AccessMembership : IAccessMembership
{
    private readonly IReadOnlyDictionary<string, IScopeMembershipProvider> _providers;

    public AccessMembership(IEnumerable<IScopeMembershipProvider> providers)
    {
        var map = new Dictionary<string, IScopeMembershipProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
            map[provider.ScopeType] = provider;
        _providers = map;
    }

    public async Task<AccessMember?> FindAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        if (!scope.IsValid || userId == Guid.Empty)
            return null;

        return _providers.TryGetValue(scope.Type, out var provider)
            ? await provider.FindAsync(scope.Id, userId, ct)
            : null;
    }
}