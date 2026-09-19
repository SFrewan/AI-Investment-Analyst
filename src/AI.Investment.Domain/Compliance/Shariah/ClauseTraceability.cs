using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Why a rule cannot be executed and needs a human ruling before anything rests on it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Review is for unresolved interpretation and unresolved evidence, never for
/// overriding an exclusion.</strong> A clause that plainly excludes a company is not a case for
/// review; it is a case for exclusion. What belongs here is the standard saying something a
/// machine cannot mechanically resolve - a phrase with two defensible readings, a concept the
/// accounting data cannot express, a translation that could not be checked.
/// </para>
/// <para>
/// Every one of these produces <see cref="ShariahEligibility.DisputedNeedsReview"/>, which in
/// turn produces <see cref="ShariahAutoInvestable.No"/>. Review never unlocks execution on its
/// own.
/// </para>
/// </remarks>
public enum ShariahReviewRequiredReason
{
    /// <summary>No review is required. The zero value, and the only benign one.</summary>
    None = 0,

    /// <summary>The standard's own words admit more than one defensible reading.</summary>
    MethodologyTextAmbiguous = 1,

    /// <summary>The official language versions could not be shown to agree.</summary>
    TranslationDiscrepancy = 2,

    /// <summary>Whether the company's activity falls in the named category is contested.</summary>
    BusinessActivityClassificationDisputed = 3,

    /// <summary>The standard tolerates a share but does not say how to quantify it here.</summary>
    MixedActivityQuantificationUnclear = 4,

    /// <summary>No accounting concept the platform holds clearly expresses what the clause means.</summary>
    AccountingConceptMappingUnclear = 5,

    /// <summary>The instrument's structure is not settled by the standard as read.</summary>
    InstrumentStructureUnclear = 6,

    /// <summary>A stated reason none of the above describes.</summary>
    OtherExplicitReason = 7,
}

/// <summary>Whether a transcribed rule may be executed, or only recorded.</summary>
public enum RuleInterpretationStatus
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// The clause was transcribed mechanically and every element the arithmetic needs is
    /// specified by the source. The rule may execute.
    /// </summary>
    MechanicallyTranscribed = 1,

    /// <summary>
    /// The clause is recorded faithfully and something it needs is not mechanically resolvable
    /// from the standard. The rule may not execute and routes to review.
    /// </summary>
    NeedsInterpretiveReview = 2,
}

/// <summary>
/// Where in an authoritative standard a rule came from.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No executable religious rule without one.</strong> A threshold with no clause behind
/// it cannot be checked against what was actually ruled, and checking is the only thing that
/// distinguishes an implementation from an invention. The reference binds the source document's
/// content digest as well as its clause number, so a rule cannot survive its source being
/// revised.
/// </para>
/// <para>
/// The transcription is deliberately a <em>concise statement of the operative requirement</em>
/// rather than the clause text. The standard is copyrighted, and a faithful summary of one
/// requirement is what traceability needs - a reader checks it against the clause, which the
/// reference tells them how to find.
/// </para>
/// </remarks>
/// <param name="StandardNumber">The standard, as its issuer numbers it - for example "21".</param>
/// <param name="Clause">The clause path, as the standard numbers it - for example "3/4/2".</param>
/// <param name="SourceContentDigest">SHA-256 of the exact document bytes the clause was read from.</param>
/// <param name="Language">The language of the document read.</param>
/// <param name="Transcription">A concise statement of the operative requirement, in plain words.</param>
public sealed record ClauseReference(
    string StandardNumber,
    string Clause,
    string SourceContentDigest,
    string Language,
    string Transcription)
{
    public const int MaxTranscriptionLength = 600;

    public static ClauseReference Create(
        string standardNumber,
        string clause,
        string sourceContentDigest,
        string language,
        string transcription)
    {
        if (string.IsNullOrWhiteSpace(standardNumber) || string.IsNullOrWhiteSpace(clause))
        {
            throw new DomainValidationException(
                nameof(clause),
                "A clause reference must name the standard and the clause. A rule that cannot be "
                + "traced to a clause cannot be checked against what was ruled.");
        }

        var digest = (sourceContentDigest ?? string.Empty).Trim().ToLowerInvariant();

        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
        {
            throw new DomainValidationException(
                nameof(sourceContentDigest),
                "A clause reference must bind the exact document bytes it was read from. Without "
                + "the digest the citation points at a document that may since have been revised.");
        }

        if (string.IsNullOrWhiteSpace(transcription))
        {
            throw new DomainValidationException(
                nameof(transcription),
                "A clause reference must state the operative requirement in plain words, so a "
                + "reviewer can compare the implementation with the clause without reading code.");
        }

        if (string.IsNullOrWhiteSpace(language))
        {
            throw new DomainValidationException(
                nameof(language),
                "A clause reference must say which language version it was read from. Two official "
                + "languages of one standard are two documents until somebody has compared them.");
        }

        var trimmed = transcription.Trim();

        return new ClauseReference(
            standardNumber.Trim(),
            clause.Trim(),
            digest,
            language.Trim(),
            trimmed.Length <= MaxTranscriptionLength ? trimmed : trimmed[..MaxTranscriptionLength]);
    }

    public IReadOnlyList<string> Canonical() =>
    [
        $"clause-standard={StandardNumber}",
        $"clause={Clause}",
        $"clause-source={SourceContentDigest}",
        $"clause-language={Language}",
        $"clause-transcription={Transcription}",
    ];

    public override string ToString() => $"SS({StandardNumber}) {Clause} [{Language}]";
}
