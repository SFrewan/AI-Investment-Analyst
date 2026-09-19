using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// One financial concept's value for one company, as at a cutoff, with its evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The mapping from an accounting tag to a religious concept happens before this
/// type.</strong> A <c>ShariahFinancialConcept.TotalDebt</c> input says "this is what the
/// methodology means by total debt, and here is the evidence it was built from" - it does not say
/// which XBRL tags were summed, because that judgement belongs to whoever resolved the concept
/// and must be reviewable separately from the arithmetic.
/// </para>
/// <para>
/// A concept the platform cannot reconstruct is simply absent. There is no zero-valued input.
/// </para>
/// </remarks>
/// <param name="Concept">The methodology's concept, not a tag.</param>
/// <param name="PeriodUtc">The period the figure describes.</param>
/// <param name="PublishedAtUtc">When it became public. The only instant a cutoff may compare.</param>
/// <param name="Value">The amount.</param>
/// <param name="CurrencyCode">The currency, so a screen can refuse a mismatch rather than add.</param>
/// <param name="SemanticIdentity">Source, subject, attribute, period, record. Never a row id.</param>
public sealed record ShariahFinancialInput(
    ShariahFinancialConcept Concept,
    DateTime PeriodUtc,
    DateTime PublishedAtUtc,
    decimal Value,
    string CurrencyCode,
    string SemanticIdentity);

/// <summary>
/// Evidence about what a company does, as at a cutoff.
/// </summary>
/// <remarks>
/// <strong>Never a sector label and never a name.</strong> The category is whatever an
/// authoritative classification established, and the evidence identity points at the document it
/// came from. A company called "Islamic Bank Holdings" and a company in the "Financials" sector
/// are both unclassified until something authoritative says otherwise.
/// </remarks>
/// <param name="Category">The activity, in the methodology's vocabulary.</param>
/// <param name="PublishedAtUtc">When the evidence became public.</param>
/// <param name="RevenueShare">The share of revenue from this activity, when measured.</param>
/// <param name="SemanticIdentity">The evidence's portable identity.</param>
public sealed record BusinessActivityEvidence(
    string Category,
    DateTime PublishedAtUtc,
    decimal? RevenueShare,
    string SemanticIdentity);

/// <summary>
/// Evaluates a methodology's screens against evidence, deterministically and point-in-time.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The engine holds no threshold, no concept mapping and no religious judgement.</strong>
/// It takes a rule, takes the inputs, applies the arithmetic the rule declares, and compares
/// against the number the rule carries. Every value it could get wrong comes from the
/// methodology, which comes from an authoritative source or from a fixture that can never be
/// canonical.
/// </para>
/// <para>
/// <strong>Point-in-time, by the same rule as the rest of the platform.</strong> An input is
/// admissible only when <c>PublishedAtUtc &lt;= cutoff</c>, on publication rather than on period,
/// so a restatement filed later cannot reach an earlier screen. The filter is applied here rather
/// than trusted of the caller.
/// </para>
/// <para>
/// No clock, no store, no provider, no model.
/// </para>
/// </remarks>
public static class ShariahScreenEngine
{
    /// <summary>
    /// Evaluates one quantitative screen.
    /// </summary>
    /// <param name="rule">The rule, carrying its own formula, threshold and comparison.</param>
    /// <param name="subjectKey">The company, by CIK.</param>
    /// <param name="cutoffUtc">The knowledge cutoff.</param>
    /// <param name="inputs">Every concept value available, in any order. Filtered here.</param>
    public static FinancialScreenResult Evaluate(
        FinancialScreenRule rule,
        string subjectKey,
        DateTime cutoffUtc,
        IReadOnlyList<ShariahFinancialInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(inputs);

        if (cutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(cutoffUtc), "A knowledge cutoff must be UTC.");
        }

        // A rule the standard did not settle mechanically is not computed at all. Computing it
        // anyway and reporting a pass would put a number where a ruling belongs.
        if (!rule.IsExecutable)
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.DisputedNeedsReview,
                $"'{rule.RuleKey}' is transcribed but not mechanically executable "
                + $"({rule.ReviewReason}). It routes to human review rather than being computed, "
                + "and cannot contribute a pass.");
        }

        // Point-in-time first, and on publication. A figure describing 2022 but filed in 2024 was
        // not knowable in 2023, whatever its period says.
        var knowable = inputs.Where(input => input.PublishedAtUtc <= cutoffUtc).ToList();

        var currencies = knowable
            .Select(input => input.CurrencyCode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (currencies.Count > 1)
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientFinancialEvidence,
                $"Inputs are denominated in {string.Join(", ", currencies.OrderBy(code => code, StringComparer.Ordinal))}. "
                + "This methodology declares no conversion, and adding figures in different "
                + "currencies would produce a ratio of nothing.");
        }

        var evidence = new List<string>();

        if (!TryResolve(rule.Numerator, knowable, cutoffUtc, evidence, out var numerator, out var missing))
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientFinancialEvidence,
                $"The numerator needs {missing} and no admissible evidence for it was knowable at "
                + $"{cutoffUtc:yyyy-MM-dd}. Missing is not zero: a zero numerator passes most thresholds.");
        }

        if (!TryResolve(rule.Denominator, knowable, cutoffUtc, evidence, out var denominator, out missing))
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientFinancialEvidence,
                $"The denominator needs {missing} and no admissible evidence for it was knowable at "
                + $"{cutoffUtc:yyyy-MM-dd}.");
        }

        if (denominator == 0m)
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientFinancialEvidence,
                "The denominator is zero, so the ratio is undefined. Substituting anything for it "
                + "would invent a result.", evidence);
        }

        if (denominator < 0m)
        {
            return FinancialScreenResult.Refuse(
                rule, subjectKey, cutoffUtc, ShariahEligibility.AmbiguousEvidence,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The denominator resolves to {denominator}, which is negative. A ratio against "
                    + $"a negative base inverts the comparison silently, so it is refused rather "
                    + $"than computed."),
                evidence);
        }

        var value = Math.Round(numerator / denominator, rule.ResultScale, MidpointRounding.ToEven);

        return FinancialScreenResult.Evaluated(
            rule, subjectKey, cutoffUtc, numerator, denominator, value,
            evidence.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{numerator} / {denominator} = {value}, compared {rule.Comparison} {rule.Threshold}."));
    }

    /// <summary>
    /// Evaluates one qualitative screen.
    /// </summary>
    /// <param name="rule">The rule, naming the activity and any tolerated share.</param>
    /// <param name="subjectKey">The company, by CIK.</param>
    /// <param name="cutoffUtc">The knowledge cutoff.</param>
    /// <param name="evidence">Activity evidence, in any order. Filtered here.</param>
    public static BusinessActivityResult Evaluate(
        BusinessActivityRule rule,
        string subjectKey,
        DateTime cutoffUtc,
        IReadOnlyList<BusinessActivityEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(evidence);

        if (cutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(nameof(cutoffUtc), "A knowledge cutoff must be UTC.");
        }

        if (!rule.IsExecutable)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.DisputedNeedsReview, [], null, [],
                $"'{rule.RuleKey}' is transcribed but not mechanically executable "
                + $"({rule.ReviewReason}). It routes to human review rather than being decided.");
        }

        var knowable = evidence.Where(entry => entry.PublishedAtUtc <= cutoffUtc).ToList();

        if (knowable.Count == 0)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientBusinessEvidence,
                [], null, [],
                $"No activity evidence for '{subjectKey}' was knowable at {cutoffUtc:yyyy-MM-dd}. "
                + "What a company does cannot be inferred from its name, its ticker or a "
                + "current-state sector label, so the screen refuses.");
        }

        var identities = knowable
            .Select(entry => entry.SemanticIdentity)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(identity => identity, StringComparer.Ordinal)
            .ToList();

        var categories = knowable
            .Select(entry => entry.Category)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(category => category, StringComparer.Ordinal)
            .ToList();

        var matching = knowable
            .Where(entry => string.Equals(entry.Category, rule.ActivityCategory, StringComparison.Ordinal))
            .ToList();

        if (matching.Count == 0)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.Eligible, categories, null, identities,
                $"No evidence places '{subjectKey}' in '{rule.ActivityCategory}'.");
        }

        // An absolute prohibition needs no share, and no share can rescue it.
        if (!rule.RequiresQuantifiedShare)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.ExcludedBusinessActivity,
                categories, null, identities,
                $"'{rule.ActivityCategory}' is prohibited outright by '{rule.RuleKey}', and evidence "
                + "places this company in it.");
        }

        var shares = matching
            .Where(entry => entry.RevenueShare is not null)
            .Select(entry => entry.RevenueShare!.Value)
            .Distinct()
            .ToList();

        if (shares.Count == 0)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.InsufficientBusinessEvidence,
                categories, null, identities,
                $"'{rule.RuleKey}' tolerates a share of '{rule.ActivityCategory}' and no quantified "
                + "share is available. A tolerance that cannot be measured cannot be applied.");
        }

        if (shares.Count > 1)
        {
            return BusinessActivityResult.Create(
                rule, subjectKey, cutoffUtc, ShariahEligibility.AmbiguousEvidence,
                categories, null, identities,
                $"Sources disagree about the share of '{rule.ActivityCategory}': "
                + $"{string.Join(", ", shares.OrderBy(share => share).Select(FeatureNumericPolicy.Canonical))}. "
                + "Nothing in the evidence chooses between them.");
        }

        var share = shares[0];
        var within = Compare(share, rule.ToleratedRevenueShare!.Value, rule.Comparison);

        return BusinessActivityResult.Create(
            rule, subjectKey, cutoffUtc,
            within ? ShariahEligibility.Eligible : ShariahEligibility.ExcludedBusinessActivity,
            categories, share, identities,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Share of '{rule.ActivityCategory}' is {share}, compared {rule.Comparison} "
                + $"{rule.ToleratedRevenueShare}."));
    }

    private static bool Compare(decimal value, decimal threshold, ThresholdComparison comparison) =>
        comparison switch
        {
            ThresholdComparison.StrictlyBelow => value < threshold,
            ThresholdComparison.AtOrBelow => value <= threshold,
            ThresholdComparison.StrictlyAbove => value > threshold,
            ThresholdComparison.AtOrAbove => value >= threshold,
            _ => false,
        };

    /// <summary>
    /// Resolves a formula's terms into one figure, or names the first concept it could not.
    /// </summary>
    /// <remarks>
    /// A trailing-mean term needs every period it declares: averaging over however many happen to
    /// exist would silently answer a different question from the one the methodology asked.
    /// </remarks>
    private static bool TryResolve(
        IReadOnlyList<ScreenTerm> terms,
        List<ShariahFinancialInput> knowable,
        DateTime cutoffUtc,
        List<string> evidence,
        out decimal total,
        out string missing)
    {
        total = 0m;
        missing = string.Empty;

        foreach (var term in terms)
        {
            var available = knowable
                .Where(input => input.Concept == term.Concept)
                .GroupBy(input => input.PeriodUtc)
                // The latest knowable publication for each period, which is what a reader
                // standing at the cutoff would have seen. Not the final restated value.
                .Select(group => group.OrderByDescending(input => input.PublishedAtUtc)
                    .ThenBy(input => input.SemanticIdentity, StringComparer.Ordinal)
                    .First())
                .OrderByDescending(input => input.PeriodUtc)
                .ToList();

            if (available.Count < term.TrailingPeriods)
            {
                missing = $"{term.Concept} over {term.TrailingPeriods} period(s), of which "
                    + $"{available.Count} were knowable";

                return false;
            }

            var window = available.Take(term.TrailingPeriods).ToList();

            var resolved = term.Aggregation == AggregationMethod.TrailingArithmeticMean
                ? window.Sum(input => input.Value) / term.TrailingPeriods
                : window[0].Value;

            evidence.AddRange(window.Select(input => input.SemanticIdentity));

            total += term.Subtract ? -resolved : resolved;
        }

        return true;
    }
}
