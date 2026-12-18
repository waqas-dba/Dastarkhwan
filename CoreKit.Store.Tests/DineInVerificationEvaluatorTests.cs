using CoreKit.Store.Contracts;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>Dine-in verification evaluator matrix (table ordering,
/// 2026-12-16): accuracy-circle semantics for radius + polygon,
/// check vs strict, denied/unavailable/invalid fixes, qr_only
/// ignoring location entirely. Pure — no database.
/// COMPILE-VERIFIED ONLY in the sandbox (no dotnet); first executed
/// verdict is CI.</summary>
public sealed class DineInVerificationEvaluatorTests
{
    private static BranchDineInVerificationDto Radius(string policy, int maxAccuracy = 100) => new(
        Guid.NewGuid(), DineInVerificationAreaModes.Radius, policy,
        31.5204m, 74.3587m, 200, null, maxAccuracy);

    private static BranchDineInVerificationDto Polygon(string policy, int maxAccuracy = 100) => new(
        Guid.NewGuid(), DineInVerificationAreaModes.Polygon, policy,
        null, null, null,
        new[]
        {
            new DineInPolygonPointDto(31.50m, 74.34m), new DineInPolygonPointDto(31.50m, 74.38m),
            new DineInPolygonPointDto(31.54m, 74.38m), new DineInPolygonPointDto(31.54m, 74.34m)
        }, maxAccuracy);

    [Theory]
    [InlineData(DineInVerificationPolicies.Check)]
    [InlineData(DineInVerificationPolicies.Strict)]
    public void At_centre_with_good_accuracy_verifies(string policy)
    {
        var verdict = DineInVerificationEvaluator.Evaluate(
            Radius(policy), 31.5204m, 74.3587m, 20m, "granted");
        Assert.True(verdict.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Verified, verdict.Outcome);
        Assert.Equal(20, verdict.AccuracyMeters);
    }

    [Theory]
    [InlineData(DineInVerificationPolicies.Check)]
    [InlineData(DineInVerificationPolicies.Strict)]
    public void Certainly_outside_is_refused_under_both_policies(string policy)
    {
        // ~1.1 km north of a 200 m circle, tight fix: certainly out.
        var verdict = DineInVerificationEvaluator.Evaluate(
            Radius(policy), 31.5304m, 74.3587m, 20m, "granted");
        Assert.False(verdict.Allowed);
        Assert.Equal(DineInVerificationEvaluator.OutsideAreaCode, verdict.FailureCode);
    }

    [Fact]
    public void Edge_uncertain_orders_under_check_and_refuses_under_strict()
    {
        // ~200 m north (the rim), 50 m accuracy circle straddles it.
        var check = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), 31.5222m, 74.3587m, 50m, "granted");
        Assert.True(check.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Uncertain, check.Outcome);

        var strict = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Strict), 31.5222m, 74.3587m, 50m, "granted");
        Assert.False(strict.Allowed);
        Assert.Equal(DineInVerificationEvaluator.AccuracyTooLowCode, strict.FailureCode);
    }

    [Fact]
    public void Inside_but_worse_than_max_accuracy_is_uncertain_not_verified()
    {
        var check = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), 31.5204m, 74.3587m, 150m, "granted");
        Assert.True(check.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Uncertain, check.Outcome);
        Assert.Equal(150, check.AccuracyMeters);

        var strict = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Strict), 31.5204m, 74.3587m, 150m, "granted");
        Assert.False(strict.Allowed);
        Assert.Equal(DineInVerificationEvaluator.AccuracyTooLowCode, strict.FailureCode);
    }

    [Theory]
    [InlineData("denied", DineInVerificationOutcomes.Denied)]
    [InlineData("unavailable", DineInVerificationOutcomes.Unavailable)]
    [InlineData("unsupported", DineInVerificationOutcomes.Unavailable)]
    [InlineData(null, DineInVerificationOutcomes.Unavailable)]
    public void No_fix_orders_under_check_and_requires_location_under_strict(
        string? status, string expectedOutcome)
    {
        var check = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), null, null, null, status);
        Assert.True(check.Allowed);
        Assert.Equal(expectedOutcome, check.Outcome);
        Assert.Null(check.AccuracyMeters);

        var strict = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Strict), null, null, null, status);
        Assert.False(strict.Allowed);
        Assert.Equal(DineInVerificationEvaluator.LocationRequiredCode, strict.FailureCode);
    }

    [Theory]
    [InlineData(91, 74.3587, 20)]        // latitude out of range
    [InlineData(31.5204, 181, 20)]       // longitude out of range
    [InlineData(31.5204, 74.3587, 20000)] // implausible accuracy
    [InlineData(31.5204, 74.3587, -5)]   // negative accuracy
    public void Invalid_fix_is_unavailable_under_check_and_accuracy_refused_under_strict(
        decimal lat, decimal lng, decimal accuracy)
    {
        var check = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), lat, lng, accuracy, "granted");
        Assert.True(check.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Unavailable, check.Outcome);

        var strict = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Strict), lat, lng, accuracy, "granted");
        Assert.False(strict.Allowed);
        Assert.Equal(DineInVerificationEvaluator.AccuracyTooLowCode, strict.FailureCode);
    }

    [Fact]
    public void Qr_only_and_absent_config_ignore_location_entirely()
    {
        foreach (var config in new BranchDineInVerificationDto?[]
                 {
                     null,
                     Radius(DineInVerificationPolicies.QrOnly),
                     new(Guid.NewGuid(), DineInVerificationAreaModes.Disabled,
                         DineInVerificationPolicies.Check, null, null, null, null, 100)
                 })
        {
            var verdict = DineInVerificationEvaluator.Evaluate(
                config, 31.5304m, 74.3587m, 20m, "denied");
            Assert.True(verdict.Allowed);
            Assert.Equal(DineInVerificationOutcomes.NotRequired, verdict.Outcome);
            Assert.Null(verdict.AccuracyMeters); // never recorded
        }
    }

    [Fact]
    public void Polygon_inside_outside_and_straddling_the_ring()
    {
        var inside = DineInVerificationEvaluator.Evaluate(
            Polygon(DineInVerificationPolicies.Strict), 31.52m, 74.36m, 20m, "granted");
        Assert.True(inside.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Verified, inside.Outcome);

        var outside = DineInVerificationEvaluator.Evaluate(
            Polygon(DineInVerificationPolicies.Check), 31.55m, 74.36m, 20m, "granted");
        Assert.False(outside.Allowed);
        Assert.Equal(DineInVerificationEvaluator.OutsideAreaCode, outside.FailureCode);

        // ~11 m inside the north edge with a 50 m circle: straddles.
        var straddle = DineInVerificationEvaluator.Evaluate(
            Polygon(DineInVerificationPolicies.Check), 31.5399m, 74.36m, 50m, "granted");
        Assert.True(straddle.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Uncertain, straddle.Outcome);
    }

    [Fact]
    public void Accuracy_snapshots_rounded_to_whole_metres()
    {
        var verdict = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), 31.5204m, 74.3587m, 20.6m, "granted");
        Assert.Equal(21, verdict.AccuracyMeters);
    }

    [Fact]
    public void Unknown_policy_or_area_fails_closed_Q07()
    {
        // L5-06: unknown words must never fall through as `check`.
        var badPolicy = DineInVerificationEvaluator.Evaluate(
            Radius("confirm_presence"), 31.5204m, 74.3587m, 20m, "granted");
        Assert.False(badPolicy.Allowed);
        var badArea = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check) with { AreaMode = "circle-ish" },
            31.5204m, 74.3587m, 20m, "granted");
        Assert.False(badArea.Allowed);
        // Denied under check still orders with the honest outcome —
        // check warns honest guests, it does not prove presence.
        var denied = DineInVerificationEvaluator.Evaluate(
            Radius(DineInVerificationPolicies.Check), null, null, null, "denied");
        Assert.True(denied.Allowed);
        Assert.Equal(DineInVerificationOutcomes.Denied, denied.Outcome);
    }
}
