using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>What a signal primitive concluded about one subject.</summary>
public enum SignalVerdict
{
    /// <summary>Not evaluated. Never produced; present so <c>default</c> names a case.</summary>
    Unjudged = 0,

    /// <summary>The stated condition holds.</summary>
    Pass = 1,

    /// <summary>The stated condition does not hold.</summary>
    Fail = 2,

    /// <summary>
    /// The condition could not be evaluated, because a feature it reads was itself refused.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="Fail"/>, and the distinction is the whole point. "This subject's
    /// evidence is insufficient" and "we could not tell whether this subject's evidence is
    /// sufficient" lead to different decisions, and a boolean collapses them into the first.
    /// </remarks>
    Refused = 3,
}

/// <summary>
/// A deterministic statement about the quality of the evidence behind a subject.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A primitive is about the record, never about the investment.</strong> "This subject has
/// at least three years of revenue history" is a fact about what the platform can see.
/// "Revenue growth is positive, therefore buy" is an investment recommendation wearing a boolean,
/// and INT-1B produces none. The distinction is enforced structurally: a primitive may only read a
/// feature whose <see cref="FeatureDefinition.Ordinality"/> is about evidence, so a threshold
/// cannot be placed on revenue growth or a margin at all.
/// </para>
/// <para>
/// <strong>The threshold is part of the definition and is bound into the digest.</strong> A
/// primitive whose cut-off moved without its version moving would answer a different question
/// under the same name, and old research results would silently stop meaning what they said.
/// </para>
/// </remarks>
public sealed record SignalPrimitiveDefinition
{
    private SignalPrimitiveDefinition(
        string key,
        CalculationVersion version,
        string statement,
        MetricId feature,
        SignalComparison comparison,
        decimal threshold)
    {
        Key = key;
        Version = version;
        Statement = statement;
        Feature = feature;
        Comparison = comparison;
        Threshold = threshold;
    }

    public string Key { get; }

    public CalculationVersion Version { get; }

    /// <summary>What passing means, in words. Never a recommendation.</summary>
    public string Statement { get; }

    /// <summary>The single feature this primitive reads.</summary>
    public MetricId Feature { get; }

    public SignalComparison Comparison { get; }

    public decimal Threshold { get; }

    /// <summary>
    /// Builds a primitive, refusing any feature whose ordering is not about the evidence.
    /// </summary>
    /// <remarks>
    /// The load-bearing check. <see cref="FeatureOrdinality.NoSemanticOrdering"/> is exactly the
    /// set of features whose ordering this stage has declined to give meaning to - revenue growth,
    /// margins, levels - and a threshold on one of them would be the meaning, smuggled in from
    /// somewhere nobody reviewed.
    /// </remarks>
    public static SignalPrimitiveDefinition Create(
        string key,
        CalculationVersion version,
        string statement,
        FeatureDefinition feature,
        SignalComparison comparison,
        decimal threshold)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(feature);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DomainValidationException(nameof(key), "A signal primitive must have a stable key.");
        }

        if (string.IsNullOrWhiteSpace(statement))
        {
            throw new DomainValidationException(
                nameof(statement),
                "A signal primitive must state what passing means. A boolean nobody can read is "
                + "where an unreviewed judgement hides.");
        }

        if (!Enum.IsDefined(comparison) || comparison == SignalComparison.Unjudged)
        {
            throw new DomainValidationException(nameof(comparison), $"'{comparison}' is not a comparison.");
        }

        if (feature.Ordinality is FeatureOrdinality.NoSemanticOrdering or FeatureOrdinality.Unjudged)
        {
            throw new DomainRuleViolationException(
                "SignalPrimitive.ThresholdOnFeatureWithoutOrdering",
                $"'{key}' places a threshold on '{feature.Key}', whose ordinality is "
                + $"{feature.Ordinality}. A cut-off on a feature this stage has declined to order is "
                + "an investment judgement stated as configuration, and INT-1B produces none.");
        }

        return new SignalPrimitiveDefinition(
            key.Trim(), version, statement.Trim(), feature.Key, comparison, threshold);
    }

    public IReadOnlyList<string> Canonical() =>
    [
        $"signal={Key}",
        $"version={Version}",
        $"statement={Statement}",
        $"feature={Feature.Value}",
        $"comparison={Comparison}",
        $"threshold={FeatureNumericPolicy.Canonical(Threshold)}",
    ];

    public string Digest() => ResearchDigest.Of("int1b-signal-primitive@1", Canonical());

    public override string ToString() => $"{Key} {Version}";
}

/// <summary>How a feature's value is compared with a primitive's threshold.</summary>
public enum SignalComparison
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Passes when the value is at least the threshold.</summary>
    AtLeast = 1,

    /// <summary>Passes when the value is at most the threshold.</summary>
    AtMost = 2,
}

/// <summary>One primitive's verdict on one subject, and why.</summary>
public sealed record SignalPrimitiveResult(
    string SignalKey,
    string SignalDigest,
    string SubjectKey,
    SignalVerdict Verdict,
    string Detail)
{
    public IReadOnlyList<string> Canonical() =>
    [
        $"signal={SignalKey}",
        $"definition={SignalDigest}",
        $"subject={SubjectKey}",
        $"verdict={Verdict}",
    ];
}

/// <summary>
/// Evaluates signal primitives over a completed feature run.
/// </summary>
/// <remarks>
/// Reads <see cref="FeatureResult"/>s and nothing else. It cannot reach the evidence, so it cannot
/// disagree with the feature layer about what was knowable, and it cannot recompute a feature under
/// a different rule.
/// </remarks>
public static class SignalPrimitiveEvaluator
{
    public static IReadOnlyList<SignalPrimitiveResult> Evaluate(
        SignalPrimitiveDefinition definition,
        FeatureRun run)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(run);

        var outcome = run.Outcomes
            .FirstOrDefault(candidate => string.Equals(
                candidate.Definition.Key.Value, definition.Feature.Value, StringComparison.Ordinal));

        if (outcome is null)
        {
            throw new DomainRuleViolationException(
                "SignalPrimitive.FeatureNotInRun",
                $"'{definition.Key}' reads '{definition.Feature}', which this run did not compute. "
                + "Evaluating it against an absent feature would make every subject look refused for "
                + "a reason that is about the caller rather than about the evidence.");
        }

        var digest = definition.Digest();

        return outcome.Results
            .Select(result => Judge(definition, digest, result))
            .OrderBy(result => result.SubjectKey, StringComparer.Ordinal)
            .ToList();
    }

    private static SignalPrimitiveResult Judge(
        SignalPrimitiveDefinition definition,
        string digest,
        FeatureResult result)
    {
        if (!result.IsComputed || result.Value is null)
        {
            return new SignalPrimitiveResult(
                definition.Key,
                digest,
                result.SubjectKey,
                SignalVerdict.Refused,
                $"'{definition.Feature}' was {result.Status} for this subject, so the condition "
                + "could not be evaluated. That is not the same as failing it.");
        }

        var amount = result.Value.Amount;

        var passes = definition.Comparison == SignalComparison.AtLeast
            ? amount >= definition.Threshold
            : amount <= definition.Threshold;

        return new SignalPrimitiveResult(
            definition.Key,
            digest,
            result.SubjectKey,
            passes ? SignalVerdict.Pass : SignalVerdict.Fail,
            string.Create(
                CultureInfo.InvariantCulture,
                $"'{definition.Feature}' = {FeatureNumericPolicy.Canonical(amount)}, "
                + $"{definition.Comparison} {FeatureNumericPolicy.Canonical(definition.Threshold)}."));
    }
}

/// <summary>
/// The primitives this build ships. All four are statements about evidence.
/// </summary>
/// <remarks>
/// The thresholds are deliberately plain and deliberately few. Each one is a research-quality
/// question a later ranking layer would have to ask before it could rank anything honestly: is
/// there a statement to read, is there enough history to compare across, is the picture recent,
/// is there more than one source behind it.
/// </remarks>
public static class ResearchSignalPrimitives
{
    private static readonly CalculationVersion Version1 = CalculationVersion.Create(1, 0);

    /// <summary>At least four annual line items, which is enough for a margin and a ratio.</summary>
    public static SignalPrimitiveDefinition EvidenceCoverageSufficient { get; } =
        SignalPrimitiveDefinition.Create(
            "evidence-coverage-sufficient",
            Version1,
            "The subject has admitted evidence for at least four distinct annual financial line "
            + "items, which is the minimum from which any margin or ratio in this catalogue can be "
            + "formed. A statement about the record, not about the company.",
            FinancialAttributeCountFeature.Contract,
            SignalComparison.AtLeast,
            4m);

    /// <summary>Three annual periods: enough for two year-on-year comparisons.</summary>
    public static SignalPrimitiveDefinition FinancialHistorySufficient { get; } =
        SignalPrimitiveDefinition.Create(
            "financial-history-sufficient",
            Version1,
            "The subject has at least three distinct annual revenue periods knowable at the cutoff, "
            + "which is the minimum from which more than one year-on-year change can be formed.",
            FinancialPeriodCountFeature.Contract,
            SignalComparison.AtLeast,
            3m);

    /// <summary>
    /// Financial evidence published within roughly fifteen months of the cutoff.
    /// </summary>
    /// <remarks>
    /// Fifteen months rather than twelve because an annual filing arrives some months after the
    /// year it describes, so a subject that has filed on time can still be more than a year past
    /// its last publication at an arbitrary cutoff.
    /// </remarks>
    public static SignalPrimitiveDefinition DataFreshnessAcceptable { get; } =
        SignalPrimitiveDefinition.Create(
            "data-freshness-acceptable",
            Version1,
            "The subject's most recent admitted financial evidence was published no more than 456 "
            + "days - about fifteen months - before the cutoff.",
            LatestFinancialAgeFeature.Contract,
            SignalComparison.AtMost,
            456m);

    /// <summary>More than one evidence family behind the subject.</summary>
    public static SignalPrimitiveDefinition InputQualityPass { get; } =
        SignalPrimitiveDefinition.Create(
            "input-quality-pass",
            Version1,
            "The subject's admitted evidence comes from at least two distinct source and "
            + "attribute-family pairs, so no conclusion about it rests on a single family.",
            EvidenceFamilyCountFeature.Contract,
            SignalComparison.AtLeast,
            2m);

    public static IReadOnlyList<SignalPrimitiveDefinition> All { get; } =
    [
        DataFreshnessAcceptable,
        EvidenceCoverageSufficient,
        FinancialHistorySufficient,
        InputQualityPass,
    ];
}
