using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// What became of one feature for one subject at one cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Missing and refused are different, and neither is zero.</strong> A subject with no
/// revenue evidence has a missing feature; a subject whose revenue exists but was published after
/// the cutoff has a refused one; a subject whose revenue is zero has a computed feature whose value
/// is zero. Collapsing any two of those - which is what a nullable decimal does - destroys the
/// distinction that makes a coverage number honest.
/// </para>
/// <para>
/// So every case is named. The categories are not a superset of
/// <see cref="InsufficientDataReason"/> for the sake of it: the analytics framework's six reasons
/// describe a calculation that lacked figures, and research adds the reasons a figure was
/// <em>inadmissible</em> - out of universe, from a family with no availability proof, needing a
/// corporate action. Those are not gaps in the data; they are refusals by rule.
/// </para>
/// </remarks>
public enum FeatureStatus
{
    /// <summary>Not judged. Never produced by the engine; present so <c>default</c> names a case.</summary>
    Unjudged = 0,

    /// <summary>A value was produced.</summary>
    Computed = 1,

    /// <summary>A required input family had no admitted observation at all.</summary>
    MissingRequiredInput = 2,

    /// <summary>The family was present but there were fewer periods than the formula needs.</summary>
    InsufficientHistory = 3,

    /// <summary>
    /// An input's family cannot prove when it became public, so it may not answer a historical
    /// question. <c>sec-edgar company.*</c> is the measured example.
    /// </summary>
    HistoricalAvailabilityRefused = 4,

    /// <summary>The subject was not a universe member at the cutoff.</summary>
    OutsideUniverseAtCutoff = 5,

    /// <summary>
    /// Two knowable versions of one logical fact disagree and nothing in the evidence chooses.
    /// Refused rather than resolved.
    /// </summary>
    AmbiguousInput = 6,

    /// <summary>
    /// The feature's meaning depends on corporate-action coverage this build does not have.
    /// </summary>
    CorporateActionCoverageRequired = 7,

    /// <summary>
    /// The source's semantics do not support what the feature asks of them - a current-state
    /// snapshot asked for history, an instant asked for a duration.
    /// </summary>
    UnsupportedSourceSemantics = 8,

    /// <summary>An input was present but unusable - not a number, or not parseable.</summary>
    InvalidInput = 9,

    /// <summary>Inputs that must share a unit or a currency did not.</summary>
    UnitOrCurrencyMismatch = 10,

    /// <summary>The formula is undefined for these inputs. A zero denominator, most often.</summary>
    UndefinedResult = 11,

    /// <summary>
    /// Periods that must be comparable were not - a quarter against a year, or a gap that is not
    /// the one the feature compares across.
    /// </summary>
    PeriodIncompatible = 12,

    /// <summary>
    /// The definition itself excludes this subject, for a reason the definition states.
    /// </summary>
    ExcludedByFeatureDefinition = 13,
}

/// <summary>
/// One feature, one subject, one cutoff: the value or the reason there is none.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing incidental is bound.</strong> The result names the subject by its portable
/// business key, the evidence by the semantic identities INT-1A assigns, and the contract by its
/// digest. It does not carry a row id, a <see cref="Evidence.ClaimId"/> or an execution instant:
/// <see cref="Evidence.ClaimId"/> in particular is a fresh <c>Guid</c> on every construction, so a
/// result that bound one would have a different identity in every process that computed it.
/// </para>
/// <para>
/// <strong>The value is a <see cref="MetricValue"/>.</strong> Amount and unit travel together, so a
/// ratio cannot be read as a percentage and money cannot lose its currency between here and
/// whatever compares it later.
/// </para>
/// </remarks>
public sealed record FeatureResult
{
    public const int MaxDetailLength = 400;

    private readonly List<string> _evidence;

    private FeatureResult(
        string featureKey,
        string definitionDigest,
        string subjectKey,
        KnowledgeCutoff cutoff,
        FeatureStatus status,
        MetricValue? value,
        string detail,
        CalculationVersion algorithmVersion,
        List<string> evidence,
        DateTime? evidenceAvailableAtUtc)
    {
        FeatureKey = featureKey;
        DefinitionDigest = definitionDigest;
        SubjectKey = subjectKey;
        Cutoff = cutoff;
        Status = status;
        Value = value;
        Detail = detail;
        AlgorithmVersion = algorithmVersion;
        _evidence = evidence;
        EvidenceAvailableAtUtc = evidenceAvailableAtUtc;
    }

    public string FeatureKey { get; }

    /// <summary>The contract this result was produced under, by digest rather than by name.</summary>
    public string DefinitionDigest { get; }

    /// <summary>The subject's portable business identity. Never a surrogate.</summary>
    public string SubjectKey { get; }

    public KnowledgeCutoff Cutoff { get; }

    public FeatureStatus Status { get; }

    /// <summary>Present when, and only when, <see cref="Status"/> is <see cref="FeatureStatus.Computed"/>.</summary>
    public MetricValue? Value { get; }

    /// <summary>Why, in terms a researcher can act on. Never blank, including on success.</summary>
    public string Detail { get; }

    public CalculationVersion AlgorithmVersion { get; }

    /// <summary>The semantic identities of every datum this stood on, in canonical order.</summary>
    public IReadOnlyList<string> Evidence => _evidence;

    /// <summary>
    /// When the slowest input underneath this became public, which is when the feature became
    /// knowable. Null on a refusal, because there is nothing underneath it.
    /// </summary>
    public DateTime? EvidenceAvailableAtUtc { get; }

    public bool IsComputed => Status == FeatureStatus.Computed;

    public static FeatureResult Computed(
        FeatureDefinition definition,
        string subjectKey,
        KnowledgeCutoff cutoff,
        MetricValue value,
        string detail,
        IEnumerable<string> evidence,
        DateTime evidenceAvailableAtUtc)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(cutoff);
        ArgumentNullException.ThrowIfNull(evidence);

        if (value.Unit != definition.Unit)
        {
            throw new DomainRuleViolationException(
                "FeatureResult.UnitDisagreesWithDefinition",
                $"'{definition.Key}' declares {definition.Unit} and produced {value.Unit}. A result "
                + "whose unit differs from its contract is a different measurement wearing the same name.");
        }

        var identities = Canonicalise(evidence);

        if (identities.Count == 0)
        {
            throw new DomainRuleViolationException(
                "FeatureResult.EvidenceRequired",
                $"'{definition.Key}' computed a value for '{subjectKey}' without naming the evidence "
                + "it stood on. A number with no stated inputs cannot be reproduced or corrected.");
        }

        if (evidenceAvailableAtUtc > cutoff.AsOfUtc)
        {
            throw new DomainRuleViolationException(
                "FeatureResult.LookAhead",
                $"'{definition.Key}' for '{subjectKey}' rests on evidence published "
                + $"{evidenceAvailableAtUtc:O}, after the cutoff {cutoff}. That is the defect this "
                + "whole layer exists to make unrepresentable.");
        }

        return new FeatureResult(
            definition.Key.Value,
            definition.Digest(),
            RequireSubject(subjectKey),
            cutoff,
            FeatureStatus.Computed,
            value,
            RequireDetail(detail),
            definition.AlgorithmVersion,
            identities,
            evidenceAvailableAtUtc);
    }

    /// <summary>A stated refusal, which is as auditable as a result and never a null.</summary>
    public static FeatureResult Refused(
        FeatureDefinition definition,
        string subjectKey,
        KnowledgeCutoff cutoff,
        FeatureStatus status,
        string detail,
        IEnumerable<string>? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cutoff);

        if (status is FeatureStatus.Computed or FeatureStatus.Unjudged)
        {
            throw new DomainValidationException(
                nameof(status),
                $"'{status}' is not a refusal. A refusal must name which of the refusal categories "
                + "it is, because the category is what a coverage report counts.");
        }

        if (!Enum.IsDefined(status))
        {
            throw new DomainValidationException(nameof(status), $"'{status}' is not a defined status.");
        }

        return new FeatureResult(
            definition.Key.Value,
            definition.Digest(),
            RequireSubject(subjectKey),
            cutoff,
            status,
            null,
            RequireDetail(detail),
            definition.AlgorithmVersion,
            Canonicalise(evidence ?? []),
            null);
    }

    /// <summary>
    /// The canonical lines this result contributes to a run's result digest.
    /// </summary>
    /// <remarks>
    /// The value is written through <see cref="FeatureNumericPolicy.Canonical"/> so that the text
    /// is invariant-culture and scale-normalised: <c>1.10</c> and <c>1.1</c> are one number and must
    /// not be two digests.
    /// </remarks>
    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"feature={FeatureKey}",
            $"definition={DefinitionDigest}",
            $"subject={SubjectKey}",
            $"cutoff={Cutoff}",
            $"status={Status}",
            $"algorithm-version={AlgorithmVersion}",
            $"value={(Value is null ? "none" : FeatureNumericPolicy.Canonical(Value))}",
            $"available={EvidenceAvailableAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "none"}",
        };

        lines.AddRange(_evidence.Select(identity => $"evidence={identity}"));

        return lines;
    }

    public override string ToString() =>
        IsComputed ? $"{FeatureKey}[{SubjectKey}] = {Value}" : $"{FeatureKey}[{SubjectKey}]: {Status}";

    private static List<string> Canonicalise(IEnumerable<string> evidence) => evidence
        .Where(identity => !string.IsNullOrWhiteSpace(identity))
        .Distinct(StringComparer.Ordinal)
        .OrderBy(identity => identity, StringComparer.Ordinal)
        .ToList();

    private static string RequireSubject(string subjectKey)
    {
        if (string.IsNullOrWhiteSpace(subjectKey))
        {
            throw new DomainValidationException(
                nameof(subjectKey),
                "A feature result must say whose it is. An unattributed number cannot be joined to "
                + "anything, including a second run of the same feature.");
        }

        return subjectKey.Trim();
    }

    private static string RequireDetail(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            throw new DomainValidationException(
                nameof(detail),
                "A feature result must explain itself well enough for a reader to tell whether a gap "
                + "is in the data or in the formula.");
        }

        var trimmed = detail.Trim();

        return trimmed.Length <= MaxDetailLength ? trimmed : trimmed[..MaxDetailLength];
    }
}
