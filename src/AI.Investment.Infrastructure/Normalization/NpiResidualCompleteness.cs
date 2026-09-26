using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>The state of one numerator source family for one issuer and period.</summary>
public enum NpiFamilyStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Every amount of the family is established by an admissible authority.</summary>
    Complete = 1,

    /// <summary>An established amount that is a lower bound of the family, not its whole.</summary>
    LowerBound = 2,

    /// <summary>No evidence of the family. Never zero.</summary>
    Absent = 3,

    /// <summary>The family is disclosed only inside a mixed line (Q3-A: no allocation).</summary>
    Mixed = 4,

    /// <summary>The family is disclosed only inside a netted line (Q4-A: not gross).</summary>
    Netted = 5,

    /// <summary>Equal-authority evidence disagrees.</summary>
    Conflict = 6,

    /// <summary>No sealed authority can classify any amount into this family.</summary>
    NoAuthority = 7,
}

/// <summary>The aggregate numerator completeness state. There is no boolean shortcut.</summary>
public enum NpiNumeratorAggregate
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Every required family complete and no residual remains.</summary>
    Complete = 1,

    /// <summary>An established lower bound exists; at least one family is incomplete.</summary>
    LowerBoundOnly = 2,

    /// <summary>The activity family is incomplete and nothing is established.</summary>
    IncompleteActivity = 3,

    /// <summary>The ownership family is incomplete and nothing is established.</summary>
    IncompleteOwnership = 4,

    /// <summary>A required family is disclosed only mixed.</summary>
    IncompleteMixed = 5,

    /// <summary>Unclassified residual remains after the families.</summary>
    IncompleteResidual = 6,

    /// <summary>Evidence conflicts.</summary>
    Conflict = 7,

    /// <summary>The interest family has no established amount while the other families are complete.</summary>
    IncompleteInterest = 8,
}

/// <summary>
/// SHAR-REVIEW-NPI-A's numerator closure model: three source families kept apart, plus the
/// residual, combined without any boolean shortcut.
/// </summary>
public sealed record NpiNumeratorCompleteness(
    NpiFamilyStatus Interest, NpiFamilyStatus Activity, NpiFamilyStatus Ownership, NpiFamilyStatus Residual)
{
    /// <summary>The aggregate state. Complete only when all four are complete.</summary>
    public NpiNumeratorAggregate Aggregate
    {
        get
        {
            NpiFamilyStatus[] all = [Interest, Activity, Ownership, Residual];

            if (all.Any(s => s == NpiFamilyStatus.NotEvaluated))
            {
                return NpiNumeratorAggregate.NotEvaluated;
            }

            if (all.All(s => s == NpiFamilyStatus.Complete))
            {
                return NpiNumeratorAggregate.Complete;
            }

            if (all.Any(s => s == NpiFamilyStatus.Conflict))
            {
                return NpiNumeratorAggregate.Conflict;
            }

            if (all.Any(s => s == NpiFamilyStatus.Mixed))
            {
                return NpiNumeratorAggregate.IncompleteMixed;
            }

            // An established lower bound is reported as such, whatever else is incomplete.
            if (all.Any(s => s == NpiFamilyStatus.LowerBound))
            {
                return NpiNumeratorAggregate.LowerBoundOnly;
            }

            return Activity != NpiFamilyStatus.Complete ? NpiNumeratorAggregate.IncompleteActivity
                : Ownership != NpiFamilyStatus.Complete ? NpiNumeratorAggregate.IncompleteOwnership
                : Interest != NpiFamilyStatus.Complete ? NpiNumeratorAggregate.IncompleteInterest
                : NpiNumeratorAggregate.IncompleteResidual;
        }
    }
}

/// <summary>Whether the Q5-D2 denominator is established, for lower-bound mathematics.</summary>
public enum DenominatorIntegrity
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>
    /// Separately reported gross other income is present, and no mixed or netted line of a D2 kind
    /// exists in the period: the denominator is established over the sealed candidate set.
    /// </summary>
    CompleteUnderD2 = 1,

    /// <summary>A mixed line carries D2-kind income that is not separately reported.</summary>
    PartialOtherIncome = 2,

    /// <summary>A netted line can contain D2-kind gross income that is not separately reported.</summary>
    NettedOtherIncome = 3,

    /// <summary>No separately reported gross other income.</summary>
    MissingOtherIncome = 4,

    /// <summary>Equal-authority amounts disagree.</summary>
    ConflictingOtherIncome = 5,
}

/// <summary>The denominator-integrity classification of one pair.</summary>
public sealed record DenominatorIntegrityResult(DenominatorIntegrity Integrity, bool ProvenUnderstated, IReadOnlyList<string> Lines);

/// <summary>A V1 to V2 research-result transition.</summary>
public sealed record Rule344ResearchTransition(Rule344ResearchResult V1, Rule344ResearchResult V2, DenominatorIntegrityResult Integrity, NpiNumeratorCompleteness Numerator)
{
    /// <summary>"Fail->Fail", "Fail->Refused", "Refused->Refused" or "Refused->Fail".</summary>
    public string Kind => Short(V1.Outcome) + "->" + Short(V2.Outcome);

    private static string Short(Rule344ResearchOutcome outcome) => outcome switch
    {
        Rule344ResearchOutcome.ResearchPass => "Pass",
        Rule344ResearchOutcome.ResearchFail => "Fail",
        _ => "Refused",
    };
}

/// <summary>
/// The SHAR-REVIEW-NPI-A definitions: numerator completeness across the three source families, the
/// Q5-D2 denominator integrity rule, and the V2 successor of the clause 3/4/4 research result.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Activity and ownership have no authority.</strong> The sealed methodology's
/// business-activity layer screens a company's primary activity under one company-level category.
/// It classifies no activity category, and no producer assigns any company to that category. No
/// sealed authority classifies an owned asset or instrument. Clause 3/4/3 is unresolved and is not
/// used. Both families are therefore <see cref="NpiFamilyStatus.NoAuthority"/>, as is the residual,
/// and no pair's numerator is complete.
/// </para>
/// <para>
/// <strong>Lower-bound mathematics.</strong> A numerator lower bound proves a ratio exceeds the
/// threshold only against an established denominator. If positive gross other income may be missing
/// from the denominator, the denominator is itself only a lower estimate, and the lower bound over
/// it can overstate the true ratio. Such a pair is not a proven Fail.
/// </para>
/// </remarks>
public static class NpiResidualCompleteness
{
    /// <summary>The V2 evaluator identity.</summary>
    public const string EvaluatorV2Id = "research.shariah.rule-3-4-4-npi-a-lower-bound-v2@1";

    /// <summary>Mixed candidate concepts that carry D2-kind income (interest, dividend, other income).</summary>
    public static IReadOnlyList<string> MixedD2Kind { get; } =
        ["InvestmentIncomeInterestAndDividend", "InterestAndDividendIncomeOperating", "InterestAndOtherIncome"];

    /// <summary>Netted candidate concepts that can contain D2-kind gross income.</summary>
    public static IReadOnlyList<string> NettedD2Kind { get; } =
        ["NonoperatingIncomeExpense", "OtherNonoperatingIncomeExpense", "InterestIncomeExpenseNet", "InterestIncomeExpenseNonoperatingNet"];

    /// <summary>Candidate concepts evidencing income from owned assets other than interest.</summary>
    public static IReadOnlyList<string> OwnershipIncome { get; } =
        ["InvestmentIncomeDividend", "InvestmentIncomeInterestAndDividend", "GainLossOnInvestments", "IncomeLossFromEquityMethodInvestments"];

    /// <summary>The sealed activity authority for revenue sources. None exists.</summary>
    public static string? ActivityRevenueSourceAuthority => null;

    /// <summary>The sealed ownership (asset/instrument) authority. None exists.</summary>
    public static string? OwnershipAssetAuthority => null;

    /// <summary>The NpiCompletenessDefinition canonical lines.</summary>
    public static IReadOnlyList<string> CompletenessDefinitionLines { get; } =
    [
        "families=NPI-INTEREST,NPI-ACTIVITY,NPI-OWNERSHIP,RESIDUAL",
        "interest=largest single gross single-kind interest fact of the period; lower bound; never summed",
        "interest.mixed=Mixed; interest.netted-only=Netted; interest.absent=Absent; interest.conflict=Conflict",
        "activity.authority=none; status=NoAuthority",
        "ownership.authority=none; 3/4/3 not used; status=NoAuthority",
        "residual.authority=none; status=NoAuthority",
        "aggregate=Complete only if all four Complete; no boolean shortcut",
        "absence-is-zero=never",
        "interest-deduplication=ownership never re-counts an amount the interest family holds",
    ];

    /// <summary>The DenominatorIntegrityDefinition canonical lines.</summary>
    public static IReadOnlyList<string> DenominatorIntegrityDefinitionLines { get; } =
    [
        "denominator=Q5-D2 revenue + separately reported gross other income",
        "gross-d2=" + string.Join(",", NpiResearchProfileEvaluator.GrossOtherIncome),
        "partial-if-mixed=" + string.Join(",", MixedD2Kind),
        "netted-if=" + string.Join(",", NettedD2Kind),
        "netted.proven-understated=a netted line exceeds the separately reported gross D2 sum",
        "complete=gross D2 present, no mixed D2 line, no netted D2 line, no conflict",
        "scope=the sealed IncomeCandidateEvidenceReader@1 candidate set; issuer extensions reported, not classified",
        "lower-bound-fail=requires CompleteUnderD2; otherwise DenominatorIncompleteForLowerBoundFail",
    ];

    /// <summary>NpiCompletenessDefinitionDigest.</summary>
    public static string CompletenessDefinitionDigest =>
        TotalDebtDefinition.Digest("shar-review-npi-a-completeness-definition@1", CompletenessDefinitionLines.ToList());

    /// <summary>DenominatorIntegrityDefinitionDigest.</summary>
    public static string DenominatorIntegrityDefinitionDigest =>
        TotalDebtDefinition.Digest("shar-review-npi-a-denominator-integrity-definition@1", DenominatorIntegrityDefinitionLines.ToList());

    /// <summary>The newest publication of each candidate concept for the period; null on a same-day conflict.</summary>
    public static List<IncomeCandidateFact>? PeriodFacts(IReadOnlyList<IncomeCandidateFact> facts, DateOnly period, DateTime cutoffUtc)
    {
        var result = new List<IncomeCandidateFact>();

        foreach (var g in facts.Where(f => f.PublishedAtUtc <= cutoffUtc && f.PeriodEnd == period
                     && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber is >= 350 and <= 380)
                 .GroupBy(x => x.Concept, StringComparer.Ordinal))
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

    /// <summary>Classifies the Q5-D2 denominator of one period.</summary>
    public static DenominatorIntegrityResult ClassifyDenominator(List<IncomeCandidateFact>? periodFacts)
    {
        if (periodFacts is null)
        {
            return new(DenominatorIntegrity.ConflictingOtherIncome, false, ["same-day amounts disagree"]);
        }

        var gross = periodFacts.Where(f => NpiResearchProfileEvaluator.GrossOtherIncome.Contains(f.Concept, StringComparer.Ordinal)).ToList();

        if (gross.Count == 0)
        {
            return new(DenominatorIntegrity.MissingOtherIncome, false, ["no separately reported gross other income"]);
        }

        var mixed = periodFacts.Where(f => MixedD2Kind.Contains(f.Concept, StringComparer.Ordinal)).Select(f => f.Concept).Order(StringComparer.Ordinal).ToList();

        if (mixed.Count > 0)
        {
            return new(DenominatorIntegrity.PartialOtherIncome, false, mixed);
        }

        var netted = periodFacts.Where(f => NettedD2Kind.Contains(f.Concept, StringComparer.Ordinal)).OrderBy(f => f.Concept, StringComparer.Ordinal).ToList();

        if (netted.Count > 0)
        {
            // A netted line larger than every separately reported gross amount together proves that
            // unreported gross D2 income exists: income minus expense cannot exceed its own income.
            var grossSum = gross.Sum(f => f.Amount);

            return new(DenominatorIntegrity.NettedOtherIncome, netted.Any(f => f.Amount > grossSum),
                netted.Select(f => f.Concept).ToList());
        }

        return new(DenominatorIntegrity.CompleteUnderD2, false, []);
    }

    /// <summary>The numerator closure state of one period, from the V1 result.</summary>
    public static NpiNumeratorCompleteness Numerator(Rule344ResearchResult v1)
    {
        ArgumentNullException.ThrowIfNull(v1);

        var interest = v1.InterestLowerBound is not null ? NpiFamilyStatus.LowerBound
            : v1.Refusal switch
            {
                Rule344ResearchRefusal.MixedIncomeUnallocatable => NpiFamilyStatus.Mixed,
                Rule344ResearchRefusal.NettedIncomeUnresolved => NpiFamilyStatus.Netted,
                Rule344ResearchRefusal.ConflictingDisclosure => NpiFamilyStatus.Conflict,
                _ => NpiFamilyStatus.Absent,
            };

        return new NpiNumeratorCompleteness(interest, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority);
    }

    /// <summary>
    /// The V2 successor of one V1 result: a V1 ResearchFail survives only over a denominator that
    /// is <see cref="DenominatorIntegrity.CompleteUnderD2"/>. Every other V1 result carries over
    /// unchanged. V2 adds a condition, so no refusal can become a Fail and no Pass can appear.
    /// </summary>
    public static Rule344ResearchTransition Transition(Rule344ResearchResult v1, IReadOnlyList<IncomeCandidateFact> facts, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(facts);

        var integrity = v1.Period is { } period && v1.DenominatorReady
            ? ClassifyDenominator(PeriodFacts(facts, period, cutoffUtc))
            : new DenominatorIntegrityResult(DenominatorIntegrity.NotEvaluated, false, []);

        var v2 = v1.Outcome == Rule344ResearchOutcome.ResearchFail && integrity.Integrity != DenominatorIntegrity.CompleteUnderD2
            ? v1 with
            {
                Outcome = Rule344ResearchOutcome.ResearchRefused,
                Refusal = Rule344ResearchRefusal.DenominatorIncompleteForLowerBoundFail,
                Detail = "the lower bound exceeds the threshold only over a denominator that is not established ("
                    + integrity.Integrity + (integrity.ProvenUnderstated ? ", proven understated" : string.Empty) + ")",
            }
            : v1;

        return new Rule344ResearchTransition(v1, v2, integrity, Numerator(v1));
    }
}
