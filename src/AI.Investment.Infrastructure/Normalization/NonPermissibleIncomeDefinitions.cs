using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// The sealed definitions of clause 3/4/4's numerator, denominator and rule, each with a digest.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Loaded, not invented.</strong> The rule is the methodology's
/// <c>aaoifi.ss21.prohibited-income-over-total-income</c>: <c>NonPermissibleIncome</c> over
/// <c>Revenue</c>, both <c>LatestKnowablePeriod</c> with one trailing period, threshold 0.05,
/// <c>AtOrBelow</c>, scale 6. A test reads the methodology and holds these lines to it.
/// </para>
/// <para>
/// <strong>The numerator is recorded as blocked, because it is.</strong> No sealed methodology
/// language and no sealed owner interpretation classifies any income category as non-permissible,
/// and the clause leaves its own universe open ("or in some other way"). The definition therefore
/// accepts no category and cannot be complete; it is sealed in that state so the blocker is a
/// digest-bound fact rather than an absence.
/// </para>
/// <para>
/// <strong>The denominator is the sealed concept, marked provisional.</strong> The methodology maps
/// "total income of the corporation" to <c>Revenue</c> provisionally, with REVIEW-5 open on whether
/// it means revenue, gross income or total income including non-operating items. That provisional
/// status is bound into the digest rather than hidden.
/// </para>
/// </remarks>
public static class NonPermissibleIncomeDefinitions
{
    /// <summary>The sealed methodology digest this stage was run against.</summary>
    public const string MethodologyDigest = "c428cfc03a5eab201d931adab2b15a6a557e468ed03c3a78114b84a2fd59e556";

    /// <summary>The owner research interpretation digest; it classifies no income category.</summary>
    public const string OwnerInterpretationDigest = "9ac038701e4fd39127b530c1d11c88af036ae66f04acd0140746936f903def98";

    /// <summary>The numerator definition.</summary>
    public static IReadOnlyList<string> NumeratorLines { get; } =
    [
        "concept=NonPermissibleIncome",
        "clause=3/4/4",
        "methodology=" + MethodologyDigest,
        "text=income generated from a prohibited component, by a prohibited activity, by ownership of a prohibited asset, or in some other way",
        "accepted-categories=none",
        "category-universe=open:no-sealed-authority-closes-it",
        "classification-authority=admissible:SealedMethodologyLanguage|SealedOwnerResearchInterpretation|ExternalQualifiedShariahRuling;none-supplied",
        "owner-interpretation=" + OwnerInterpretationDigest + ":classifies-no-income",
        "ai-or-model-authority=impossible:no-enum-member",
        "interest-income-shortcut=forbidden",
        "accounting-candidates=" + IncomeCandidateEvidenceReader.ReaderId + ":" + string.Join(",",
            IncomeCandidateEvidenceReader.Candidates.Select(c => c.Concept + "/" + c.Composition)) + ":never-classified",
        "mixed=refuse,never-taken-whole",
        "netting=undefined:refuse,no-abs",
        "absence=not-zero",
        "zero=only-authoritative-explicit-zero-of-whole-numerator",
        "completeness=closed-universe-covered-or-authoritative-aggregate",
        "aggregation=LatestKnowablePeriod,trailing-1",
        "status=" + NonPermissibleIncomeDefinition.SealedToday.Status,
        "evaluator=" + NonPermissibleIncomeNumerator.EvaluatorId,
    ];

    /// <summary>The denominator definition.</summary>
    public static IReadOnlyList<string> DenominatorLines { get; } =
    [
        "concept=Revenue",
        "clause-text=total income of the corporation",
        "mapping=provisional:REVIEW-5-open:revenue|gross-income|total-income-including-non-operating",
        "normalized-attribute=financials.revenue:annual",
        "normalized-tags=RevenueFromContractWithCustomerExcludingAssessedTax,Revenues,SalesRevenueNet:first-yielding-tag-per-company",
        "period=LatestKnowablePeriod,trailing-1,annual-fiscal-period;interim-question-REVIEW-6-open",
        "publication=filed-date",
        "restatement=newest-publication-day-for-the-period",
        "value=positive-only",
        "currency=as-reported,never-converted",
    ];

    /// <summary>The rule definition.</summary>
    public static IReadOnlyList<string> RuleLines { get; } =
    [
        "rule=aaoifi.ss21.prohibited-income-over-total-income",
        "clause=3/4/4",
        "numerator=" + Digest("shar-data-1d-npi-definition@1", NumeratorLines),
        "denominator=" + Digest("shar-data-1d-total-income-definition@1", DenominatorLines),
        "threshold=0.05",
        "comparison=AtOrBelow",
        "scale=6",
        "rounding=ToEven",
        "computable-only-when=numerator-established,denominator-established,both-published-by-cutoff,same-currency,denominator>0",
        "population=research-business-frame:independent-of-market-cap-and-debt",
        "outcome=research-only:not-a-verdict",
    ];

    /// <summary>The numerator definition digest.</summary>
    public static string NumeratorDigest => Digest("shar-data-1d-npi-definition@1", NumeratorLines);

    /// <summary>The denominator definition digest.</summary>
    public static string DenominatorDigest => Digest("shar-data-1d-total-income-definition@1", DenominatorLines);

    /// <summary>The rule definition digest.</summary>
    public static string RuleDigest => Digest("shar-data-1d-rule-3-4-4-definition@1", RuleLines);

    private static string Digest(string schema, IReadOnlyList<string> lines) => TotalDebtDefinition.Digest(schema, lines);
}
