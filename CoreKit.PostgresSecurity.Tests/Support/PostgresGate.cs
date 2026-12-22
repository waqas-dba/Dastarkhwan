namespace CoreKit.PostgresSecurity.Tests.Support;

/// <summary>
/// The suite's no-PostgreSQL verdict. A security suite must never report
/// green for work it did not execute: the previous shape
/// (<c>if (!Available) return;</c>) made every fact pass vacuously when
/// no server was configured, indistinguishable from a real pass in the
/// summary counts. xunit 2.9.3 in this stack has no working dynamic
/// skip (SkipException.ForSkip surfaces as a failure carrying the
/// $XunitDynamicSkip$ token in both the console runner and the vstest
/// adapter — verified 2026-12-22), so the explicit verdict is a loud
/// NOT EXECUTED failure naming the missing configuration. CI sets
/// COREKIT_REQUIRE_POSTGRES=1 and a real server, so this path is the
/// local no-server case only; there, red is the honest result.
/// </summary>
public static class PostgresGate
{
    public static InvalidOperationException NotExecuted() => new(
        "NOT EXECUTED: PostgreSQL is not configured for the PostgresSecurity suite " +
        "(ConnectionStrings__Default is unset), so this scenario did not run and must not " +
        "count as a pass. Point ConnectionStrings__Default at a throwaway PostgreSQL " +
        "server (owner role dastarkhwan) and set COREKIT_REQUIRE_POSTGRES=1 — see " +
        "docs/database/SEC03-RLS-REHEARSAL.md.");
}
