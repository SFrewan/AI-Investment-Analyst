using System.Globalization;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// How broadly corroborated the evidence behind a ranked subject is.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because a rank and a confidence answer different questions, and one number
/// cannot carry both.</strong> Every company in this installation's sealed universe is backed by
/// exactly one admissible evidence family - SEC CompanyFacts - because the company profile family
/// cannot prove when it became public and price closes describe a different kind of subject. So
/// <c>input-quality-pass</c>, whose threshold is two families, fails for every single member.
/// </para>
/// <para>
/// <strong>That is a true result and it is not a reason to refuse to rank.</strong> The primitive
/// is a statement about corroboration breadth, and INT-1B's own record of it says so: it lists the
/// primitive among the questions "a later ranking layer would have to ask", and its finding M3
/// describes the consequence as a <em>confidence or corroboration rule</em> that cannot yet be
/// satisfied - not as a prohibition. The primitive's semantics are therefore left exactly as they
/// were, its threshold is untouched, and its false result is carried here as information rather
/// than resolved by weakening it.
/// </para>
/// <para>
/// <strong>Confidence never changes the score.</strong> Multiplying a 0.82 by some confidence
/// factor to report 0.49 would produce a number that is neither the score nor the confidence, and
/// would rank a well-measured company below a worse one for a reason invisible in the output. The
/// two travel side by side instead: a reader sees the position and sees what it rests on.
/// </para>
/// </remarks>
public enum EvidenceConfidence
{
    /// <summary>Not judged. Never produced; present so <c>default</c> names a case.</summary>
    Unjudged = 0,

    /// <summary>
    /// At least two distinct admissible source-and-attribute families stand behind the subject, so
    /// no component rests on a single family. Equivalent to <c>input-quality-pass</c> passing.
    /// </summary>
    CorroboratedMultiFamily = 1,

    /// <summary>
    /// Exactly one admissible family stands behind the subject. The evidence is authoritative and
    /// hash-verified; it is simply not corroborated by a second source. Equivalent to
    /// <c>input-quality-pass</c> failing, and never to be reported as corroborated.
    /// </summary>
    SingleAuthoritativeFamily = 2,

    /// <summary>No admissible family at all stands behind the subject.</summary>
    InsufficientAuthoritativeEvidence = 3,

    /// <summary>
    /// A required input rested on two knowable versions of one fact that disagree. Distinct from
    /// every count of families: the question is not how many sources there are but whether they
    /// agree.
    /// </summary>
    Ambiguous = 4,

    /// <summary>
    /// The confidence question itself could not be answered, because the feature it reads was
    /// refused. Not the same as low confidence.
    /// </summary>
    Refused = 5,
}

/// <summary>One subject's evidence confidence, and the family count it was read from.</summary>
public sealed record EvidenceConfidenceResult(
    string SubjectKey,
    EvidenceConfidence Confidence,
    int? AdmissibleFamilies,
    string Detail)
{
    /// <summary>
    /// What <c>input-quality-pass</c> says about this subject, restated without re-deciding it.
    /// </summary>
    /// <remarks>
    /// Derived from the same feature and the same threshold the primitive uses, so the two cannot
    /// come to disagree. Carried on the output because a reader who sees only a confidence tier
    /// would not know the repository's corroboration primitive had failed.
    /// </remarks>
    public bool CorroborationPrimitivePasses => Confidence == EvidenceConfidence.CorroboratedMultiFamily;

    public IReadOnlyList<string> Canonical() =>
    [
        $"subject={SubjectKey}",
        $"confidence={Confidence}",
        $"families={AdmissibleFamilies?.ToString(CultureInfo.InvariantCulture) ?? "refused"}",
    ];
}

/// <summary>
/// Classifies evidence confidence from the family-count feature, without touching the score.
/// </summary>
public static class EvidenceConfidenceRules
{
    /// <summary>
    /// The corroboration threshold, taken from the shipped primitive rather than restated.
    /// </summary>
    /// <remarks>
    /// Read off <see cref="ResearchSignalPrimitives.InputQualityPass"/> so that a change to the
    /// primitive moves this classification with it. A constant copied here would let the two drift
    /// apart, and the drift would surface as a subject reported corroborated whose corroboration
    /// primitive had failed.
    /// </remarks>
    public static decimal CorroborationThreshold => ResearchSignalPrimitives.InputQualityPass.Threshold;

    /// <summary>The feature the classification reads.</summary>
    public static FeatureDefinition Feature => EvidenceFamilyCountFeature.Contract;

    /// <summary>
    /// Classifies one subject.
    /// </summary>
    /// <param name="subjectKey">The portable business key.</param>
    /// <param name="familyCount">The subject's <c>research.evidence.family-count</c> result.</param>
    /// <param name="anyRequiredInputAmbiguous">
    /// Whether a feature the score requires was refused as <see cref="FeatureStatus.AmbiguousInput"/>.
    /// Ambiguity outranks the family count: two disagreeing versions of one fact is a different
    /// problem from having only one source, and collapsing them would hide it.
    /// </param>
    public static EvidenceConfidenceResult Classify(
        string subjectKey,
        FeatureResult? familyCount,
        bool anyRequiredInputAmbiguous)
    {
        if (anyRequiredInputAmbiguous)
        {
            return new EvidenceConfidenceResult(
                subjectKey,
                EvidenceConfidence.Ambiguous,
                null,
                "A required input rested on two knowable versions of one fact that disagree, so the "
                + "evidence behind this subject is contradictory rather than merely narrow.");
        }

        if (familyCount is null || !familyCount.IsComputed || familyCount.Value is null)
        {
            return new EvidenceConfidenceResult(
                subjectKey,
                EvidenceConfidence.Refused,
                null,
                $"'{Feature.Key}' was "
                + $"{(familyCount is null ? "not evaluated" : familyCount.Status.ToString())} for this "
                + "subject, so how broadly its evidence is corroborated could not be established. "
                + "That is not the same as establishing that it is narrow.");
        }

        var families = (int)decimal.Truncate(familyCount.Value.Amount);

        if (families <= 0)
        {
            return new EvidenceConfidenceResult(
                subjectKey,
                EvidenceConfidence.InsufficientAuthoritativeEvidence,
                families,
                "No admissible evidence family stands behind this subject.");
        }

        // Two conditions, not one. The threshold is the authority so that the primitive and this
        // classification cannot drift apart - but "multi-family" must also be literally true, so a
        // future primitive whose threshold fell below two could not make a single-family subject
        // report as corroborated. It would report as what it is instead.
        if (families >= 2 && familyCount.Value.Amount >= CorroborationThreshold)
        {
            return new EvidenceConfidenceResult(
                subjectKey,
                EvidenceConfidence.CorroboratedMultiFamily,
                families,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{families} admissible evidence families, at or above the corroboration "
                    + $"threshold of {CorroborationThreshold:0.##}."));
        }

        return new EvidenceConfidenceResult(
            subjectKey,
            EvidenceConfidence.SingleAuthoritativeFamily,
            families,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{families} admissible evidence family, below the corroboration threshold of "
                + $"{CorroborationThreshold:0.##}. The evidence is authoritative and verified; it is "
                + $"not corroborated by a second family, and must never be reported as though it were."));
    }
}
