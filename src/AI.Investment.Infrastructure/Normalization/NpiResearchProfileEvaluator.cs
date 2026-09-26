using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>The research outcome of clause 3/4/4 under a sealed owner NPI research interpretation.</summary>
public enum Rule344ResearchOutcome
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Passes the research implementation of SS21 3/4/4 under the sealed interpretation. Not "halal".</summary>
    ResearchPass = 1,

    /// <summary>Fails the research implementation of SS21 3/4/4 under the sealed interpretation. Not "haram".</summary>
    ResearchFail = 2,

    /// <summary>Not decided; <see cref="Rule344ResearchRefusal"/> says why.</summary>
    ResearchRefused = 3,
}

/// <summary>Why a pair was refused. Absence never becomes zero.</summary>
public enum Rule344ResearchRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,

    /// <summary>No disclosure of any selected category for the period.</summary>
    NoCandidateDisclosure = 1,

    /// <summary>Income in the period could not be classified. Reserved; the residual is reported as <see cref="NumeratorIncomplete"/>.</summary>
    UnclassifiedIncome = 2,

    /// <summary>A mixed line carries a selected category; no allocation exists (Q3-A).</summary>
    MixedIncomeUnallocatable = 3,

    /// <summary>A selected category is disclosed only netted (Q4-A).</summary>
    NettedIncomeUnresolved = 4,

    /// <summary>The numerator is incomplete and its lower bound does not decide the comparison.</summary>
    NumeratorIncomplete = 5,

    /// <summary>No denominator evidence exists.</summary>
    DenominatorMissing = 6,

    /// <summary>The denominator is zero or below.</summary>
    DenominatorNotPositive = 7,

    /// <summary>The selected denominator mapping (Q5) has no evidence for the period.</summary>
    DenominatorAccountingMappingUnavailable = 8,

    /// <summary>No admissible period (Q6) was published by the cutoff.</summary>
    PeriodNotAdmissible = 9,

    /// <summary>Currencies differ; nothing is converted.</summary>
    CurrencyMismatch = 10,

    /// <summary>Equal-authority amounts for the period disagree.</summary>
    ConflictingDisclosure = 11,

    /// <summary>Any other explicitly stated reason.</summary>
    OtherExplicitReason = 12,

    /// <summary>
    /// SHAR-REVIEW-NPI-A (V2 results only): the lower bound exceeds the threshold, but the Q5-D2
    /// denominator is not established, so it may be understated. The V1 evaluator never returns it.
    /// </summary>
    DenominatorIncompleteForLowerBoundFail = 13,
}

/// <summary>One pair's evaluation under the sealed profile.</summary>
public sealed record Rule344ResearchResult(
    Rule344ResearchOutcome Outcome,
    Rule344ResearchRefusal Refusal,
    string Detail,
    DateOnly? Period,
    decimal? Denominator,
    decimal? InterestLowerBound,
    string? InterestConcept,
    decimal? LowerBoundRatio,
    bool DenominatorReady,
    bool NumeratorLowerBoundReady)
{
    /// <summary>Always false under this profile: the residual category has no admissible authority.</summary>
    public static bool NumeratorComplete => false;

    /// <summary>Decided in either direction.</summary>
    public bool Computable => Outcome is Rule344ResearchOutcome.ResearchPass or Rule344ResearchOutcome.ResearchFail;
}

/// <summary>
/// Evaluates clause 3/4/4 for one issuer at one cutoff under the sealed SHAR-REVIEW-NPI-R profile
/// Q1-C / Q2-B / Q3-A / Q4-A / Q5-D2 / Q6-A / Q7-B, from held accounting evidence only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Only the sealed profile is implemented.</strong> Construction refuses any other
/// selection set, so interest can never be counted under an option nobody chose, and no option has
/// a default.
/// </para>
/// <para>
/// <strong>Lower bound, one direction.</strong> The residual category (activity- and
/// ownership-derived prohibited revenue) has no admissible classification authority - Q7-B would
/// need a sealed activity authority and none exists - so the numerator is never complete. The
/// largest single gross single-kind interest fact of the period is a lower bound of the numerator.
/// Facts are never summed, because accounting lines can overlap. If that lower bound alone fails
/// the sealed comparison, the whole numerator does too, and the pair is a research Fail. Otherwise
/// it refuses as <see cref="Rule344ResearchRefusal.NumeratorIncomplete"/>. Nothing can pass.
/// </para>
/// <para>
/// <strong>Denominator Q5-D2, period Q6-A.</strong> The latest annual revenue period published by
/// the cutoff fixes the period. The denominator is that revenue plus every separately reported gross
/// other-income fact of the same period: interest, dividend and other non-operating income. A period
/// with none refuses; absence is never zero. This is an owner research accounting
/// operationalization, not an AAOIFI definition.
/// </para>
/// </remarks>
public sealed class NpiResearchProfileEvaluator
{
    /// <summary>The evaluator identity.</summary>
    public const string EvaluatorId = "research.shariah.rule-3-4-4-npi-r-lower-bound@1";

    /// <summary>The only selection set this evaluator implements.</summary>
    public static IReadOnlyDictionary<string, string> SealedProfile { get; } = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        ["Q1"] = "Q1-C", ["Q2"] = "Q2-B", ["Q3"] = "Q3-A", ["Q4"] = "Q4-A", ["Q5"] = "Q5-D2", ["Q6"] = "Q6-A", ["Q7"] = "Q7-B",
    };

    /// <summary>Gross single-kind interest-income concepts: the interest category (Q1-C via 3/4/6/1).</summary>
    public static IReadOnlyList<string> GrossInterest { get; } = ["InvestmentIncomeInterest", "InterestIncomeOther", "InterestIncomeOperating"];

    /// <summary>Mixed concepts carrying interest (Q3-A refuses the period).</summary>
    public static IReadOnlyList<string> MixedInterest { get; } = ["InvestmentIncomeInterestAndDividend", "InterestAndDividendIncomeOperating", "InterestAndOtherIncome"];

    /// <summary>Netted concepts carrying interest (Q4-A: cannot stand for the category).</summary>
    public static IReadOnlyList<string> NettedInterest { get; } = ["InterestIncomeExpenseNet", "InterestIncomeExpenseNonoperatingNet"];

    /// <summary>Separately reported gross other income added to revenue under Q5-D2.</summary>
    public static IReadOnlyList<string> GrossOtherIncome { get; } =
        ["InvestmentIncomeInterest", "InterestIncomeOther", "InterestIncomeOperating", "InvestmentIncomeDividend", "OtherNonoperatingIncome"];

    private readonly decimal _threshold;
    private readonly ThresholdComparison _comparison;
    private readonly int _scale;

    /// <summary>Creates the evaluator for the sealed profile and the sealed 3/4/4 threshold, comparison and scale.</summary>
    public NpiResearchProfileEvaluator(OwnerNpiResearchInterpretation interpretation, decimal threshold, ThresholdComparison comparison, int scale)
    {
        ArgumentNullException.ThrowIfNull(interpretation);

        if (interpretation.Selections.Count != SealedProfile.Count
            || SealedProfile.Any(s => !interpretation.Selections.TryGetValue(s.Key, out var chosen) || chosen != s.Value))
        {
            throw new NotSupportedException(
                "Only the sealed profile " + string.Join("/", SealedProfile.Values) + " is implemented; this selection set refuses.");
        }

        // A lower bound decides only an upper-limit comparison: the true ratio is at least the bound.
        if (comparison is not (ThresholdComparison.AtOrBelow or ThresholdComparison.StrictlyBelow))
        {
            throw new NotSupportedException("A numerator lower bound can decide only an upper-limit comparison.");
        }

        _threshold = threshold;
        _comparison = comparison;
        _scale = scale;
    }

    /// <summary>
    /// Evaluates one pair. <paramref name="revenue"/> is the member's annual revenue series;
    /// <paramref name="facts"/> are its income-candidate facts. Both are filtered to the cutoff here.
    /// </summary>
    public Rule344ResearchResult Evaluate(IReadOnlyList<IncomePeriodPoint> revenue, IReadOnlyList<IncomeCandidateFact> facts, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(revenue);
        ArgumentNullException.ThrowIfNull(facts);

        // ---- period (Q6-A) and revenue --------------------------------------------------------------
        var selected = LatestKnowableIncomePeriod.Select(revenue, cutoffUtc);

        if (selected.Status != IncomeDenominatorStatus.Selected)
        {
            var refusal = selected.Status switch
            {
                IncomeDenominatorStatus.NotYetPublished => Rule344ResearchRefusal.PeriodNotAdmissible,
                IncomeDenominatorStatus.ConflictingFacts => Rule344ResearchRefusal.ConflictingDisclosure,
                IncomeDenominatorStatus.NotPositive => Rule344ResearchRefusal.DenominatorNotPositive,
                _ => Rule344ResearchRefusal.DenominatorMissing,
            };

            return Refused(refusal, "revenue: " + selected.Status, selected.Point?.PeriodEnd, null, null, null, false, false);
        }

        var point = selected.Point!;
        var period = point.PeriodEnd;
        var latest = Latest(facts.Where(f => f.PublishedAtUtc <= cutoffUtc && IsAnnual(f) && f.PeriodEnd == period).ToList());

        if (latest is null)
        {
            return Refused(Rule344ResearchRefusal.ConflictingDisclosure, "same-day candidate amounts disagree", period, null, null, null, false, false);
        }

        // ---- denominator (Q5-D2) ------------------------------------------------------------------------
        var other = latest.Where(f => GrossOtherIncome.Contains(f.Concept, StringComparer.Ordinal)).ToList();
        var (denominator, denominatorRefusal, denominatorDetail) = other.Count == 0
            ? ((decimal?)null, Rule344ResearchRefusal.DenominatorAccountingMappingUnavailable, "no separately reported gross other income")
            : other.Any(f => f.Currency != point.Currency)
                ? (null, Rule344ResearchRefusal.CurrencyMismatch, "other income currency differs from revenue")
                : other.Any(f => f.Amount < 0m)
                    ? (null, Rule344ResearchRefusal.OtherExplicitReason, "negative gross other income")
                    : point.Amount + other.Sum(f => f.Amount) is var total && total > 0m
                        ? (total, Rule344ResearchRefusal.None, "revenue + gross other income")
                        : (null, Rule344ResearchRefusal.DenominatorNotPositive, "revenue + gross other income not positive");

        // ---- numerator lower bound (Q1-C, Q2-B, Q3-A, Q4-A) --------------------------------------------
        var gross = latest.Where(f => GrossInterest.Contains(f.Concept, StringComparer.Ordinal)).ToList();
        var (bound, boundConcept, numeratorRefusal, numeratorDetail) =
            latest.Any(f => MixedInterest.Contains(f.Concept, StringComparer.Ordinal))
                ? ((decimal?)null, (string?)null, Rule344ResearchRefusal.MixedIncomeUnallocatable, "a mixed interest line; no allocation exists")
                : gross.Count > 0
                    ? gross.Any(f => f.Amount < 0m)
                        ? (null, null, Rule344ResearchRefusal.OtherExplicitReason, "negative gross interest")
                        : gross.Any(f => f.Currency != point.Currency)
                            ? (null, null, Rule344ResearchRefusal.CurrencyMismatch, "interest currency differs from revenue")
                            : (Largest(gross).Amount, Largest(gross).Concept, Rule344ResearchRefusal.None, "largest single gross interest fact")
                    : latest.Any(f => NettedInterest.Contains(f.Concept, StringComparer.Ordinal))
                        ? (null, null, Rule344ResearchRefusal.NettedIncomeUnresolved, "interest disclosed only netted")
                        : (null, null, Rule344ResearchRefusal.NoCandidateDisclosure, "no interest disclosure");

        if (denominator is null)
        {
            return Refused(denominatorRefusal, denominatorDetail, period, null, bound, boundConcept, false, bound is not null);
        }

        if (bound is not { } lower)
        {
            return Refused(numeratorRefusal, numeratorDetail, period, denominator, null, null, true, false);
        }

        var ratio = Math.Round(lower / denominator.Value, _scale, MidpointRounding.ToEven);
        var withinLimit = _comparison == ThresholdComparison.AtOrBelow ? ratio <= _threshold : ratio < _threshold;

        return withinLimit
            ? new Rule344ResearchResult(Rule344ResearchOutcome.ResearchRefused, Rule344ResearchRefusal.NumeratorIncomplete,
                "residual prohibited-source revenue unestablished; the lower bound does not decide", period, denominator, lower, boundConcept, ratio, true, true)
            : new Rule344ResearchResult(Rule344ResearchOutcome.ResearchFail, Rule344ResearchRefusal.None,
                "the interest lower bound alone fails the sealed comparison", period, denominator, lower, boundConcept, ratio, true, true);
    }

    private static Rule344ResearchResult Refused(
        Rule344ResearchRefusal refusal, string detail, DateOnly? period, decimal? denominator, decimal? bound, string? concept, bool denominatorReady, bool boundReady) =>
        new(Rule344ResearchOutcome.ResearchRefused, refusal, detail, period, denominator, bound, concept, null, denominatorReady, boundReady);

    /// <summary>The largest fact; ties break on concept name so the choice is order-invariant.</summary>
    private static IncomeCandidateFact Largest(List<IncomeCandidateFact> facts) =>
        facts.OrderByDescending(f => f.Amount).ThenBy(f => f.Concept, StringComparer.Ordinal).First();

    /// <summary>The newest publication of each concept; null when same-day values disagree.</summary>
    private static List<IncomeCandidateFact>? Latest(List<IncomeCandidateFact> facts)
    {
        var result = new List<IncomeCandidateFact>();

        foreach (var g in facts.GroupBy(x => x.Concept, StringComparer.Ordinal))
        {
            var newest = g.Max(x => DateOnly.FromDateTime(x.PublishedAtUtc));
            var same = g.Where(x => DateOnly.FromDateTime(x.PublishedAtUtc) == newest).ToList();

            if (same.Select(x => (x.Amount, x.Currency)).Distinct().Count() > 1)
            {
                return null;
            }

            result.Add(same.OrderBy(x => x.Accession, StringComparer.Ordinal).First());
        }

        return result;
    }

    private static bool IsAnnual(IncomeCandidateFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber is >= 350 and <= 380;
}
