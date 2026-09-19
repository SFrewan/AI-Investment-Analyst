using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>How a measured value is compared against a methodology's threshold.</summary>
/// <remarks>
/// Stated rather than assumed, because the difference between <c>&lt;</c> and <c>&lt;=</c> decides
/// the case of a company sitting exactly on the line - and methodologies differ about it. A
/// comparison nobody wrote down is one the arithmetic chose.
/// </remarks>
public enum ThresholdComparison
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Passes when the value is strictly below the threshold.</summary>
    StrictlyBelow = 1,

    /// <summary>Passes when the value is at or below the threshold.</summary>
    AtOrBelow = 2,

    /// <summary>Passes when the value is strictly above the threshold.</summary>
    StrictlyAbove = 3,

    /// <summary>Passes when the value is at or above the threshold.</summary>
    AtOrAbove = 4,
}

/// <summary>
/// What a financial-screen formula is built from, named semantically rather than by XBRL tag.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An accounting tag is not a religious concept.</strong> "Interest-bearing debt" is a
/// ruling's term; <c>us-gaap:LongTermDebtNoncurrent</c> is a filer's tag, and the mapping between
/// them is a judgement that belongs to the methodology rather than to whoever wrote the query.
/// Naming the concept here and resolving tags separately keeps that judgement reviewable.
/// </para>
/// <para>
/// The set is deliberately the union of what recognised methodologies are known to reference. A
/// methodology uses the ones its own rules need and no others.
/// </para>
/// </remarks>
public enum ShariahFinancialConcept
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    TotalAssets = 1,
    TotalDebt = 2,
    ShortTermDebt = 3,
    LongTermDebt = 4,
    CashAndEquivalents = 5,
    InterestBearingSecurities = 6,
    AccountsReceivable = 7,
    Revenue = 8,
    InterestIncome = 9,
    NonPermissibleIncome = 10,
    MarketCapitalisation = 11,
    TotalEquity = 12,
}

/// <summary>How a concept's value is taken across time when a methodology averages.</summary>
public enum AggregationMethod
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>The single latest period knowable at the cutoff.</summary>
    LatestKnowablePeriod = 1,

    /// <summary>The arithmetic mean over a declared trailing window.</summary>
    TrailingArithmeticMean = 2,
}

/// <summary>
/// One term of a financial-screen formula: a concept, how it is taken across time, and its sign.
/// </summary>
public sealed record ScreenTerm(
    ShariahFinancialConcept Concept,
    AggregationMethod Aggregation,
    int TrailingPeriods,
    bool Subtract = false)
{
    public static ScreenTerm Latest(ShariahFinancialConcept concept, bool subtract = false) =>
        new(concept, AggregationMethod.LatestKnowablePeriod, 1, subtract);

    public IReadOnlyList<string> Canonical() =>
    [
        $"term={Concept}",
        $"term-aggregation={Aggregation}",
        $"term-periods={TrailingPeriods.ToString(CultureInfo.InvariantCulture)}",
        $"term-subtract={Subtract}",
    ];

    public override string ToString() =>
        $"{(Subtract ? "-" : "+")}{Concept} ({Aggregation}×{TrailingPeriods})";
}

/// <summary>
/// One quantitative Shariah screen, declared entirely as data.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No number in this type is chosen by the platform.</strong> The numerator terms, the
/// denominator terms, the threshold, the comparison and the trailing window all arrive from a
/// methodology, which in turn must arrive from an authoritative source. The engine that evaluates
/// a rule contains no constant of its own.
/// </para>
/// <para>
/// A rule also names its own refusal behaviour rather than inheriting one, because a methodology
/// that tolerates a missing receivables figure and one that does not are different rulings.
/// </para>
/// </remarks>
public sealed record FinancialScreenRule
{
    private readonly List<ScreenTerm> _numerator;
    private readonly List<ScreenTerm> _denominator;

    private FinancialScreenRule(
        string ruleKey,
        CalculationVersion version,
        string statement,
        List<ScreenTerm> numerator,
        List<ScreenTerm> denominator,
        decimal threshold,
        ThresholdComparison comparison,
        int resultScale,
        bool required,
        ClauseReference? source,
        RuleInterpretationStatus interpretation,
        ShariahReviewRequiredReason reviewReason)
    {
        RuleKey = ruleKey;
        Version = version;
        Statement = statement;
        _numerator = numerator;
        _denominator = denominator;
        Threshold = threshold;
        Comparison = comparison;
        ResultScale = resultScale;
        Required = required;
        Source = source;
        Interpretation = interpretation;
        ReviewReason = reviewReason;
    }

    public string RuleKey { get; }

    public CalculationVersion Version { get; }

    /// <summary>What the rule screens for, in the methodology's own terms.</summary>
    public string Statement { get; }

    public IReadOnlyList<ScreenTerm> Numerator => _numerator;

    public IReadOnlyList<ScreenTerm> Denominator => _denominator;

    /// <summary>The methodology's threshold. Never a constant in code.</summary>
    public decimal Threshold { get; }

    public ThresholdComparison Comparison { get; }

    /// <summary>Decimal places the computed ratio is rounded to, half-to-even, before comparison.</summary>
    public int ResultScale { get; }

    /// <summary>
    /// Whether a refusal of this rule prevents automatic investability.
    /// </summary>
    /// <remarks>
    /// A required rule that cannot be evaluated is not a rule that passed. Methodologies may
    /// treat some screens as advisory, and the distinction has to come from the methodology
    /// rather than from how the aggregation happens to be written.
    /// </remarks>
    /// <summary>The clause this rule was transcribed from. Mandatory for a canonical methodology.</summary>
    public ClauseReference? Source { get; }

    /// <summary>Whether the rule may execute, or only be recorded.</summary>
    public RuleInterpretationStatus Interpretation { get; }

    /// <summary>Why it may not execute, when it may not.</summary>
    public ShariahReviewRequiredReason ReviewReason { get; }

    /// <summary>Whether the rule is executable as transcribed.</summary>
    public bool IsExecutable => Interpretation == RuleInterpretationStatus.MechanicallyTranscribed;

    public bool Required { get; }

    /// <summary>Every concept this rule needs, for an evidence-readiness census.</summary>
    public IReadOnlyList<ShariahFinancialConcept> RequiredConcepts => _numerator
        .Concat(_denominator)
        .Select(term => term.Concept)
        .Distinct()
        .OrderBy(concept => concept.ToString(), StringComparer.Ordinal)
        .ToList();

    public static FinancialScreenRule Create(
        string ruleKey,
        CalculationVersion version,
        string statement,
        IEnumerable<ScreenTerm> numerator,
        IEnumerable<ScreenTerm> denominator,
        decimal threshold,
        ThresholdComparison comparison,
        int resultScale,
        bool required = true,
        ClauseReference? source = null,
        RuleInterpretationStatus interpretation = RuleInterpretationStatus.MechanicallyTranscribed,
        ShariahReviewRequiredReason reviewReason = ShariahReviewRequiredReason.None)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(numerator);
        ArgumentNullException.ThrowIfNull(denominator);

        if (string.IsNullOrWhiteSpace(ruleKey))
        {
            throw new DomainValidationException(nameof(ruleKey), "A screen must have a stable key.");
        }

        if (string.IsNullOrWhiteSpace(statement))
        {
            throw new DomainValidationException(
                nameof(statement),
                "A screen must say what it tests. A ratio against a threshold, with no stated "
                + "meaning, cannot be checked against the ruling it claims to implement.");
        }

        if (!Enum.IsDefined(comparison) || comparison == ThresholdComparison.Unjudged)
        {
            throw new DomainValidationException(
                nameof(comparison),
                "A screen must state its comparison exactly. Whether a company sitting on the "
                + "threshold passes is a question methodologies answer differently.");
        }

        if (resultScale is < 0 or > 18)
        {
            throw new DomainValidationException(
                nameof(resultScale), "The result scale must be between 0 and 18 decimal places.");
        }

        var top = numerator.ToList();
        var bottom = denominator.ToList();

        if (top.Count == 0 || bottom.Count == 0)
        {
            throw new DomainValidationException(
                nameof(numerator),
                "A screen needs both a numerator and a denominator. A ratio missing either is not "
                + "a ratio, and defaulting one to a constant would put a threshold in the code.");
        }

        if (top.Concat(bottom).Any(term =>
            term.Concept == ShariahFinancialConcept.Unjudged
            || term.Aggregation == AggregationMethod.Unjudged
            || term.TrailingPeriods < 1))
        {
            throw new DomainValidationException(
                nameof(numerator), "Every term must name a concept, an aggregation and a window.");
        }

        Validate(interpretation, reviewReason, ruleKey);

        return new FinancialScreenRule(
            ruleKey.Trim(), version, statement.Trim(), top, bottom,
            threshold, comparison, resultScale, required, source, interpretation, reviewReason);
    }

    /// <summary>
    /// A rule that needs review must say why, and one that does not must not claim a reason.
    /// </summary>
    /// <remarks>
    /// Both halves matter. A review flag with no reason is a refusal nobody can act on, and a
    /// reason attached to an executable rule would make a reviewer look for a question that is
    /// not there.
    /// </remarks>
    internal static void Validate(
        RuleInterpretationStatus interpretation,
        ShariahReviewRequiredReason reviewReason,
        string ruleKey)
    {
        if (!Enum.IsDefined(interpretation) || interpretation == RuleInterpretationStatus.Unjudged)
        {
            throw new DomainValidationException(
                nameof(interpretation),
                $"'{ruleKey}' must say whether it may execute or only be recorded.");
        }

        if (interpretation == RuleInterpretationStatus.NeedsInterpretiveReview
            && reviewReason == ShariahReviewRequiredReason.None)
        {
            throw new DomainRuleViolationException(
                "ShariahRule.ReviewWithoutReason",
                $"'{ruleKey}' needs review and states no reason. A refusal nobody can act on is "
                + "a refusal that will eventually be waved through.");
        }

        if (interpretation == RuleInterpretationStatus.MechanicallyTranscribed
            && reviewReason != ShariahReviewRequiredReason.None)
        {
            throw new DomainRuleViolationException(
                "ShariahRule.ExecutableWithReviewReason",
                $"'{ruleKey}' claims to be executable and carries review reason {reviewReason}.");
        }
    }

    /// <summary>Whether a computed value satisfies this rule. Exact decimal comparison.</summary>
    public bool Satisfies(decimal value) => Comparison switch
    {
        ThresholdComparison.StrictlyBelow => value < Threshold,
        ThresholdComparison.AtOrBelow => value <= Threshold,
        ThresholdComparison.StrictlyAbove => value > Threshold,
        ThresholdComparison.AtOrAbove => value >= Threshold,
        _ => false,
    };

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"rule={RuleKey}",
            $"rule-version={Version}",
            $"rule-statement={Statement}",
            $"rule-threshold={FeatureNumericPolicy.Canonical(Threshold)}",
            $"rule-comparison={Comparison}",
            $"rule-scale={ResultScale.ToString(CultureInfo.InvariantCulture)}",
            $"rule-required={Required}",
            $"rule-interpretation={Interpretation}",
            $"rule-review-reason={ReviewReason}",
        };

        lines.AddRange(Source?.Canonical() ?? ["rule-source=none"]);
        lines.AddRange(_numerator.SelectMany(term => term.Canonical()).Select(line => $"num|{line}"));
        lines.AddRange(_denominator.SelectMany(term => term.Canonical()).Select(line => $"den|{line}"));

        return lines;
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{RuleKey} {Comparison} {Threshold:0.####}");
}

/// <summary>
/// One qualitative business-activity screen.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Evidence-driven, never name-driven and never sector-driven.</strong> A rule names the
/// activity category it excludes and, when the methodology tolerates incidental exposure, the
/// share above which it becomes disqualifying. What it never does is read a ticker, a company
/// name or a current sector label: the first two are not evidence of anything, and the third is
/// current-state descriptive data with no history, so projecting it backwards would date a ruling
/// to a classification assigned years later.
/// </para>
/// </remarks>
public sealed record BusinessActivityRule
{
    private BusinessActivityRule(
        string ruleKey,
        CalculationVersion version,
        string statement,
        string activityCategory,
        decimal? toleratedRevenueShare,
        ThresholdComparison comparison,
        bool required,
        ClauseReference? source,
        RuleInterpretationStatus interpretation,
        ShariahReviewRequiredReason reviewReason)
    {
        RuleKey = ruleKey;
        Version = version;
        Statement = statement;
        ActivityCategory = activityCategory;
        ToleratedRevenueShare = toleratedRevenueShare;
        Comparison = comparison;
        Required = required;
        Source = source;
        Interpretation = interpretation;
        ReviewReason = reviewReason;
    }

    public string RuleKey { get; }

    public CalculationVersion Version { get; }

    public string Statement { get; }

    /// <summary>The clause this rule was transcribed from. Mandatory for a canonical methodology.</summary>
    public ClauseReference? Source { get; }

    /// <summary>Whether the rule may execute, or only be recorded.</summary>
    public RuleInterpretationStatus Interpretation { get; }

    /// <summary>Why it may not execute, when it may not.</summary>
    public ShariahReviewRequiredReason ReviewReason { get; }

    /// <summary>Whether the rule is executable as transcribed.</summary>
    public bool IsExecutable => Interpretation == RuleInterpretationStatus.MechanicallyTranscribed;

    /// <summary>The activity the methodology names, in the methodology's own vocabulary.</summary>
    public string ActivityCategory { get; }

    /// <summary>
    /// The share of revenue from this activity the methodology tolerates, or null for an absolute
    /// prohibition.
    /// </summary>
    /// <remarks>
    /// Null and zero are different rulings: null means no exposure is acceptable at all, zero
    /// means a measured share of exactly zero is required and therefore the share must be
    /// measurable. A methodology that tolerates nothing does not need a revenue breakdown; one
    /// that tolerates a threshold does, and cannot be evaluated without it.
    /// </remarks>
    public decimal? ToleratedRevenueShare { get; }

    public ThresholdComparison Comparison { get; }

    public bool Required { get; }

    /// <summary>Whether evaluating this rule needs a quantified revenue breakdown.</summary>
    public bool RequiresQuantifiedShare => ToleratedRevenueShare is not null;

    public static BusinessActivityRule Create(
        string ruleKey,
        CalculationVersion version,
        string statement,
        string activityCategory,
        decimal? toleratedRevenueShare,
        ThresholdComparison comparison,
        bool required = true,
        ClauseReference? source = null,
        RuleInterpretationStatus interpretation = RuleInterpretationStatus.MechanicallyTranscribed,
        ShariahReviewRequiredReason reviewReason = ShariahReviewRequiredReason.None)
    {
        ArgumentNullException.ThrowIfNull(version);

        if (string.IsNullOrWhiteSpace(ruleKey))
        {
            throw new DomainValidationException(nameof(ruleKey), "An activity rule must have a stable key.");
        }

        if (string.IsNullOrWhiteSpace(activityCategory))
        {
            throw new DomainValidationException(
                nameof(activityCategory),
                "An activity rule must name the activity it concerns, in the methodology's own "
                + "vocabulary rather than in a sector taxonomy's.");
        }

        if (string.IsNullOrWhiteSpace(statement))
        {
            throw new DomainValidationException(nameof(statement), "An activity rule must say what it excludes.");
        }

        if (toleratedRevenueShare is not null && (!Enum.IsDefined(comparison) || comparison == ThresholdComparison.Unjudged))
        {
            throw new DomainValidationException(
                nameof(comparison),
                "A rule that tolerates a revenue share must say how the share is compared.");
        }

        if (toleratedRevenueShare is < 0m or > 1m)
        {
            throw new DomainValidationException(
                nameof(toleratedRevenueShare),
                "A tolerated revenue share is a fraction between 0 and 1.");
        }

        FinancialScreenRule.Validate(interpretation, reviewReason, ruleKey);

        return new BusinessActivityRule(
            ruleKey.Trim(), version, statement.Trim(), activityCategory.Trim(),
            toleratedRevenueShare, comparison, required, source, interpretation, reviewReason);
    }

    public IReadOnlyList<string> Canonical() =>
    [
        $"rule={RuleKey}",
        $"rule-version={Version}",
        $"rule-statement={Statement}",
        $"rule-activity={ActivityCategory}",
        $"rule-tolerated-share={(ToleratedRevenueShare is null ? "none" : FeatureNumericPolicy.Canonical(ToleratedRevenueShare.Value))}",
        $"rule-comparison={Comparison}",
        $"rule-required={Required}",
        $"rule-interpretation={Interpretation}",
        $"rule-review-reason={ReviewReason}",
        .. Source?.Canonical() ?? ["rule-source=none"],
    ];

    public override string ToString() => $"{RuleKey}: {ActivityCategory}";
}
