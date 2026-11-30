using CoreKit.Identity.Common;
using CoreKit.Identity.Models;

namespace CoreKit.Identity.Interfaces;

public interface IRegistrationService
{
    /// <summary>
    /// Creates an unverified, role-less account. Never grants any tenant, store or platform role.
    /// Duplicate email/mobile answers exactly like success so the endpoint cannot be used to
    /// discover which addresses are registered.
    /// </summary>
    Task<Common.IdentityResult> RegisterAsync(RegisterRequest request, CancellationToken ct = default);
}
