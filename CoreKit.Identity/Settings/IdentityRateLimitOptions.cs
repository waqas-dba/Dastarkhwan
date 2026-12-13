using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Settings;

public static class IdentityRateLimiting
{
    public const string AuthPolicy = "identity-auth";
    public const string AdminWritePolicy = "identity-admin-write";

    /// <summary>AUTH-BE-04: refresh endpoints get their own, higher limit —
    /// presenting a 256-bit cookie token is possession, not guessing, and
    /// several tabs/devices behind one NAT must not throttle each other
    /// into session loss. Credential endpoints stay on AuthPolicy.</summary>
    public const string RefreshPolicy = "identity-refresh";
}

public sealed class IdentityRateLimitOptions
{
    public const string SectionName = "Identity:RateLimit";

    /// <summary>Turn off only for tests or load tests.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How many credential requests (login, forgot/reset password,
    /// MFA setup/confirm, logout) one IP address may make per window.
    /// The code default matches the shipped appsettings/.env.example
    /// value (10/min), so a deployment missing the config section gets
    /// the strict limit, never a looser historic one.</summary>
    public int PermitLimit { get; set; } = 10;

    /// <summary>AUTH-BE-04: how many refresh requests (tenant + platform)
    /// one IP address may make per window. Higher than PermitLimit on
    /// purpose: a refresh presents an unguessable cookie token, and a
    /// 429 here must never be mistaken for a dead session.</summary>
    public int RefreshPermitLimit { get; set; } = 60;

    public int WindowSeconds { get; set; } = 60;
}