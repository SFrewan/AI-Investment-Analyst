using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// What a Shariah screen concluded, or why it concluded nothing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Ten values, and the distinctions between them are the point.</strong> "We have no
/// evidence about this company's business", "two sources disagree", "scholars disagree", "no
/// methodology is sealed" and "this company is excluded" are five different states of the world
/// that call for five different responses. Collapsing them into a boolean - or worse, into
/// "not eligible" - loses the difference between a company that was screened and failed and one
/// that was never screenable.
/// </para>
/// <para>
/// <strong>The default is <see cref="NotEvaluated"/> and it is the zero value.</strong> A struct
/// that was never populated, a field that was never set, a row that was never written: all of
/// them read as "not evaluated", which is refused everywhere. No default in this subsystem can
/// mean eligible.
/// </para>
/// </remarks>
public enum ShariahEligibility
{
    /// <summary>
    /// Nothing has been assessed. The zero value, deliberately, so an unset field fails closed.
    /// </summary>
    NotEvaluated = 0,

    /// <summary>Every required rule was evaluated, evidenced and passed.</summary>
    Eligible = 1,

    /// <summary>A business-activity rule excluded the company.</summary>
    ExcludedBusinessActivity = 2,

    /// <summary>A quantitative financial screen excluded the company.</summary>
    ExcludedFinancialScreen = 3,

    /// <summary>The instrument's own structure excludes it, whatever the issuer's status.</summary>
    ExcludedInstrumentStructure = 4,

    /// <summary>Not enough evidence about what the company does.</summary>
    InsufficientBusinessEvidence = 5,

    /// <summary>Not enough financial evidence to compute a required screen.</summary>
    InsufficientFinancialEvidence = 6,

    /// <summary>
    /// No methodology is available, or none is in force at the cutoff. Not a finding about the
    /// company at all.
    /// </summary>
    MethodologyUnavailable = 7,

    /// <summary>The evidence contradicts itself and nothing in it chooses.</summary>
    AmbiguousEvidence = 8,

    /// <summary>
    /// The methodology or its authorities disagree about this case. A human ruling is needed.
    /// </summary>
    DisputedNeedsReview = 9,
}

/// <summary>
/// Whether capital may be deployed automatically. Stricter than research eligibility, always.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These are two different questions and the system must never answer the harder one by
/// answering the easier one.</strong> A company may have enough evidence to be discussed, charted
/// and ranked in research while falling well short of the certainty required to buy it with real
/// money on nobody's explicit authority. Research tolerates "probably"; automatic execution does
/// not.
/// </para>
/// <para>
/// The rule is absolute: anything other than <see cref="ShariahEligibility.Eligible"/> - missing
/// evidence, ambiguity, dispute, an unsealed methodology - produces
/// <see cref="ShariahAutoInvestable.No"/>. There is no permissive mode, no override, and no
/// autonomy level that changes it.
/// </para>
/// </remarks>
public enum ShariahAutoInvestable
{
    /// <summary>Not determined. The zero value, and refused wherever it appears.</summary>
    Unjudged = 0,

    /// <summary>Automatic deployment is not permitted. The answer for every non-eligible state.</summary>
    No = 1,

    /// <summary>
    /// Every required rule was evaluated, evidenced, unambiguous, undisputed and passed, under a
    /// canonical methodology in force at the cutoff.
    /// </summary>
    Yes = 2,
}

/// <summary>
/// The execution posture. Only one is permitted, and the permissive one is not nameable as safe.
/// </summary>
public enum ShariahStrictMode
{
    /// <summary>Not stated. Refused.</summary>
    Unjudged = 0,

    /// <summary>
    /// Only <see cref="ShariahEligibility.Eligible"/> may proceed to the remaining gates.
    /// Everything else is refused for automatic execution. The only mode this build permits.
    /// </summary>
    FailClosed = 1,

    /// <summary>
    /// Treat unresolved cases as permitted. Never permitted, and present only so that its absence
    /// is a visible decision rather than an omission somebody could fill in later.
    /// </summary>
    PermitUnresolved = 2,
}

/// <summary>One quantitative screen's outcome for one company at one cutoff.</summary>
/// <remarks>
/// A refusal carries no numbers. Reporting a zero numerator or a zero denominator for a screen
/// that could not be computed would put a figure in front of a reader that no evidence supports,
/// and a ratio of zero passes most thresholds.
/// </remarks>
public sealed record FinancialScreenResult
{
    private FinancialScreenResult(
        string ruleKey,
        string ruleVersion,
        string subjectKey,
        DateTime cutoffUtc,
        ShariahEligibility outcome,
        decimal? numerator,
        decimal? denominator,
        decimal? value,
        decimal threshold,
        ThresholdComparison comparison,
        IReadOnlyList<string> evidence,
        string detail)
    {
        RuleKey = ruleKey;
        RuleVersion = ruleVersion;
        SubjectKey = subjectKey;
        CutoffUtc = cutoffUtc;
        Outcome = outcome;
        Numerator = numerator;
        Denominator = denominator;
        Value = value;
        Threshold = threshold;
        Comparison = comparison;
        Evidence = evidence;
        Detail = detail;
    }

    public string RuleKey { get; }

    public string RuleVersion { get; }

    public string SubjectKey { get; }

    public DateTime CutoffUtc { get; }

    public ShariahEligibility Outcome { get; }

    public decimal? Numerator { get; }

    public decimal? Denominator { get; }

    /// <summary>The computed ratio, rounded to the rule's declared scale. Null when refused.</summary>
    public decimal? Value { get; }

    public decimal Threshold { get; }

    public ThresholdComparison Comparison { get; }

    /// <summary>Semantic evidence identities. Never a row id.</summary>
    public IReadOnlyList<string> Evidence { get; }

    public string Detail { get; }

    public bool Passed => Outcome == ShariahEligibility.Eligible;

    public bool Refused => Outcome
        is ShariahEligibility.InsufficientFinancialEvidence
        or ShariahEligibility.AmbiguousEvidence
        or ShariahEligibility.MethodologyUnavailable
        or ShariahEligibility.DisputedNeedsReview;

    internal static FinancialScreenResult Refuse(
        FinancialScreenRule rule,
        string subjectKey,
        DateTime cutoffUtc,
        ShariahEligibility outcome,
        string detail,
        IReadOnlyList<string>? evidence = null) =>
        new(rule.RuleKey, rule.Version.ToString(), subjectKey, cutoffUtc, outcome,
            null, null, null, rule.Threshold, rule.Comparison, evidence ?? [], detail);

    internal static FinancialScreenResult Evaluated(
        FinancialScreenRule rule,
        string subjectKey,
        DateTime cutoffUtc,
        decimal numerator,
        decimal denominator,
        decimal value,
        IReadOnlyList<string> evidence,
        string detail) =>
        new(rule.RuleKey, rule.Version.ToString(), subjectKey, cutoffUtc,
            rule.Satisfies(value) ? ShariahEligibility.Eligible : ShariahEligibility.ExcludedFinancialScreen,
            numerator, denominator, value, rule.Threshold, rule.Comparison, evidence, detail);

    public IReadOnlyList<string> Canonical() =>
    [
        $"rule={RuleKey}",
        $"rule-version={RuleVersion}",
        $"subject={SubjectKey}",
        $"cutoff={CutoffUtc.ToString("O", CultureInfo.InvariantCulture)}",
        $"outcome={Outcome}",
        $"numerator={(Numerator is null ? "none" : FeatureNumericPolicy.Canonical(Numerator.Value))}",
        $"denominator={(Denominator is null ? "none" : FeatureNumericPolicy.Canonical(Denominator.Value))}",
        $"value={(Value is null ? "none" : FeatureNumericPolicy.Canonical(Value.Value))}",
        $"threshold={FeatureNumericPolicy.Canonical(Threshold)}",
        $"comparison={Comparison}",
        .. Evidence.Select(identity => $"evidence={identity}"),
    ];

    /// <summary>The semantic identity of this screen result.</summary>
    public string Digest() => SemanticDigest.Of("shar1a-financial-result@1", Canonical());

    public override string ToString() => Value is null
        ? $"{RuleKey}[{SubjectKey}]: {Outcome}"
        : string.Create(CultureInfo.InvariantCulture, $"{RuleKey}[{SubjectKey}]: {Value:0.####} {Outcome}");
}

/// <summary>One business-activity screen's outcome for one company at one cutoff.</summary>
public sealed record BusinessActivityResult
{
    private BusinessActivityResult(
        string ruleKey,
        string ruleVersion,
        string subjectKey,
        DateTime cutoffUtc,
        ShariahEligibility outcome,
        IReadOnlyList<string> detectedCategories,
        decimal? measuredShare,
        IReadOnlyList<string> evidence,
        string detail)
    {
        RuleKey = ruleKey;
        RuleVersion = ruleVersion;
        SubjectKey = subjectKey;
        CutoffUtc = cutoffUtc;
        Outcome = outcome;
        DetectedCategories = detectedCategories;
        MeasuredShare = measuredShare;
        Evidence = evidence;
        Detail = detail;
    }

    public string RuleKey { get; }

    public string RuleVersion { get; }

    public string SubjectKey { get; }

    public DateTime CutoffUtc { get; }

    public ShariahEligibility Outcome { get; }

    /// <summary>The activity categories the evidence established, in the methodology's vocabulary.</summary>
    public IReadOnlyList<string> DetectedCategories { get; }

    /// <summary>The quantified share of revenue from the named activity, when required and measurable.</summary>
    public decimal? MeasuredShare { get; }

    public IReadOnlyList<string> Evidence { get; }

    public string Detail { get; }

    public bool Passed => Outcome == ShariahEligibility.Eligible;

    internal static BusinessActivityResult Create(
        BusinessActivityRule rule,
        string subjectKey,
        DateTime cutoffUtc,
        ShariahEligibility outcome,
        IReadOnlyList<string> detectedCategories,
        decimal? measuredShare,
        IReadOnlyList<string> evidence,
        string detail) =>
        new(rule.RuleKey, rule.Version.ToString(), subjectKey, cutoffUtc, outcome,
            detectedCategories, measuredShare, evidence, detail);

    public IReadOnlyList<string> Canonical() =>
    [
        $"rule={RuleKey}",
        $"rule-version={RuleVersion}",
        $"subject={SubjectKey}",
        $"cutoff={CutoffUtc.ToString("O", CultureInfo.InvariantCulture)}",
        $"outcome={Outcome}",
        $"share={(MeasuredShare is null ? "none" : FeatureNumericPolicy.Canonical(MeasuredShare.Value))}",
        .. DetectedCategories.OrderBy(category => category, StringComparer.Ordinal).Select(category => $"category={category}"),
        .. Evidence.Select(identity => $"evidence={identity}"),
    ];

    public string Digest() => SemanticDigest.Of("shar1a-activity-result@1", Canonical());

    public override string ToString() => $"{RuleKey}[{SubjectKey}]: {Outcome}";
}

/// <summary>
/// One company's whole Shariah standing at one cutoff, under one methodology.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Aggregation is deliberately pessimistic and the order of precedence is fixed.</strong>
/// An explicit exclusion settles the matter. Failing that, an unresolved required rule - missing
/// evidence, contradiction, dispute - prevents automatic investability even when every other rule
/// passed, because passing rules cannot outvote a question nobody answered. Only when every
/// required rule was evaluated and passed is the company eligible.
/// </para>
/// <para>
/// <strong>An assessment under a non-canonical methodology is never a religious finding.</strong>
/// It carries <see cref="ShariahEligibility.MethodologyUnavailable"/> regardless of what the
/// synthetic rules computed, so a fixture's arithmetic can be tested without ever producing
/// something a reader could mistake for a ruling.
/// </para>
/// </remarks>
public sealed record CompanyShariahAssessment
{
    private CompanyShariahAssessment(
        string subjectKey,
        DateTime cutoffUtc,
        string methodologyDigest,
        bool methodologyCanonical,
        ShariahEligibility eligibility,
        ShariahAutoInvestable autoInvestable,
        IReadOnlyList<BusinessActivityResult> activity,
        IReadOnlyList<FinancialScreenResult> financial,
        bool purificationMayBeRequired,
        string detail)
    {
        SubjectKey = subjectKey;
        CutoffUtc = cutoffUtc;
        MethodologyDigest = methodologyDigest;
        MethodologyCanonical = methodologyCanonical;
        Eligibility = eligibility;
        AutoInvestable = autoInvestable;
        ActivityResults = activity;
        FinancialResults = financial;
        PurificationMayBeRequired = purificationMayBeRequired;
        Detail = detail;
    }

    public string SubjectKey { get; }

    public DateTime CutoffUtc { get; }

    public string MethodologyDigest { get; }

    /// <summary>
    /// Whether the methodology behind this assessment is bound to an authoritative source.
    /// </summary>
    /// <remarks>
    /// Carried on the assessment itself, not looked up, so a result cannot be separated from the
    /// question of whether it means anything religiously.
    /// </remarks>
    public bool MethodologyCanonical { get; }

    public ShariahEligibility Eligibility { get; }

    public ShariahAutoInvestable AutoInvestable { get; }

    public IReadOnlyList<BusinessActivityResult> ActivityResults { get; }

    public IReadOnlyList<FinancialScreenResult> FinancialResults { get; }

    /// <summary>
    /// Whether the methodology's purification policy may apply. No amount is computed.
    /// </summary>
    public bool PurificationMayBeRequired { get; }

    public string Detail { get; }

    /// <summary>
    /// Combines the screens into one standing, pessimistically and in a fixed order.
    /// </summary>
    public static CompanyShariahAssessment Aggregate(
        ShariahMethodologyDefinition methodology,
        string subjectKey,
        DateTime cutoffUtc,
        IReadOnlyList<BusinessActivityResult> activity,
        IReadOnlyList<FinancialScreenResult> financial)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(financial);

        if (string.IsNullOrWhiteSpace(subjectKey))
        {
            throw new DomainValidationException(nameof(subjectKey), "An assessment must name its subject.");
        }

        var digest = methodology.Digest();
        var canonical = methodology.IsCanonical;

        var orderedActivity = activity.OrderBy(result => result.RuleKey, StringComparer.Ordinal).ToList();
        var orderedFinancial = financial.OrderBy(result => result.RuleKey, StringComparer.Ordinal).ToList();

        CompanyShariahAssessment Result(ShariahEligibility eligibility, string detail) =>
            new(subjectKey, cutoffUtc, digest, canonical, eligibility,
                eligibility == ShariahEligibility.Eligible && canonical
                    ? ShariahAutoInvestable.Yes
                    : ShariahAutoInvestable.No,
                orderedActivity, orderedFinancial,
                methodology.Purification.Required, detail);

        // A non-canonical methodology can compute, and what it computes is never a ruling. Checked
        // first so no synthetic fixture can produce an eligible-looking assessment.
        if (!canonical)
        {
            return Result(
                ShariahEligibility.MethodologyUnavailable,
                $"'{methodology.Key}' is not bound to an authoritative source ({methodology.Provenance}), "
                + "so nothing computed under it is a religious determination. The screens may have "
                + "been evaluated; their results are a mechanism check.");
        }

        if (!methodology.AppliesOn(DateOnly.FromDateTime(cutoffUtc)))
        {
            return Result(
                ShariahEligibility.MethodologyUnavailable,
                $"'{methodology.Key}' is in force from {methodology.EffectiveFrom:yyyy-MM-dd} and was "
                + $"not in force at {cutoffUtc:yyyy-MM-dd}. A ruling cannot be applied before it was made.");
        }

        var requiredActivity = methodology.ActivityRules.Where(rule => rule.Required)
            .Select(rule => rule.RuleKey).ToHashSet(StringComparer.Ordinal);

        var requiredFinancial = methodology.FinancialRules.Where(rule => rule.Required)
            .Select(rule => rule.RuleKey).ToHashSet(StringComparer.Ordinal);

        // 1. An explicit exclusion settles it, whatever else is unresolved.
        var excluded = orderedActivity
            .Where(result => result.Outcome == ShariahEligibility.ExcludedBusinessActivity)
            .Select(result => (Key: result.RuleKey, Outcome: ShariahEligibility.ExcludedBusinessActivity))
            .Concat(orderedFinancial
                .Where(result => result.Outcome == ShariahEligibility.ExcludedFinancialScreen)
                .Select(result => (Key: result.RuleKey, Outcome: ShariahEligibility.ExcludedFinancialScreen)))
            .ToList();

        if (excluded.Count > 0)
        {
            return Result(
                excluded[0].Outcome,
                $"Excluded by {string.Join(", ", excluded.Select(entry => entry.Key))}.");
        }

        // 2. Any required rule that is missing, contradicted or disputed prevents a verdict.
        //    Passing rules do not outvote an unanswered one.
        var unresolved = new List<(string Key, ShariahEligibility Outcome)>();

        foreach (var ruleKey in requiredActivity)
        {
            var result = orderedActivity.FirstOrDefault(entry => entry.RuleKey == ruleKey);

            if (result is null)
            {
                unresolved.Add((ruleKey, ShariahEligibility.InsufficientBusinessEvidence));
            }
            else if (!result.Passed)
            {
                unresolved.Add((ruleKey, result.Outcome));
            }
        }

        foreach (var ruleKey in requiredFinancial)
        {
            var result = orderedFinancial.FirstOrDefault(entry => entry.RuleKey == ruleKey);

            if (result is null)
            {
                unresolved.Add((ruleKey, ShariahEligibility.InsufficientFinancialEvidence));
            }
            else if (!result.Passed)
            {
                unresolved.Add((ruleKey, result.Outcome));
            }
        }

        if (unresolved.Count > 0)
        {
            // Reported in a fixed severity order so the reason does not depend on rule ordering.
            var worst = unresolved
                .OrderBy(entry => Severity(entry.Outcome))
                .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                .First();

            return Result(
                worst.Outcome,
                $"{unresolved.Count} required rule(s) unresolved; reported as {worst.Outcome} "
                + $"from '{worst.Key}'. A rule nobody could evaluate is not a rule that passed.");
        }

        if (requiredActivity.Count == 0 && requiredFinancial.Count == 0)
        {
            return Result(
                ShariahEligibility.MethodologyUnavailable,
                $"'{methodology.Key}' declares no required rule, so there is nothing for an "
                + "eligibility finding to rest on.");
        }

        return Result(
            ShariahEligibility.Eligible,
            $"All {requiredActivity.Count + requiredFinancial.Count} required rule(s) evaluated, "
            + "evidenced and passed.");
    }

    /// <summary>The order an unresolved reason is reported in when several apply.</summary>
    internal static int Severity(ShariahEligibility eligibility) => eligibility switch
    {
        ShariahEligibility.MethodologyUnavailable => 1,
        ShariahEligibility.DisputedNeedsReview => 2,
        ShariahEligibility.AmbiguousEvidence => 3,
        ShariahEligibility.InsufficientBusinessEvidence => 4,
        ShariahEligibility.InsufficientFinancialEvidence => 5,
        ShariahEligibility.NotEvaluated => 6,
        _ => 7,
    };

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"subject={SubjectKey}",
            $"cutoff={CutoffUtc.ToString("O", CultureInfo.InvariantCulture)}",
            $"methodology={MethodologyDigest}",
            $"canonical={MethodologyCanonical}",
            $"eligibility={Eligibility}",
            $"auto-investable={AutoInvestable}",
            $"purification-may-apply={PurificationMayBeRequired}",
        };

        lines.AddRange(ActivityResults.SelectMany(result => result.Canonical()).Select(line => $"activity|{line}"));
        lines.AddRange(FinancialResults.SelectMany(result => result.Canonical()).Select(line => $"financial|{line}"));

        return lines;
    }

    public string Digest() => SemanticDigest.Of("shar1a-company-assessment@1", Canonical());

    public override string ToString() =>
        $"{SubjectKey} @ {CutoffUtc:yyyy-MM-dd}: {Eligibility}, auto-investable {AutoInvestable}";
}
