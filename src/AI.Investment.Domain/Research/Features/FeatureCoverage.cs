using System.Globalization;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// A proportion that cannot be written down without saying what it is a proportion of.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This type exists because of a specific, measured hazard.</strong> The platform holds
/// revenue evidence for 397 companies, of which 37 are members of the sealed 400-member universe.
/// "Revenue coverage is 397" and "revenue coverage is 37 of 400" and "revenue coverage is 100% of
/// eligible" are all true, and a report that states one of them as <em>the</em> coverage figure is
/// misleading whichever one it picks.
/// </para>
/// <para>
/// So a bare percentage is not representable. A <see cref="CoverageRatio"/> carries its numerator,
/// its denominator and the <em>name</em> of the denominator, and renders all three. Omitting the
/// denominator is not a discipline anyone has to remember; it is a thing the type will not do.
/// </para>
/// </remarks>
/// <param name="Numerator">How many.</param>
/// <param name="Denominator">Out of how many.</param>
/// <param name="DenominatorName">
/// What the denominator is, in words a reader can act on - <c>UniverseAtCutoff</c>,
/// <c>EligibleForFeature</c>. Never blank.
/// </param>
public sealed record CoverageRatio(int Numerator, int Denominator, string DenominatorName)
{
    public static CoverageRatio Of(int numerator, int denominator, string denominatorName)
    {
        if (string.IsNullOrWhiteSpace(denominatorName))
        {
            throw new DomainValidationException(
                nameof(denominatorName),
                "A coverage ratio must name its denominator. A percentage whose base is unstated is "
                + "the specific way a feature computed for 37 members gets presented as covering 400.");
        }

        if (numerator < 0 || denominator < 0)
        {
            throw new DomainValidationException(
                nameof(numerator),
                $"A coverage ratio counts subjects; {numerator}/{denominator} counts something else.");
        }

        if (numerator > denominator)
        {
            throw new DomainRuleViolationException(
                "CoverageRatio.NumeratorExceedsDenominator",
                $"{numerator} of {denominator} ({denominatorName}) is not a proportion. A numerator "
                + "larger than its base means the two are counting different populations.");
        }

        return new CoverageRatio(numerator, denominator, denominatorName.Trim());
    }

    /// <summary>
    /// The proportion, or null when the denominator is zero.
    /// </summary>
    /// <remarks>
    /// Null rather than zero. Nothing out of nothing is not nought per cent; it is a question with
    /// no subject, and a report that printed 0% would be asserting a coverage failure that did not
    /// happen.
    /// </remarks>
    public decimal? Percent => Denominator == 0
        ? null
        : 100m * Numerator / Denominator;

    /// <summary>Always renders the base, so the figure cannot be quoted without it.</summary>
    public override string ToString() => Percent is null
        ? string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator} {DenominatorName}")
        : string.Create(
            CultureInfo.InvariantCulture,
            $"{Numerator}/{Denominator} {DenominatorName} ({Percent:N1}%)");

    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture, $"{DenominatorName}|{Numerator}|{Denominator}");
}

/// <summary>
/// What one feature managed across one universe at one cutoff, with every base stated.
/// </summary>
/// <remarks>
/// <para>
/// The seven populations INT-1B §5 requires, kept separate because collapsing any two of them
/// hides something a researcher needs. <see cref="UniverseAtCutoff"/> is who was in scope;
/// <see cref="EligibleForFeature"/> is who had the evidence the definition requires;
/// <see cref="Computed"/> is who got a number. The gap between the first two is a data-coverage
/// problem and the gap between the second and third is a semantics problem, and they are fixed by
/// entirely different work.
/// </para>
/// <para>
/// <strong>Two coverage ratios are published, never one.</strong> <see cref="OfUniverse"/> and
/// <see cref="OfEligible"/> answer different questions and a report must show both - which is why
/// they are properties of this type rather than something a caller computes.
/// </para>
/// </remarks>
public sealed record FeatureCoverageReport
{
    private readonly Dictionary<FeatureStatus, int> _byStatus;

    private FeatureCoverageReport(
        string featureKey,
        string definitionDigest,
        int universeAtCutoff,
        int eligibleForFeature,
        Dictionary<FeatureStatus, int> byStatus)
    {
        FeatureKey = featureKey;
        DefinitionDigest = definitionDigest;
        UniverseAtCutoff = universeAtCutoff;
        EligibleForFeature = eligibleForFeature;
        _byStatus = byStatus;
    }

    public string FeatureKey { get; }

    public string DefinitionDigest { get; }

    /// <summary>A. Everyone the run was asked about.</summary>
    public int UniverseAtCutoff { get; }

    /// <summary>
    /// B. Those with at least one admitted observation of every family the definition requires.
    /// </summary>
    /// <remarks>
    /// Eligibility is about the presence of the required families, not about whether the arithmetic
    /// then worked. A subject with revenue for one year is eligible for a year-on-year change and
    /// refused for insufficient history, and reporting it as ineligible would hide the difference
    /// between "no evidence" and "not enough evidence".
    /// </remarks>
    public int EligibleForFeature { get; }

    /// <summary>C. Those that produced a value.</summary>
    public int Computed => Count(FeatureStatus.Computed);

    /// <summary>D. Everyone else. Every refusal, whatever its reason.</summary>
    public int Refused => _byStatus
        .Where(entry => entry.Key != FeatureStatus.Computed)
        .Sum(entry => entry.Value);

    /// <summary>E. Refused because a required family had nothing admitted.</summary>
    public int MissingRequiredEvidence => Count(FeatureStatus.MissingRequiredInput);

    /// <summary>F. Refused because there were fewer periods than the formula needs.</summary>
    public int InsufficientHistory => Count(FeatureStatus.InsufficientHistory);

    /// <summary>G. Refused because the definition itself excludes them.</summary>
    public int ExcludedByFeatureDefinition => Count(FeatureStatus.ExcludedByFeatureDefinition);

    /// <summary>Every status the run produced, including the zeros.</summary>
    public IReadOnlyDictionary<FeatureStatus, int> ByStatus => _byStatus;

    /// <summary>Computed as a proportion of everyone in scope. The honest headline.</summary>
    public CoverageRatio OfUniverse => CoverageRatio.Of(Computed, UniverseAtCutoff, "UniverseAtCutoff");

    /// <summary>Computed as a proportion of those that had the required evidence.</summary>
    public CoverageRatio OfEligible => CoverageRatio.Of(Computed, EligibleForFeature, "EligibleForFeature");

    /// <summary>Those with the required evidence, as a proportion of everyone in scope.</summary>
    public CoverageRatio EligibilityOfUniverse =>
        CoverageRatio.Of(EligibleForFeature, UniverseAtCutoff, "UniverseAtCutoff");

    public static FeatureCoverageReport From(
        FeatureDefinition definition,
        int universeAtCutoff,
        int eligibleForFeature,
        IEnumerable<FeatureResult> results)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(results);

        var byStatus = Enum.GetValues<FeatureStatus>().ToDictionary(status => status, _ => 0);
        var total = 0;

        foreach (var result in results)
        {
            byStatus[result.Status]++;
            total++;
        }

        if (total != universeAtCutoff)
        {
            throw new DomainRuleViolationException(
                "FeatureCoverageReport.SubjectsUnaccountedFor",
                $"'{definition.Key}' reports {total} results against a universe of {universeAtCutoff}. "
                + "Every subject in scope gets exactly one verdict; a report over a filtered subset is "
                + "the mechanism by which sparse coverage stops being visible.");
        }

        if (eligibleForFeature > universeAtCutoff)
        {
            throw new DomainRuleViolationException(
                "FeatureCoverageReport.EligibleExceedsUniverse",
                $"'{definition.Key}' reports {eligibleForFeature} eligible out of {universeAtCutoff} "
                + "in scope. Eligibility is a subset of scope.");
        }

        if (byStatus[FeatureStatus.Computed] > eligibleForFeature)
        {
            throw new DomainRuleViolationException(
                "FeatureCoverageReport.ComputedExceedsEligible",
                $"'{definition.Key}' computed {byStatus[FeatureStatus.Computed]} values for "
                + $"{eligibleForFeature} eligible subjects. A value produced for a subject that "
                + "lacked a required family was produced from something other than the evidence.");
        }

        if (byStatus[FeatureStatus.Unjudged] > 0)
        {
            throw new DomainRuleViolationException(
                "FeatureCoverageReport.UnjudgedSubject",
                $"'{definition.Key}' left {byStatus[FeatureStatus.Unjudged]} subjects unjudged. "
                + "Every subject gets a verdict, and 'nobody decided' is not one.");
        }

        return new FeatureCoverageReport(
            definition.Key.Value, definition.Digest(), universeAtCutoff, eligibleForFeature, byStatus);
    }

    /// <summary>
    /// The canonical lines this report contributes to a run's result digest.
    /// </summary>
    /// <remarks>
    /// Every status appears, including those at zero, so that adding a refusal category and
    /// forgetting to report it changes the digest rather than quietly shrinking a denominator.
    /// </remarks>
    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"feature={FeatureKey}",
            $"definition={DefinitionDigest}",
            $"universe={UniverseAtCutoff.ToString(CultureInfo.InvariantCulture)}",
            $"eligible={EligibleForFeature.ToString(CultureInfo.InvariantCulture)}",
            $"coverage={OfUniverse.Canonical()}",
            $"coverage={OfEligible.Canonical()}",
        };

        lines.AddRange(Enum.GetValues<FeatureStatus>()
            .OrderBy(status => status.ToString(), StringComparer.Ordinal)
            .Select(status => $"status={status}={_byStatus[status].ToString(CultureInfo.InvariantCulture)}"));

        return lines;
    }

    public override string ToString() =>
        $"{FeatureKey}: computed {OfUniverse}, {OfEligible}";

    private int Count(FeatureStatus status) => _byStatus[status];
}
