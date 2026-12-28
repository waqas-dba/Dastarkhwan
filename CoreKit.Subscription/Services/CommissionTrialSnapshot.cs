using System.Globalization;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;

namespace CoreKit.Subscription.Services;

/// <summary>
/// CT-02/CT-03 (D-176): pure derivations shared by accrual capture,
/// disclosure and reporting so the trial split and the merchant
/// words can never drift between surfaces.
///
/// Trial window: [TrialStartedAtUtc, trial end). Fix cycle 1
/// P1-3: the end is the durable TrialEndedAtUtc (scheduled end
/// while trialling, frozen at conversion, never moved by later
/// renewals) — NOT the current period start, which a renewal
/// moves and which mislabelled late-processed paid-period orders
/// as trial. TrialEndsAtUtc is the fallback for rows predating
/// the column before backfill; an episode still Trialing with
/// neither uses its period end. Completion exactly at the end is
/// NOT trial (half-open), and completion at/after cancellation
/// is never trial even inside the scheduled window.
/// </summary>
internal static class CommissionTrialSnapshot
{
    internal sealed record Snapshot(string? Status, bool IsTrial);

    internal static Snapshot Derive(TenantSubscription? episode, DateTime completedAtUtc)
    {
        if (episode is null) return new Snapshot(null, false);
        var completed = CommissionAccrualCore.NormalizeUtc(completedAtUtc);

        var isTrial = false;
        var cancelledBeforeCompletion = episode.CancelledAtUtc is { } cAt
            && completed >= CommissionAccrualCore.NormalizeUtc(cAt);
        if (!cancelledBeforeCompletion
            && episode.TrialStartedAtUtc is { } trialStart
            && completed >= CommissionAccrualCore.NormalizeUtc(trialStart))
        {
            DateTime? trialEnd = episode.TrialEndedAtUtc
                ?? episode.TrialEndsAtUtc
                ?? (episode.Status == SubscriptionStatus.Trialing
                    ? episode.CurrentPeriodEndsAtUtc
                    : null);
            isTrial = trialEnd is null
                ? episode.Status == SubscriptionStatus.Trialing
                : completed < CommissionAccrualCore.NormalizeUtc(trialEnd.Value);
        }
        if (isTrial) return new Snapshot(nameof(SubscriptionStatus.Trialing), true);

        if (episode.CancelledAtUtc is { } cancelledAt
            && completed >= CommissionAccrualCore.NormalizeUtc(cancelledAt))
            return new Snapshot(nameof(SubscriptionStatus.Cancelled), false);
        if (completed < CommissionAccrualCore.NormalizeUtc(episode.StartsAtUtc))
            return new Snapshot(nameof(SubscriptionStatus.Pending), false);
        // Episode says Trialing but completion is outside the trial
        // window (e.g. before it started): the honest status is the
        // pre-trial state, not a trial claim.
        if (episode.Status == SubscriptionStatus.Trialing)
            return new Snapshot(nameof(SubscriptionStatus.Pending), false);
        return new Snapshot(episode.Status.ToString(), false);
    }

    /// <summary>CT-03 approved disclosure wording (version
    /// CommissionCalc.DisclosureVersion). Effective-rate aware:
    /// a resolved rate names itself (explicit 0% says no
    /// commission), a missing rate warns instead of staying silent
    /// — the trialCommissionLine hole this closes. Never promises
    /// "you do not pay it now": a statement period can end
    /// mid-trial (D-176 ruling 5).</summary>
    /// <summary>Canonical branch-rate set for consent binding:
    /// sorted "branchIdN:rate" pairs, empty when none. Rate
    /// formatting is invariant and trailing-zero-free so the same
    /// set always produces the same string.</summary>
    internal static string BranchRatesSnapshot(
        IEnumerable<(Guid BranchId, decimal RatePercent)> branchRates)
        => string.Join(";", branchRates
            .OrderBy(x => x.BranchId)
            .Select(x => x.BranchId.ToString("N") + ":"
                + x.RatePercent.ToString("0.####",
                    CultureInfo.InvariantCulture)));

    /// <summary>Consent bound to what is shown now (P1-2): exact
    /// rate + source + branch-rate set + wording version. Any
    /// change — including missing → set — is not covered.</summary>
    internal static bool ConsentMatches(CommissionDisclosure? consent,
        decimal? ratePercent, string? source, string branchSnapshot)
        => consent is not null
            && consent.DisclosureVersion == CommissionCalc.DisclosureVersion
            && consent.RatePercent == ratePercent
            && consent.RateSource == source
            && consent.BranchRatesSnapshot == branchSnapshot;

    internal static string DisclosureText(decimal? ratePercent, string? source,
        IReadOnlyList<(Guid BranchId, decimal RatePercent)>? branchRates = null)
    {
        // Fix cycle 2: a shop-level 0% beside a positive branch
        // special rate must not claim "no commission is counted"
        // and then append branch rates that do count. Scope the
        // zero to the shop rate and name the branch exception in
        // the same breath (the suffix then lists the rates).
        if (ratePercent == 0m
            && branchRates is { Count: > 0 }
            && branchRates.Any(x => x.RatePercent > 0m))
        {
            var scoped = "Free trial means no plan price during the trial. "
                + "Your shop commission rate is 0%, so no commission is "
                + "counted on completed orders during the trial — except "
                + "at branches with their own special rate; orders at "
                + "those branches are counted at that branch rate, "
                + "unless Dastarkhwan changes your shop rate and tells "
                + "you first.";
            return scoped + BranchRatesSuffix(branchRates);
        }
        var text = DisclosureTextCore(ratePercent, source);
        return text + BranchRatesSuffix(branchRates);
    }

    private static string BranchRatesSuffix(
        IReadOnlyList<(Guid BranchId, decimal RatePercent)>? branchRates)
    {
        if (branchRates is not { Count: > 0 }) return "";
        var rates = string.Join(", ", branchRates
            .OrderBy(x => x.BranchId)
            .Select(x => x.RatePercent.ToString("0.####",
                CultureInfo.InvariantCulture) + "%"));
        return $" Some branches have their own special rate ({rates}) "
            + "— orders at those branches pay that branch rate instead "
            + "of the shop rate above.";
    }

    private static string DisclosureTextCore(decimal? ratePercent, string? source)
    {
        if (ratePercent is null)
            return "Free trial means no plan price during the trial. "
                + "Commission on completed orders may still apply during the trial "
                + "at the rate Dastarkhwan sets for your shop, and it is billed on the "
                + "normal statement cycle — a bill can arrive during a long trial. "
                + "Ask Dastarkhwan what your rate is before you start taking orders.";
        if (ratePercent.Value == 0m)
            return "Free trial means no plan price during the trial. "
                + "Your commission rate is 0%, so no commission is counted on "
                + "completed orders during the trial unless Dastarkhwan changes "
                + "your rate and tells you first.";
        var rate = ratePercent.Value.ToString("0.####", CultureInfo.InvariantCulture);
        var example = CommissionAccrualCore.CommissionFor(1000m, ratePercent.Value)
            .ToString("0.00", CultureInfo.InvariantCulture);
        var sourcePhrase = source switch
        {
            "Branch" => " (special rate for this branch)",
            "Tenant" => " (special rate for your shop)",
            "Plan" => " (rate from your plan)",
            "Platform" => " (standard rate for all shops)",
            _ => "",
        };
        return $"Free trial means no plan price during the trial. "
            + $"Commission of {rate}%{sourcePhrase} is still counted on the full "
            + $"total of each completed order during the trial (Rs {example} on a "
            + $"Rs 1,000 order), including tax, service charge and delivery fee. "
            + $"It is billed on the normal statement cycle — a bill can arrive and "
            + $"fall due during a long trial, and paying it does not end or extend "
            + $"your trial. Cash you collect from customers (COD) is your money, "
            + $"not this commission.";
    }
}
