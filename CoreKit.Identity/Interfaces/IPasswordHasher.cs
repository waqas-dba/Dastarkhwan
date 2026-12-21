using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Interfaces;


public enum PasswordCheckResult
{
    Failed = 0,
    Success = 1,

    /// <summary>The password is right, but the stored hash uses weaker settings. Save a fresh hash.</summary>
    SuccessRehashNeeded = 2
}

public interface IPasswordHasher
{
    string Hash(string password);

    /// <summary>Verifies against a stored hash. A null hash (a
    /// Google-only account with no password set) always fails —
    /// password login refuses cleanly instead of throwing.</summary>
    PasswordCheckResult Verify(string? passwordHash, string password);
}