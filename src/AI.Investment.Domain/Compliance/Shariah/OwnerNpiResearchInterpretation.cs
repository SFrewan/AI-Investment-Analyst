using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// The owner-adopted research reading of clause 3/4/4's open questions (NPI Q1 to Q7), sealed in
/// SHAR-REVIEW-NPI-R.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What this is.</strong> The project owner chose one option per question from the
/// SHAR-REVIEW-NPI-R option matrix, after the load-bearing Arabic clauses were verified by a human,
/// so that clause 3/4/4 can be measured in offline research. It is bound to that verification,
/// to the successor question and option matrices, and to the base methodology.
/// </para>
/// <para>
/// <strong>What it can never become.</strong> Like <see cref="OwnerResearchInterpretation"/>, its
/// authorisation properties are static and false, with no setter and no constructor parameter. It
/// carries <see cref="ShariahResearchAuthorityType"/>, which shares no value with the review
/// authority vocabulary, and the execution gate cannot reference it. It is not a fatwa, not a
/// scholar's decision and not an AAOIFI interpretation.
/// </para>
/// </remarks>
public sealed class OwnerNpiResearchInterpretation
{
    /// <summary>The disclaimer that travels with the interpretation and is bound into its digest.</summary>
    public const string Disclaimer =
        "This profile is an owner-adopted research interpretation of AAOIFI SS21 clause 3/4/4, used "
        + "only for offline historical research. It is not an official AAOIFI interpretation, fatwa, "
        + "qualified scholar decision, Shari'ah board ruling, or authorization for paper trading, live "
        + "trading or capital deployment.";

    /// <summary>The denominator limitation required whenever a denominator mapping is selected.</summary>
    public const string DenominatorLimitation =
        "This is an owner research accounting operationalization of the normative Arabic term, not an "
        + "official AAOIFI accounting definition.";

    /// <summary>The seven questions, each of which must carry exactly one selection.</summary>
    public static IReadOnlyList<string> QuestionIds { get; } = ["Q1", "Q2", "Q3", "Q4", "Q5", "Q6", "Q7"];

    private OwnerNpiResearchInterpretation(
        string baseMethodologyKey,
        string baseMethodologyDigest,
        string arabicHumanVerificationDigest,
        string sourceManifestDigest,
        string clauseAlignmentDigest,
        string questionMatrixDigest,
        string optionMatrixDigest,
        IReadOnlyDictionary<string, string> selections,
        int interpretationVersion)
    {
        BaseMethodologyKey = baseMethodologyKey;
        BaseMethodologyDigest = baseMethodologyDigest;
        ArabicHumanVerificationDigest = arabicHumanVerificationDigest;
        SourceManifestDigest = sourceManifestDigest;
        ClauseAlignmentDigest = clauseAlignmentDigest;
        QuestionMatrixDigest = questionMatrixDigest;
        OptionMatrixDigest = optionMatrixDigest;
        Selections = selections;
        InterpretationVersion = interpretationVersion;
    }

    public string BaseMethodologyKey { get; }

    public string BaseMethodologyDigest { get; }

    /// <summary>The human verification of the Arabic text the interpretation rests on.</summary>
    public string ArabicHumanVerificationDigest { get; }

    public string SourceManifestDigest { get; }

    public string ClauseAlignmentDigest { get; }

    public string QuestionMatrixDigest { get; }

    public string OptionMatrixDigest { get; }

    /// <summary>One option per question, keyed Q1 to Q7.</summary>
    public IReadOnlyDictionary<string, string> Selections { get; }

    public int InterpretationVersion { get; }

    /// <summary>Always <see cref="ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation"/>.</summary>
    public static ShariahResearchAuthorityType AuthorityType =>
        ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation;

    /// <summary>Always false. Not a parameter, and there is no setter.</summary>
    public static bool ExecutionAuthorized => false;

    /// <summary>Always false. Not a parameter, and there is no setter.</summary>
    public static bool PaperTradingAuthorized => false;

    /// <summary>Always false. Not a parameter, and there is no setter.</summary>
    public static bool LiveTradingAuthorized => false;

    /// <summary>Always false. Clause 3/4/4 has no execution policy; only a qualified authority could give it one.</summary>
    public static bool Rule344ExecutionPolicyReady => false;

    /// <summary>Always true. Execution needs a qualified external review this interpretation is not.</summary>
    public static bool ExternalQualifiedReviewRequiredForExecution => true;

    /// <summary>The activities this interpretation may support, and no others.</summary>
    public static IReadOnlyList<string> PermittedActivities { get; } =
        ["evidence-classification-for-research", "historical-screening", "backtesting", "scenario-analysis"];

    /// <summary>The activities it may never support, named so their refusal is testable.</summary>
    public static IReadOnlyList<string> ForbiddenActivities { get; } =
    [
        "shariah-execution-approval",
        "paper-trading",
        "live-trading",
        "capital-deployment",
        "broker-order-creation",
        "aaoifi-certification-claim",
        "scholar-approval-claim",
        "universal-halal-haram-classification",
    ];

    /// <summary>
    /// Creates the interpretation. Every question needs exactly one selection naming that
    /// question's own option; nothing is defaulted.
    /// </summary>
    public static OwnerNpiResearchInterpretation Create(
        string baseMethodologyKey,
        string baseMethodologyDigest,
        string arabicHumanVerificationDigest,
        string sourceManifestDigest,
        string clauseAlignmentDigest,
        string questionMatrixDigest,
        string optionMatrixDigest,
        IReadOnlyDictionary<string, string?> selections,
        int interpretationVersion)
    {
        ArgumentNullException.ThrowIfNull(selections);

        if (interpretationVersion < 1)
        {
            throw new DomainValidationException(nameof(interpretationVersion), "must be 1 or greater.");
        }

        if (selections.Keys.Any(k => !QuestionIds.Contains(k, StringComparer.Ordinal)))
        {
            throw new DomainValidationException(nameof(selections), "only Q1 to Q7 may be selected.");
        }

        var chosen = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var question in QuestionIds)
        {
            if (!selections.TryGetValue(question, out var option) || string.IsNullOrWhiteSpace(option))
            {
                throw new DomainRuleViolationException(
                    "OwnerNpiResearch.SelectionMissing",
                    $"{question} has no selection. A research interpretation selects every question "
                    + "explicitly; there is no default and no first-option fallback.");
            }

            if (!option.StartsWith(question + "-", StringComparison.Ordinal))
            {
                throw new DomainRuleViolationException(
                    "OwnerNpiResearch.SelectionNotForThisQuestion",
                    $"'{option}' is not an option of {question}.");
            }

            chosen[question] = option;
        }

        return new OwnerNpiResearchInterpretation(
            ShariahInterpretationQuestion.Text(baseMethodologyKey, nameof(baseMethodologyKey)),
            ShariahInterpretationQuestion.Digest64(baseMethodologyDigest, nameof(baseMethodologyDigest)),
            ShariahInterpretationQuestion.Digest64(arabicHumanVerificationDigest, nameof(arabicHumanVerificationDigest)),
            ShariahInterpretationQuestion.Digest64(sourceManifestDigest, nameof(sourceManifestDigest)),
            ShariahInterpretationQuestion.Digest64(clauseAlignmentDigest, nameof(clauseAlignmentDigest)),
            ShariahInterpretationQuestion.Digest64(questionMatrixDigest, nameof(questionMatrixDigest)),
            ShariahInterpretationQuestion.Digest64(optionMatrixDigest, nameof(optionMatrixDigest)),
            chosen,
            interpretationVersion);
    }

    /// <summary>
    /// The OwnerNpiResearchInterpretationDigest.
    /// </summary>
    /// <remarks>
    /// Binds the methodology, the verified Arabic, the source review, the seven selections, the
    /// research-only authority and the execution prohibition. Excludes the machine, the path and any
    /// timestamp, so the same adoption recorded anywhere produces one digest.
    /// </remarks>
    public string Digest() => SemanticDigest.Of("shar-review-npi-r-owner-npi-research@1", Canonical());

    private List<string> Canonical()
    {
        var lines = new List<string>
        {
            $"methodologyKey={BaseMethodologyKey}",
            $"methodologyDigest={BaseMethodologyDigest}",
            $"arabicHumanVerification={ArabicHumanVerificationDigest}",
            $"sourceManifest={SourceManifestDigest}",
            $"clauseAlignment={ClauseAlignmentDigest}",
            $"questionMatrix={QuestionMatrixDigest}",
            $"optionMatrix={OptionMatrixDigest}",
            $"authority={AuthorityType}",
            "scope=offline-research-only",
            $"executionAuthorized={ExecutionAuthorized.ToString(CultureInfo.InvariantCulture)}",
            $"paperTradingAuthorized={PaperTradingAuthorized.ToString(CultureInfo.InvariantCulture)}",
            $"liveTradingAuthorized={LiveTradingAuthorized.ToString(CultureInfo.InvariantCulture)}",
            $"rule344ExecutionPolicyReady={Rule344ExecutionPolicyReady.ToString(CultureInfo.InvariantCulture)}",
            $"externalQualifiedReviewRequiredForExecution={ExternalQualifiedReviewRequiredForExecution.ToString(CultureInfo.InvariantCulture)}",
            $"version={InterpretationVersion.ToString(CultureInfo.InvariantCulture)}",
            $"disclaimer={Disclaimer}",
            $"denominatorLimitation={DenominatorLimitation}",
        };

        lines.AddRange(Selections.Select(s => $"selection.{s.Key}={s.Value}"));

        return lines;
    }

    public override string ToString() =>
        "owner NPI research interpretation " + string.Join("/", Selections.Values) + " (offline research only)";
}
