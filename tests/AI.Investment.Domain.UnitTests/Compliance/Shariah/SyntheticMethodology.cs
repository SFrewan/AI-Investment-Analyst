using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Domain.UnitTests.Compliance.Shariah;

/// <summary>
/// TEST-ONLY methodology fixtures. Every number in this file is arbitrary.
/// </summary>
/// <remarks>
/// <para>
/// <strong>None of these thresholds is a religious ruling and none of them came from anywhere.</strong>
/// They exist to exercise arithmetic, boundaries and refusals - a value just below a line, a value
/// exactly on it, a zero denominator, a missing input. Reading any figure here as a Shariah rule
/// would be reading a unit test as a fatwa.
/// </para>
/// <para>
/// Three things keep them from ever being mistaken for the real thing. They live in the test
/// assembly, so nothing shippable can reference them. Their keys carry
/// <see cref="ShariahMethodologyDefinition.SyntheticKeyPrefix"/>, which the domain enforces. And
/// their provenance is <see cref="MethodologyProvenance.SyntheticTestFixture"/>, which makes
/// <c>IsCanonical</c> false, which in turn makes every assessment computed under them
/// <see cref="ShariahEligibility.MethodologyUnavailable"/> whatever the screens returned.
/// </para>
/// </remarks>
internal static class SyntheticMethodology
{
    private static readonly CalculationVersion V1 = CalculationVersion.Create(1, 0);

    internal const string ArbitraryWarning =
        "ARBITRARY TEST VALUE. Not a Shariah ruling, not derived from any source, and not to be "
        + "quoted as a threshold.";

    /// <summary>An arbitrary debt screen: debt over assets, strictly below one third.</summary>
    /// <remarks>
    /// One third is a round number picked because it makes the boundary arithmetic easy to read
    /// in a test, not because any authority was consulted.
    /// </remarks>
    internal static FinancialScreenRule DebtOverAssets { get; } = FinancialScreenRule.Create(
        "synthetic.debt-over-assets",
        V1,
        $"Total debt over total assets. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalDebt)],
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalAssets)],
        threshold: 0.3333m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6);

    /// <summary>The same screen with an inclusive comparison, to pin the boundary difference.</summary>
    internal static FinancialScreenRule DebtOverAssetsInclusive { get; } = FinancialScreenRule.Create(
        "synthetic.debt-over-assets-inclusive",
        V1,
        $"Total debt over total assets, inclusive at the line. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalDebt)],
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalAssets)],
        threshold: 0.3333m,
        ThresholdComparison.AtOrBelow,
        resultScale: 6);

    /// <summary>The same screen at a finer result scale, to pin what rounding decides.</summary>
    /// <remarks>
    /// The rule's <c>ResultScale</c> is applied before the comparison, so a value fractionally
    /// below the threshold can round onto it and fail a strictly-below test. That is a real
    /// consequence of a methodology's own rounding choice and not an arithmetic accident, and the
    /// two rules here exist so it is pinned rather than discovered later.
    /// </remarks>
    internal static FinancialScreenRule DebtOverAssetsFineScale { get; } = FinancialScreenRule.Create(
        "synthetic.debt-over-assets-fine-scale",
        V1,
        $"Total debt over total assets, at twelve decimal places. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalDebt)],
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalAssets)],
        threshold: 0.3333m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 12);

    /// <summary>An arbitrary screen with a summed numerator and a subtracted denominator term.</summary>
    internal static FinancialScreenRule LiquidityOverNetAssets { get; } = FinancialScreenRule.Create(
        "synthetic.liquidity-over-net-assets",
        V1,
        $"Cash plus interest-bearing securities over assets less receivables. {ArbitraryWarning}",
        [
            ScreenTerm.Latest(ShariahFinancialConcept.CashAndEquivalents),
            ScreenTerm.Latest(ShariahFinancialConcept.InterestBearingSecurities),
        ],
        [
            ScreenTerm.Latest(ShariahFinancialConcept.TotalAssets),
            ScreenTerm.Latest(ShariahFinancialConcept.AccountsReceivable, subtract: true),
        ],
        threshold: 0.5m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6);

    /// <summary>An arbitrary screen whose denominator averages a trailing window.</summary>
    /// <remarks>
    /// Present because some methodologies average a denominator over a trailing period, and the
    /// architecture has to be able to express that even though no such rule is sealed.
    /// </remarks>
    internal static FinancialScreenRule DebtOverAveragedCap { get; } = FinancialScreenRule.Create(
        "synthetic.debt-over-averaged-cap",
        V1,
        $"Total debt over a four-period mean market capitalisation. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalDebt)],
        [new ScreenTerm(ShariahFinancialConcept.MarketCapitalisation, AggregationMethod.TrailingArithmeticMean, 4)],
        threshold: 0.3m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6);

    /// <summary>An arbitrary advisory screen, to prove required and advisory differ.</summary>
    internal static FinancialScreenRule AdvisoryInterestIncome { get; } = FinancialScreenRule.Create(
        "synthetic.advisory-interest-income",
        V1,
        $"Interest income over revenue, advisory only. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.InterestIncome)],
        [ScreenTerm.Latest(ShariahFinancialConcept.Revenue)],
        threshold: 0.05m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6,
        required: false);

    /// <summary>An arbitrary absolute activity prohibition.</summary>
    internal static BusinessActivityRule ProhibitedActivity { get; } = BusinessActivityRule.Create(
        "synthetic.prohibited-activity",
        V1,
        $"An arbitrary prohibited activity category. {ArbitraryWarning}",
        "synthetic-prohibited-category",
        toleratedRevenueShare: null,
        ThresholdComparison.Unjudged);

    /// <summary>An arbitrary tolerated activity, to exercise the quantified-share path.</summary>
    internal static BusinessActivityRule ToleratedActivity { get; } = BusinessActivityRule.Create(
        "synthetic.tolerated-activity",
        V1,
        $"An arbitrary activity tolerated below a share. {ArbitraryWarning}",
        "synthetic-tolerated-category",
        toleratedRevenueShare: 0.05m,
        ThresholdComparison.StrictlyBelow);

    /// <summary>A synthetic methodology over the arbitrary rules above.</summary>
    internal static ShariahMethodologyDefinition Create(
        IEnumerable<BusinessActivityRule>? activity = null,
        IEnumerable<FinancialScreenRule>? financial = null,
        string suffix = "default",
        DateOnly? effectiveFrom = null,
        PurificationPolicy? purification = null) =>
        ShariahMethodologyDefinition.Create(
            ShariahMethodologyDefinition.SyntheticKeyPrefix + suffix,
            V1,
            MethodologyProvenance.SyntheticTestFixture,
            source: null,
            effectiveFrom ?? new DateOnly(2000, 1, 1),
            activity ?? [ProhibitedActivity],
            financial ?? [DebtOverAssets],
            MissingEvidencePolicy.RefuseAndReport,
            DisputePolicy.ReferForReview,
            purification ?? PurificationPolicy.Undetermined,
            $"A TEST FIXTURE. {ArbitraryWarning} It exercises the engine and states no ruling.");

    /// <summary>
    /// A methodology bound to a fabricated "authoritative" source, for testing the canonical path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This is the one fixture that can produce an eligible assessment, and it exists only
    /// so the canonical path is exercised at all.</strong> Its source citation is invented and its
    /// digest is the hash of a test string; nothing it computes is a religious finding either.
    /// </para>
    /// <para>
    /// It is named so that cannot be missed, and an architecture test asserts no shipping assembly
    /// can reach it.
    /// </para>
    /// </remarks>
    /// <summary>The fabricated source the fake-authoritative fixture cites.</summary>
    internal static MethodologySource FakeSource { get; } = MethodologySource.Create(
        "FABRICATED CITATION FOR TESTS ONLY - no such document exists",
        new string('a', 64),
        "FABRICATED PUBLISHER FOR TESTS ONLY",
        new DateOnly(2020, 1, 1));

    /// <summary>A clause reference into the fabricated source, for the canonical-path fixtures.</summary>
    /// <remarks>
    /// An authoritative methodology requires every rule to cite a clause of a document it binds,
    /// so the fixture needs one. Like everything else here it is fabricated and says so.
    /// </remarks>
    internal static ClauseReference FakeClause(string clause) => ClauseReference.Create(
        "FAKE", clause, FakeSource.ContentDigest, "en",
        $"FABRICATED CLAUSE TRANSCRIPTION FOR TESTS ONLY. {ArbitraryWarning}");

    /// <summary>The arbitrary activity rule, carrying a fabricated clause reference.</summary>
    internal static BusinessActivityRule TracedProhibitedActivity { get; } = BusinessActivityRule.Create(
        "synthetic.prohibited-activity",
        V1,
        $"An arbitrary prohibited activity category. {ArbitraryWarning}",
        "synthetic-prohibited-category",
        toleratedRevenueShare: null,
        ThresholdComparison.Unjudged,
        required: true,
        source: FakeClause("1/1"));

    /// <summary>The arbitrary debt screen, carrying a fabricated clause reference.</summary>
    internal static FinancialScreenRule TracedDebtOverAssets { get; } = FinancialScreenRule.Create(
        "synthetic.debt-over-assets",
        V1,
        $"Total debt over total assets. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalDebt)],
        [ScreenTerm.Latest(ShariahFinancialConcept.TotalAssets)],
        threshold: 0.3333m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6,
        required: true,
        source: FakeClause("2/1"));

    /// <summary>The arbitrary advisory screen, carrying a fabricated clause reference.</summary>
    internal static FinancialScreenRule TracedAdvisoryInterestIncome { get; } = FinancialScreenRule.Create(
        "synthetic.advisory-interest-income",
        V1,
        $"Interest income over revenue, advisory only. {ArbitraryWarning}",
        [ScreenTerm.Latest(ShariahFinancialConcept.InterestIncome)],
        [ScreenTerm.Latest(ShariahFinancialConcept.Revenue)],
        threshold: 0.05m,
        ThresholdComparison.StrictlyBelow,
        resultScale: 6,
        required: false,
        source: FakeClause("2/2"));

    internal static ShariahMethodologyDefinition CreateFakeAuthoritative(
        IEnumerable<BusinessActivityRule>? activity = null,
        IEnumerable<FinancialScreenRule>? financial = null,
        DateOnly? effectiveFrom = null) =>
        ShariahMethodologyDefinition.Create(
            "fake-authoritative-for-tests-only",
            V1,
            MethodologyProvenance.AuthoritativeSource,
            FakeSource,
            effectiveFrom ?? new DateOnly(2000, 1, 1),
            activity ?? [TracedProhibitedActivity],
            financial ?? [TracedDebtOverAssets],
            MissingEvidencePolicy.RefuseAndReport,
            DisputePolicy.ReferForReview,
            PurificationPolicy.Undetermined,
            $"A TEST FIXTURE WITH A FABRICATED CITATION. {ArbitraryWarning}");
}
