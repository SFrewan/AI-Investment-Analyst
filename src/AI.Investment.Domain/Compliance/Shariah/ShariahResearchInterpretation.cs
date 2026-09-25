using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// The only kind of authority a research interpretation may carry.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is a separate enum from <see cref="ShariahAuthorityType"/> on purpose, and the
/// separation is the safety property.</strong> There is no value here that the execution path will
/// accept and no value there that means "the owner decided to proceed", so an owner-adopted
/// research interpretation cannot be passed to anything that authorises execution - not because a
/// check rejects it, but because it does not typecheck. A shared enum with a forbidden member
/// would rely on every future call site remembering to filter.
/// </para>
/// <para>
/// <see cref="ShariahAuthorityType.UserPreferenceOnly"/> remains refused for review decisions, and
/// SHAR-REVIEW-1H's rules are untouched. This type does not weaken them; it sits beside them and
/// governs a strictly smaller set of activities.
/// </para>
/// </remarks>
public enum ShariahResearchAuthorityType
{
    /// <summary>Not stated. The zero value, and refusing.</summary>
    Unstated = 0,

    /// <summary>
    /// The project owner adopted a reading in order to continue research. Not a fatwa, not a
    /// scholar's decision, not an AAOIFI interpretation, and not an authorisation to trade.
    /// </summary>
    OwnerAdoptedResearchInterpretation = 1,
}

/// <summary>
/// A reading of an open interpretive question that the project owner adopted so that research
/// could continue, explicitly and permanently marked as not a religious ruling.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What this is.</strong> REVIEW-7 and REVIEW-8 are unanswered by any qualified authority,
/// and SHAR-REVIEW-1 established that no further data work can answer them. The owner elected to
/// proceed with research on stated readings - R7-C and R8-C, both the conditional ones - so that
/// the rest of the pipeline can be built and measured. That is a legitimate research decision and
/// an illegitimate basis for deploying capital, and this type exists to keep those apart.
/// </para>
/// <para>
/// <strong>What it can never become.</strong> <see cref="ExecutionAuthorized"/>,
/// <see cref="PaperTradingAuthorized"/> and <see cref="LiveTradingAuthorized"/> are not fields a
/// caller supplies. They are properties that return false, always, with no setter and no
/// constructor parameter, so there is no arrangement of inputs that produces a research
/// interpretation which authorises a trade.
/// </para>
/// </remarks>
public sealed class OwnerResearchInterpretation
{
    /// <summary>The disclaimer that travels with the interpretation and is bound into its digest.</summary>
    public const string Disclaimer =
        "This profile is an owner-adopted research interpretation used only to construct and "
        + "evaluate a provisional Shariah research universe. It is not an official AAOIFI "
        + "interpretation, fatwa, qualified scholar decision, or authorization for capital "
        + "deployment.";

    private OwnerResearchInterpretation(
        string baseMethodologyKey,
        string baseMethodologyDigest,
        string review7QuestionDigest,
        string review7Selection,
        string review8QuestionDigest,
        string review8Selection,
        int interpretationVersion)
    {
        BaseMethodologyKey = baseMethodologyKey;
        BaseMethodologyDigest = baseMethodologyDigest;
        Review7QuestionDigest = review7QuestionDigest;
        Review7Selection = review7Selection;
        Review8QuestionDigest = review8QuestionDigest;
        Review8Selection = review8Selection;
        InterpretationVersion = interpretationVersion;
    }

    public string BaseMethodologyKey { get; }

    public string BaseMethodologyDigest { get; }

    public string Review7QuestionDigest { get; }

    /// <summary>The reading adopted for REVIEW-7.</summary>
    public string Review7Selection { get; }

    public string Review8QuestionDigest { get; }

    /// <summary>The reading adopted for REVIEW-8.</summary>
    public string Review8Selection { get; }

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

    /// <summary>Always false. A qualified external review has not happened.</summary>
    public static bool ExternalScholarReviewCompleted => false;

    /// <summary>The activities this interpretation may support, and no others.</summary>
    public static IReadOnlyList<string> PermittedActivities { get; } = new[]
    {
        "research-screening",
        "historical-universe-construction",
        "backtesting",
        "feature-and-ranking-validation",
    };

    /// <summary>The activities it may never support, named so their refusal is testable.</summary>
    public static IReadOnlyList<string> ForbiddenActivities { get; } = new[]
    {
        "paper-trading",
        "live-trading",
        "capital-deployment",
        "broker-order-creation",
        "automatic-execution",
        "universal-permissibility-claim",
    };

    public static OwnerResearchInterpretation Create(
        string baseMethodologyKey,
        string baseMethodologyDigest,
        string review7QuestionDigest,
        string review7Selection,
        string review8QuestionDigest,
        string review8Selection,
        int interpretationVersion)
    {
        if (interpretationVersion < 1)
        {
            throw new DomainValidationException(nameof(interpretationVersion), "must be 1 or greater.");
        }

        var seven = ShariahInterpretationQuestion.Text(review7Selection, nameof(review7Selection));
        var eight = ShariahInterpretationQuestion.Text(review8Selection, nameof(review8Selection));

        // The selection must be one of the readings the sealed question actually offered. A
        // research interpretation that answered a question nobody asked would be unreviewable
        // later, which defeats the point of recording it at all.
        Require(seven, "R7-", nameof(review7Selection));
        Require(eight, "R8-", nameof(review8Selection));

        return new OwnerResearchInterpretation(
            ShariahInterpretationQuestion.Text(baseMethodologyKey, nameof(baseMethodologyKey)),
            ShariahInterpretationQuestion.Digest64(baseMethodologyDigest, nameof(baseMethodologyDigest)),
            ShariahInterpretationQuestion.Digest64(review7QuestionDigest, nameof(review7QuestionDigest)),
            seven,
            ShariahInterpretationQuestion.Digest64(review8QuestionDigest, nameof(review8QuestionDigest)),
            eight,
            interpretationVersion);
    }

    /// <summary>
    /// The identity of the adopted reading.
    /// </summary>
    /// <remarks>
    /// Binds the base methodology, both question digests, both selections, the research-only scope,
    /// the execution prohibition and the version. Excludes the machine, the path, the run instant
    /// and any database identifier, so the same adoption recorded anywhere produces one digest.
    /// </remarks>
    public string Digest() => SemanticDigest.Of("shar-review-1r-owner-research@1", Canonical());

    private List<string> Canonical() => new()
    {
        $"methodologyKey={BaseMethodologyKey}",
        $"methodologyDigest={BaseMethodologyDigest}",
        $"review7Question={Review7QuestionDigest}",
        $"review7Selection={Review7Selection}",
        $"review8Question={Review8QuestionDigest}",
        $"review8Selection={Review8Selection}",
        $"authority={AuthorityType}",
        "scope=research-only",
        $"executionAuthorized={ExecutionAuthorized.ToString(CultureInfo.InvariantCulture)}",
        $"paperTradingAuthorized={PaperTradingAuthorized.ToString(CultureInfo.InvariantCulture)}",
        $"liveTradingAuthorized={LiveTradingAuthorized.ToString(CultureInfo.InvariantCulture)}",
        $"externalScholarReviewCompleted={ExternalScholarReviewCompleted.ToString(CultureInfo.InvariantCulture)}",
        $"version={InterpretationVersion.ToString(CultureInfo.InvariantCulture)}",
        $"disclaimer={Disclaimer}",
    };

    private static void Require(string selection, string prefix, string parameter)
    {
        if (!selection.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "ShariahResearch.SelectionNotForThisQuestion",
                $"'{selection}' is not a reading of the question {parameter} answers. A research "
                + "interpretation must select one of the readings that question actually offered.");
        }
    }

    public override string ToString() =>
        $"owner research interpretation {Review7Selection}/{Review8Selection} (research only)";
}

/// <summary>
/// The research policy: the sealed methodology read through an owner-adopted interpretation.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Deliberately not called an effective policy.</strong> SHAR-REVIEW-1's
/// <see cref="ShariahInterpretationProfile.EffectivePolicyDigest"/> is the execution identity and
/// still returns null, because REVIEW-7 and REVIEW-8 have no qualified answer. This type produces
/// a different identity under a different name for a different purpose, and the two can never be
/// mistaken for one another in a log, a report or a call site.
/// </para>
/// <para>
/// <see cref="ExecutionPolicyReady"/> is a property that returns false unconditionally. There is
/// no qualified decision here by construction, so there is nothing for it to depend on.
/// </para>
/// </remarks>
public sealed class ShariahResearchPolicyProfile
{
    private ShariahResearchPolicyProfile(OwnerResearchInterpretation interpretation)
        => Interpretation = interpretation;

    public OwnerResearchInterpretation Interpretation { get; }

    public string BaseMethodologyDigest => Interpretation.BaseMethodologyDigest;

    /// <summary>Whether research screening may proceed on this profile.</summary>
    public static bool ResearchPolicyReady => true;

    /// <summary>
    /// Always false. An owner-adopted reading is not a qualified interpretation, and no arrangement
    /// of this type produces one.
    /// </summary>
    public static bool ExecutionPolicyReady => false;

    /// <summary>Always true while no qualified decision has been sealed.</summary>
    public static bool ExternalScholarReviewRequiredForExecution => true;

    public static ShariahResearchPolicyProfile Create(OwnerResearchInterpretation interpretation)
    {
        ArgumentNullException.ThrowIfNull(interpretation);

        return new ShariahResearchPolicyProfile(interpretation);
    }

    /// <summary>The research policy identity. Never an execution identity.</summary>
    public string ResearchPolicyDigest() => SemanticDigest.Of(
        "shar-review-1r-research-policy@1",
        new List<string>
        {
            $"base={BaseMethodologyDigest}",
            $"interpretation={Interpretation.Digest()}",
            "scope=research-only",
            "executionPolicyReady=False",
        });

    /// <summary>
    /// Whether a named activity is permitted under this profile.
    /// </summary>
    /// <remarks>
    /// Anything not explicitly permitted is refused, so an activity nobody thought about when this
    /// was written is refused rather than allowed by omission.
    /// </remarks>
    public static bool Permits(string activity) =>
        OwnerResearchInterpretation.PermittedActivities.Contains(activity, StringComparer.Ordinal);

    public override string ToString() =>
        $"research policy {ResearchPolicyDigest()[..12]} (execution not ready)";
}
