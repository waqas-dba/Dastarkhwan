using Microsoft.AspNetCore.Http;
using System;
using System.Security.Claims;

namespace CoreKit.Identity.Services;

public sealed class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _accessor;

    public CurrentUserService(IHttpContextAccessor accessor) => _accessor = accessor;

    private ClaimsPrincipal? Principal => _accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public Guid? UserId
    {
        get
        {
            if (!IsAuthenticated)
                return null;

            var value = Principal?.FindFirst("sub")?.Value
                        ?? Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            return Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
        }
    }

    public string? Email
        => IsAuthenticated
            ? Principal?.FindFirst("email")?.Value ?? Principal?.FindFirst(ClaimTypes.Email)?.Value
            : null;
}
