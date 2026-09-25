using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// What kind of body an interpretive authority is.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The platform does not certify anybody.</strong> SHAR-REVIEW-1H §14 is explicit that
/// software cannot declare a person globally qualified to issue a Shari'ah ruling, and this type
/// does not try. It records which kind of body the project owner authorised and requires a
/// reference somebody can follow. Selecting and authorising the reviewer is the owner's
/// responsibility, and nothing here substitutes for it.
/// </para>
/// <para>
/// The forbidden kinds are named for the same reason the forbidden decision authorities are: a
/// value that exists is a value whose refusal is a testable rule rather than a malformed input.
/// </para>
/// </remarks>
public enum ShariahAuthorityType
{
    /// <summary>Not stated. The zero value, and refusing.</summary>
    Unstated = 0,

    /// <summary>An individual scholar the owner has authorised.</summary>
    QualifiedShariahScholar = 1,

    /// <summary>An advisory firm the owner has authorised.</summary>
    ShariahAdvisoryFirm = 2,

    /// <summary>A Shari'ah board the owner has authorised.</summary>
    ShariahBoard = 3,

    /// <summary>AAOIFI itself, issuing an interpretation of its own standard.</summary>
    OfficialAAOIFIInterpretationAuthority = 4,

    /// <summary>A model. Nameable so its refusal is explicit. Refuses.</summary>
    ArtificialIntelligence = 5,

    /// <summary>A developer of this platform. Refuses.</summary>
    Developer = 6,

    /// <summary>An unattributed source. Refuses.</summary>
    Anonymous = 7,

    /// <summary>A commercial screening vendor. Refuses.</summary>
    CommercialScreener = 8,

    /// <summary>The operator's own preference. Refuses.</summary>
    UserPreferenceOnly = 9,
}

/// <summary>Whether an authority record is currently usable.</summary>
public enum ShariahAuthorityStatus
{
    /// <summary>Not stated. The zero value, and refusing.</summary>
    Unstated = 0,

    /// <summary>Recorded but not yet authorised by the owner. Refuses.</summary>
    Proposed = 1,

    /// <summary>Authorised and in force.</summary>
    Active = 2,

    /// <summary>Withdrawn by the owner. Refuses.</summary>
    Revoked = 3,
}

/// <summary>
/// An external authority the project owner has authorised to answer interpretive questions.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Deliberately thin on personal data.</strong> §14 asks for proof of authority and a
/// followable reference, not for identity documents. The record carries an organisation or mandate
/// reference and the digest of the artifact that establishes the mandate; it does not carry
/// credentials, and a contact reference is optional.
/// </para>
/// <para>
/// <strong>Scope and validity are part of the authority, not of the ruling.</strong> An authority
/// authorised for REVIEW-7 cannot answer REVIEW-8, and a ruling recorded outside the authority's
/// validity window is not active. Both are checked by <see cref="Authorises"/> rather than left to
/// whoever reads the file.
/// </para>
/// </remarks>
public sealed class ShariahReviewAuthority
{
    private ShariahReviewAuthority(
        string authorityId,
        ShariahAuthorityType authorityType,
        string nameOrOrganizationReference,
        string qualificationOrMandateReference,
        string? contactReference,
        IReadOnlyList<string> authorizedScope,
        DateTime validFromUtc,
        DateTime? validToUtc,
        string sourceArtifactDigest,
        ShariahAuthorityStatus status)
    {
        AuthorityId = authorityId;
        AuthorityType = authorityType;
        NameOrOrganizationReference = nameOrOrganizationReference;
        QualificationOrMandateReference = qualificationOrMandateReference;
        ContactReference = contactReference;
        AuthorizedScope = authorizedScope;
        ValidFromUtc = validFromUtc;
        ValidToUtc = validToUtc;
        SourceArtifactDigest = sourceArtifactDigest;
        Status = status;
    }

    public string AuthorityId { get; }

    public ShariahAuthorityType AuthorityType { get; }

    /// <summary>A name or organisation reference. Not a credential.</summary>
    public string NameOrOrganizationReference { get; }

    /// <summary>A reference to the qualification or mandate a reader can follow.</summary>
    public string QualificationOrMandateReference { get; }

    /// <summary>Optional. Omitted unless the owner needs it.</summary>
    public string? ContactReference { get; }

    /// <summary>The review ids this authority may answer, canonically ordered.</summary>
    public IReadOnlyList<string> AuthorizedScope { get; }

    public DateTime ValidFromUtc { get; }

    public DateTime? ValidToUtc { get; }

    /// <summary>The digest of the artifact establishing the mandate.</summary>
    public string SourceArtifactDigest { get; }

    public ShariahAuthorityStatus Status { get; }

    /// <summary>Whether this kind of body may issue a religious interpretation at all.</summary>
    public static bool MayIssueRulings(ShariahAuthorityType type) =>
        type is ShariahAuthorityType.QualifiedShariahScholar
            or ShariahAuthorityType.ShariahAdvisoryFirm
            or ShariahAuthorityType.ShariahBoard
            or ShariahAuthorityType.OfficialAAOIFIInterpretationAuthority;

    public static ShariahReviewAuthority Create(
        string authorityId,
        ShariahAuthorityType authorityType,
        string nameOrOrganizationReference,
        string qualificationOrMandateReference,
        string? contactReference,
        IReadOnlyList<string> authorizedScope,
        DateTime validFromUtc,
        DateTime? validToUtc,
        string sourceArtifactDigest,
        ShariahAuthorityStatus status)
    {
        if (!Enum.IsDefined(authorityType))
        {
            throw new DomainValidationException(nameof(authorityType), $"'{authorityType}' is not an authority type.");
        }

        if (!Enum.IsDefined(status))
        {
            throw new DomainValidationException(nameof(status), $"'{status}' is not an authority status.");
        }

        if (!MayIssueRulings(authorityType))
        {
            throw new DomainRuleViolationException(
                "ShariahAuthority.NotAReligiousAuthority",
                $"'{authorityType}' cannot be recorded as an interpretive authority. A ruling may "
                + "come only from a qualified scholar, an advisory firm, a Shari'ah board, or "
                + "AAOIFI itself - never from a model, a developer, an unattributed source, a "
                + "commercial screener or an operator's preference.");
        }

        var scope = (authorizedScope ?? Array.Empty<string>())
            .Select(id => ShariahInterpretationQuestion.Text(id, nameof(authorizedScope)))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        if (scope.Count == 0)
        {
            throw new DomainValidationException(
                nameof(authorizedScope),
                "an authority authorised for nothing would be authorised for everything by default.");
        }

        if (validFromUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(nameof(validFromUtc), "must be UTC.");
        }

        if (validToUtc is { } until)
        {
            if (until.Kind != DateTimeKind.Utc)
            {
                throw new DomainValidationException(nameof(validToUtc), "must be UTC.");
            }

            if (until <= validFromUtc)
            {
                throw new DomainValidationException(nameof(validToUtc), "must be after ValidFrom.");
            }
        }

        return new ShariahReviewAuthority(
            ShariahInterpretationQuestion.Text(authorityId, nameof(authorityId)),
            authorityType,
            ShariahInterpretationQuestion.Text(nameOrOrganizationReference, nameof(nameOrOrganizationReference)),
            ShariahInterpretationQuestion.Text(qualificationOrMandateReference, nameof(qualificationOrMandateReference)),
            string.IsNullOrWhiteSpace(contactReference) ? null : contactReference.Trim(),
            scope,
            validFromUtc,
            validToUtc,
            ShariahInterpretationQuestion.Digest64(sourceArtifactDigest, nameof(sourceArtifactDigest)),
            status);
    }

    /// <summary>
    /// Whether this authority may answer the named review at the given instant.
    /// </summary>
    /// <remarks>
    /// Three separate reasons to refuse, kept separate because they need different remedies: the
    /// record is not active, the review is outside its scope, or the instant is outside its
    /// validity window.
    /// </remarks>
    public bool Authorises(string reviewId, DateTime atUtc)
    {
        if (Status != ShariahAuthorityStatus.Active)
        {
            return false;
        }

        if (!AuthorizedScope.Contains(reviewId, StringComparer.Ordinal))
        {
            return false;
        }

        if (atUtc < ValidFromUtc)
        {
            return false;
        }

        return ValidToUtc is not { } until || atUtc <= until;
    }

    /// <summary>The reason <see cref="Authorises"/> refused, or null when it did not.</summary>
    public string? Refusal(string reviewId, DateTime atUtc)
    {
        if (Status != ShariahAuthorityStatus.Active)
        {
            return $"authority {AuthorityId} is {Status}, not Active";
        }

        if (!AuthorizedScope.Contains(reviewId, StringComparer.Ordinal))
        {
            return $"authority {AuthorityId} is authorised for "
                + $"{string.Join(", ", AuthorizedScope)} and not for {reviewId}";
        }

        if (atUtc < ValidFromUtc)
        {
            return $"authority {AuthorityId} was not yet valid at {Instant(atUtc)}";
        }

        return ValidToUtc is { } until && atUtc > until
            ? $"authority {AuthorityId} expired at {Instant(until)}"
            : null;
    }

    /// <summary>The semantic identity of the authority record.</summary>
    public string Digest() => SemanticDigest.Of("shar-review-1h-authority@1", Canonical());

    private List<string> Canonical()
    {
        var lines = new List<string>
        {
            $"authority={AuthorityId}",
            $"type={AuthorityType}",
            $"name={NameOrOrganizationReference}",
            $"mandate={QualificationOrMandateReference}",
            $"contact={ContactReference ?? "-"}",
            $"validFrom={Instant(ValidFromUtc)}",
            $"validTo={(ValidToUtc is { } until ? Instant(until) : "-")}",
            $"artifact={SourceArtifactDigest}",
            $"status={Status}",
        };

        lines.AddRange(AuthorizedScope.Select(id => $"scope={id}"));

        return lines;
    }

    private static string Instant(DateTime value) =>
        value.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public override string ToString() => $"{AuthorityId} ({AuthorityType}, {Status})";
}

/// <summary>
/// The closed vocabulary a reviewer may answer with.
/// </summary>
/// <remarks>
/// <para>
/// SHAR-REVIEW-1H §11 forbids arbitrary magic strings. A reviewer selects one of these, and the
/// intake maps the selection onto a <see cref="ShariahInterpretationDecision"/>; a response that is
/// not one of these is refused before it becomes a decision at all.
/// </para>
/// <para>
/// <see cref="Unresolved"/> is the zero value and produces a <c>Pending</c> decision, so a form
/// returned blank leaves the question exactly as open as it was.
/// </para>
/// </remarks>
public enum ShariahReviewerSelection
{
    /// <summary>The reviewer did not answer. The zero value, and open.</summary>
    Unresolved = 0,

    /// <summary>One of the options the question offered.</summary>
    NamedOption = 1,

    /// <summary>An answer conditional on terms the reviewer supplies.</summary>
    CustomConditional = 2,

    /// <summary>The reviewer records that authorities disagree.</summary>
    Disputed = 3,
}

/// <summary>
/// Turns a completed reviewer response into a decision, or refuses it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the only route by which a review can become resolved</strong>, and every path
/// through it demands an authority the owner configured, a scope that covers the review, a validity
/// window that covers the instant, and the digest of the artifact the ruling was read from.
/// </para>
/// <para>
/// <strong>It cannot invent a condition.</strong> §12 permits translating a reviewer's stated
/// condition into a deterministic rule only after the reviewer supplies it, and requires the
/// translation to go back for confirmation. So a custom-conditional response with no stated
/// conditions is refused rather than completed helpfully.
/// </para>
/// </remarks>
public static class ShariahReviewIntake
{
    /// <summary>The marker for a condition that cannot be expressed mechanically.</summary>
    public const string RequiresManualReview = "RequiresManualReview";

    public static ShariahInterpretationDecision Accept(
        ShariahInterpretationQuestion question,
        ShariahReviewAuthority authority,
        ShariahReviewerSelection selection,
        string? namedOptionKey,
        IReadOnlyList<string> conditions,
        string scope,
        DateTime? effectiveFromUtc,
        string decisionArtifactDigest,
        DateTime recordedAtUtc,
        string notes)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(authority);

        if (!Enum.IsDefined(selection))
        {
            throw new DomainValidationException(nameof(selection), $"'{selection}' is not a reviewer selection.");
        }

        // An unanswered or disputed form needs no authority check, because it resolves nothing.
        if (selection == ShariahReviewerSelection.Unresolved)
        {
            return ShariahInterpretationDecision.Pending(question, scope, recordedAtUtc, notes);
        }

        var at = effectiveFromUtc ?? recordedAtUtc;

        if (authority.Refusal(question.ReviewId, at) is { } refusal)
        {
            throw new DomainRuleViolationException("ShariahAuthority.NotAuthorised", refusal + ".");
        }

        if (selection == ShariahReviewerSelection.Disputed)
        {
            return ShariahInterpretationDecision.Create(
                question,
                ShariahDecisionStatus.Disputed,
                chosenOptionKey: null,
                conditions: Array.Empty<string>(),
                effectiveFromUtc: null,
                scope: scope,
                authorityKind: ShariahDecisionAuthorityKind.Unstated,
                authorityReference: null,
                decisionDocumentDigest: null,
                recordedAtUtc: recordedAtUtc,
                supersedesDecisionDigest: null,
                notes: notes);
        }

        var stated = (conditions ?? Array.Empty<string>())
            .Where(condition => !string.IsNullOrWhiteSpace(condition))
            .ToList();

        if (selection == ShariahReviewerSelection.CustomConditional && stated.Count == 0)
        {
            throw new DomainRuleViolationException(
                "ShariahReview.CustomConditionalWithoutConditions",
                "A conditional answer must state its conditions. Software may translate a stated "
                + "condition into a rule and must return the translation for confirmation; it may "
                + "not supply the condition itself.");
        }

        if (selection == ShariahReviewerSelection.NamedOption && stated.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ShariahReview.NamedOptionWithConditions",
                "An answer carrying conditions is CustomConditional. Recording it as a named option "
                + "would let the conditions be dropped without changing the selection.");
        }

        // Both answering selections must name the reading they are answering with. Defaulting to
        // the question's first option would be software choosing an interpretation, which is the
        // one thing this stage exists to make impossible.
        if (string.IsNullOrWhiteSpace(namedOptionKey))
        {
            throw new DomainRuleViolationException(
                "ShariahReview.SelectionWithoutOption",
                $"A {selection} answer must name which of {question.ReviewId}'s readings it "
                + "selects. Software may not choose one on the reviewer's behalf, and a conditional "
                + "answer still qualifies a particular reading rather than standing alone.");
        }

        return ShariahInterpretationDecision.Create(
            question,
            stated.Count > 0 ? ShariahDecisionStatus.ResolvedWithConditions : ShariahDecisionStatus.Resolved,
            namedOptionKey,
            stated,
            effectiveFromUtc,
            scope,
            Map(authority.AuthorityType),
            authority.AuthorityId,
            decisionArtifactDigest,
            recordedAtUtc,
            supersedesDecisionDigest: null,
            notes: notes);
    }

    private static ShariahDecisionAuthorityKind Map(ShariahAuthorityType type) => type switch
    {
        ShariahAuthorityType.OfficialAAOIFIInterpretationAuthority =>
            ShariahDecisionAuthorityKind.OfficialAAOIFIInterpretation,
        ShariahAuthorityType.ShariahBoard => ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
        ShariahAuthorityType.QualifiedShariahScholar or ShariahAuthorityType.ShariahAdvisoryFirm =>
            ShariahDecisionAuthorityKind.AuthorizedQualifiedShariahReviewer,
        _ => ShariahDecisionAuthorityKind.Unstated,
    };
}
