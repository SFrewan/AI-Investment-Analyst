namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Why a member is or is not screenable for business activity under the owner-adopted research
/// interpretation.
/// </summary>
/// <remarks>
/// <see cref="NotReady"/> is the zero value. A member nobody evaluated is not ready, and a
/// deserialiser producing a default never produces readiness.
/// </remarks>
public enum ResearchBusinessActivityOutcome
{
    /// <summary>Not evaluated, or evaluated and refused. The zero value.</summary>
    NotReady = 0,

    /// <summary>
    /// The instrument states a named line of business, so the constitutional evidence carries the
    /// objects information on its own.
    /// </summary>
    ReadyFromConstitutionalPurpose = 1,

    /// <summary>
    /// The instrument states only a general grant of capacity, and point-in-time operational
    /// business-activity evidence is held for the same company and knowledge cutoff.
    /// </summary>
    ReadyFromGenericPurposeWithOperationalEvidence = 2,

    /// <summary>
    /// The instrument states only a general grant of capacity and no operational evidence is held
    /// at this cutoff. Under R8-C this is precisely the case that must not pass.
    /// </summary>
    GenericPurposeWithoutOperationalEvidence = 3,

    /// <summary>No admissible constitutive instrument is held for this member.</summary>
    NoAdmissibleConstitutiveInstrument = 4,

    /// <summary>An admissible instrument is held and states no objects clause.</summary>
    NoObjectsClause = 5,

    /// <summary>The objects clause could not be read unambiguously.</summary>
    Ambiguous = 6,

    /// <summary>The document could not be read for objects at all.</summary>
    Unsupported = 7,
}

/// <summary>
/// The executable research semantics for the owner-adopted readings R7-C and R8-C.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These are research semantics and never an eligibility verdict.</strong> Everything here
/// answers "is there enough evidence to apply the business-activity rule to this member at this
/// date" - the evidence-completeness layer. Whether the activity the evidence describes is
/// acceptable remains a question for the canonical rules, and neither this type nor its callers
/// answer it.
/// </para>
/// <para>
/// <strong>Why these live in Infrastructure.</strong> They read
/// <see cref="ConstitutionalDocumentKind"/> and <see cref="CorporatePurposeSpecificity"/>, which
/// are produced here by the classifier and the purpose extractor. The Domain owns the policy
/// identity - who adopted which reading and what that permits - and this owns the reading of the
/// evidence it applies to.
/// </para>
/// </remarks>
public static class ShariahResearchScreeningSemantics
{
    /// <summary>
    /// R7-C: which document kinds may serve as the corporation's constitutive instrument.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The condition the owner adopted is that the evidence must deterministically establish that
    /// the document performs the legal constitutive function. Four kinds do: an incorporation
    /// constitution, a restatement of one, and the two foreign constitutional forms.
    /// </para>
    /// <para>
    /// <strong>An amendment is not itself the constitution</strong>, which is why
    /// <see cref="ConstitutionalDocumentKind.AmendmentToIncorporationConstitution"/> is absent. An
    /// amendment changes an instrument; it does not constitute the corporation, and its effect
    /// reaches a cutoff through the temporal constitutional chain rather than by standing in for
    /// the instrument it amends.
    /// </para>
    /// <para>
    /// Bylaws, amendments to bylaws, officer and secretary certificates, Sarbanes-Oxley
    /// certifications, non-corporate governing agreements, other non-constitutional documents and
    /// unknown documents are all excluded, and the list was not broadened to raise coverage.
    /// </para>
    /// </remarks>
    public static bool IsAdmissibleConstitutiveInstrument(ConstitutionalDocumentKind kind) =>
        kind is ConstitutionalDocumentKind.IncorporationConstitution
            or ConstitutionalDocumentKind.RestatedIncorporationConstitution
            or ConstitutionalDocumentKind.ForeignMemorandumAndArticles
            or ConstitutionalDocumentKind.ForeignArticlesOrStatutes;

    /// <summary>
    /// R8-C: whether a member is business-activity screenable at one knowledge cutoff.
    /// </summary>
    /// <param name="hasAdmissibleInstrument">
    /// Whether an R7-C-admissible instrument is held and operative at this cutoff, as established
    /// by the temporal constitutional chain.
    /// </param>
    /// <param name="purpose">What that instrument's objects clause states.</param>
    /// <param name="hasPointInTimeOperationalEvidence">
    /// Whether authoritative business-activity evidence is held for this company and knowable at
    /// this cutoff. It must be point-in-time: evidence published after the cutoff has not happened
    /// yet from the cutoff's point of view and must never be counted.
    /// </param>
    /// <remarks>
    /// <strong>The load-bearing case is the third one.</strong> A general grant of capacity states
    /// no business objective, so under R8-C it cannot carry the objects requirement alone. It
    /// becomes screenable only in combination with evidence of what the company actually does, and
    /// without that evidence the answer is not ready - never a pass.
    /// </remarks>
    public static ResearchBusinessActivityOutcome Evaluate(
        bool hasAdmissibleInstrument,
        CorporatePurposeSpecificity purpose,
        bool hasPointInTimeOperationalEvidence)
    {
        if (!hasAdmissibleInstrument)
        {
            return ResearchBusinessActivityOutcome.NoAdmissibleConstitutiveInstrument;
        }

        return purpose switch
        {
            // A named line of business carries the objects information by itself.
            CorporatePurposeSpecificity.SpecificPurposeStatement or
            CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose =>
                ResearchBusinessActivityOutcome.ReadyFromConstitutionalPurpose,

            // The case R8-C exists to govern.
            CorporatePurposeSpecificity.GenericLawfulPurpose => hasPointInTimeOperationalEvidence
                ? ResearchBusinessActivityOutcome.ReadyFromGenericPurposeWithOperationalEvidence
                : ResearchBusinessActivityOutcome.GenericPurposeWithoutOperationalEvidence,

            CorporatePurposeSpecificity.PurposeClauseAbsent =>
                ResearchBusinessActivityOutcome.NoObjectsClause,

            CorporatePurposeSpecificity.PurposeClauseAmbiguous =>
                ResearchBusinessActivityOutcome.Ambiguous,

            _ => ResearchBusinessActivityOutcome.Unsupported,
        };
    }

    /// <summary>Whether an outcome means the business-activity rule may be applied.</summary>
    /// <remarks>
    /// Only the two explicitly ready outcomes qualify. Everything else, including every future
    /// value somebody adds to the enum, is not ready until it is named here deliberately.
    /// </remarks>
    public static bool IsResearchReady(ResearchBusinessActivityOutcome outcome) =>
        outcome is ResearchBusinessActivityOutcome.ReadyFromConstitutionalPurpose
            or ResearchBusinessActivityOutcome.ReadyFromGenericPurposeWithOperationalEvidence;
}
