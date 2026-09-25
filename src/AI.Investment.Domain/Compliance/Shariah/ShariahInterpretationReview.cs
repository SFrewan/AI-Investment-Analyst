using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Whether an interpretive question has been answered, and by what kind of authority.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The zero value is <see cref="Pending"/>, and pending refuses.</strong> SHAR-REVIEW-1 §19
/// requires that until REVIEW-7 resolves, a certificate of incorporation cannot silently satisfy
/// the memorandum requirement, and until REVIEW-8 resolves, a clause stating only a general grant
/// of capacity cannot silently satisfy the objectives requirement. A default that meant anything
/// other than "not answered" would turn an unanswered question into a permission.
/// </para>
/// <para>
/// <see cref="Disputed"/> and <see cref="InsufficientAuthority"/> exist so that the two ways an
/// answer can fail are distinguishable from never having asked. Both refuse, like
/// <see cref="Pending"/>; what differs is what a reader has to do next.
/// </para>
/// </remarks>
public enum ShariahDecisionStatus
{
    /// <summary>Asked and not answered. The zero value, and refusing.</summary>
    Pending = 0,

    /// <summary>Answered unconditionally by an authorised source.</summary>
    Resolved = 1,

    /// <summary>Answered by an authorised source, subject to stated conditions.</summary>
    ResolvedWithConditions = 2,

    /// <summary>More than one active answer exists and they do not agree. Refuses.</summary>
    Disputed = 3,

    /// <summary>An answer was offered by something that is not an authority. Refuses.</summary>
    InsufficientAuthority = 4,

    /// <summary>Replaced by a later decision. Not active.</summary>
    Superseded = 5,
}

/// <summary>
/// What kind of source produced an interpretive answer.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The rejected kinds are named rather than omitted.</strong> This follows the convention
/// <see cref="ShariahMethodology"/> already set: a value that is nameable is a value whose refusal
/// is visible in a message and testable in a fixture. Leaving them out would mean an unauthorised
/// decision had to be expressed as a malformed one, and the refusal would read as a validation
/// error rather than as the authority rule it actually is.
/// </para>
/// <para>
/// The platform does not adjudicate who is globally qualified - SHAR-REVIEW-1 §13 is explicit that
/// it need not. What it requires is that the authority be one of the three configured kinds and
/// that it carry a reference somebody can follow.
/// </para>
/// </remarks>
public enum ShariahDecisionAuthorityKind
{
    /// <summary>No authority stated. The zero value, and refusing.</summary>
    Unstated = 0,

    /// <summary>An interpretation published by AAOIFI itself.</summary>
    OfficialAAOIFIInterpretation = 1,

    /// <summary>A qualified reviewer the operator has explicitly authorised.</summary>
    AuthorizedQualifiedShariahReviewer = 2,

    /// <summary>A decision of a Shari'ah board the operator has explicitly authorised.</summary>
    AuthorizedShariahBoardDecision = 3,

    /// <summary>A note produced by a model. Nameable so its refusal is explicit. Refuses.</summary>
    ModelGeneratedNote = 4,

    /// <summary>A developer's assertion in code or comment. Refuses.</summary>
    DeveloperAssertion = 5,

    /// <summary>An operator's preference. Refuses.</summary>
    UserPreference = 6,

    /// <summary>A commercial screener's behaviour. Refuses.</summary>
    CommercialScreener = 7,
}

/// <summary>
/// One answer a reviewer may choose for an interpretive question.
/// </summary>
/// <remarks>
/// An option is a neutral statement of a possible reading and its operational consequence. It is
/// never a recommendation, and nothing in this file ranks options or marks one as expected.
/// </remarks>
public sealed class ShariahInterpretationOption
{
    private ShariahInterpretationOption(string key, string statement, string consequence)
    {
        OptionKey = key;
        Statement = statement;
        Consequence = consequence;
    }

    /// <summary>Stable identifier, unique within a question.</summary>
    public string OptionKey { get; }

    /// <summary>The reading, stated neutrally.</summary>
    public string Statement { get; }

    /// <summary>What follows operationally if this reading is chosen.</summary>
    public string Consequence { get; }

    public static ShariahInterpretationOption Create(string optionKey, string statement, string consequence)
    {
        var key = Text(optionKey, nameof(optionKey));

        return new ShariahInterpretationOption(
            key,
            Text(statement, nameof(statement)),
            Text(consequence, nameof(consequence)));
    }

    internal string Canonical() => $"{OptionKey}|{Statement}|{Consequence}";

    private static string Text(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException(parameter, "must be stated.");
        }

        return value.Trim();
    }
}

/// <summary>
/// An interpretive question that software may not answer, sealed so that the answer can be bound
/// to exactly the question that was asked.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why the question carries a digest of its own.</strong> A decision that cites a review by
/// name alone would still be attached to it after the question was reworded, and a reworded
/// question is a different question. Binding the decision to
/// <see cref="ShariahInterpretationQuestion.Digest"/> means editing the question invalidates every
/// decision made against the old wording rather than silently inheriting them.
/// </para>
/// <para>
/// Options are canonicalised by sorting on <see cref="ShariahInterpretationOption.OptionKey"/>, so
/// the order they are declared in does not reach the digest. SHAR-REVIEW-1 §28 L requires exactly
/// that: reordering the options is not a semantic change and must not look like one.
/// </para>
/// </remarks>
public sealed class ShariahInterpretationQuestion
{
    private ShariahInterpretationQuestion(
        string reviewId,
        string methodologyKey,
        string methodologyDigest,
        string clausePath,
        int questionVersion,
        string issueStatement,
        IReadOnlyList<ShariahInterpretationOption> options)
    {
        ReviewId = reviewId;
        MethodologyKey = methodologyKey;
        MethodologyDigest = methodologyDigest;
        ClausePath = clausePath;
        QuestionVersion = questionVersion;
        IssueStatement = issueStatement;
        Options = options;
    }

    /// <summary>Stable identifier, for example <c>REVIEW-7</c>.</summary>
    public string ReviewId { get; }

    /// <summary>The methodology whose clause is in question.</summary>
    public string MethodologyKey { get; }

    /// <summary>The methodology digest this question was written against.</summary>
    public string MethodologyDigest { get; }

    /// <summary>The clause path, for example <c>3/4/1</c>.</summary>
    public string ClausePath { get; }

    /// <summary>Incremented when the wording changes materially.</summary>
    public int QuestionVersion { get; }

    /// <summary>The issue, stated without proposing an answer.</summary>
    public string IssueStatement { get; }

    /// <summary>The readings a reviewer may choose between, canonically ordered.</summary>
    public IReadOnlyList<ShariahInterpretationOption> Options { get; }

    public static ShariahInterpretationQuestion Create(
        string reviewId,
        string methodologyKey,
        string methodologyDigest,
        string clausePath,
        int questionVersion,
        string issueStatement,
        IReadOnlyList<ShariahInterpretationOption> options)
    {
        if (options is null || options.Count == 0)
        {
            throw new DomainValidationException(
                nameof(options),
                "a question with no options is a question nobody can answer.");
        }

        var ordered = options
            .OrderBy(option => option.OptionKey, StringComparer.Ordinal)
            .ToList();

        var duplicate = ordered
            .GroupBy(option => option.OptionKey, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.DuplicateOption",
                $"Option '{duplicate.Key}' is declared more than once. A decision citing it would "
                + "not say which reading was chosen.");
        }

        if (questionVersion < 1)
        {
            throw new DomainValidationException(nameof(questionVersion), "must be 1 or greater.");
        }

        return new ShariahInterpretationQuestion(
            Text(reviewId, nameof(reviewId)),
            Text(methodologyKey, nameof(methodologyKey)),
            Digest64(methodologyDigest, nameof(methodologyDigest)),
            Text(clausePath, nameof(clausePath)),
            questionVersion,
            Text(issueStatement, nameof(issueStatement)),
            ordered);
    }

    /// <summary>The semantic identity of the question as asked.</summary>
    public string Digest() => SemanticDigest.Of("shar-review-1-question@1", Canonical());

    private List<string> Canonical()
    {
        var lines = new List<string>
        {
            $"review={ReviewId}",
            $"methodology={MethodologyKey}",
            $"methodologyDigest={MethodologyDigest}",
            $"clause={ClausePath}",
            $"version={QuestionVersion.ToString(CultureInfo.InvariantCulture)}",
            $"issue={IssueStatement}",
        };

        lines.AddRange(Options.Select(option => $"option={option.Canonical()}"));

        return lines;
    }

    internal static string Text(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException(parameter, "must be stated.");
        }

        return value.Trim();
    }

    internal static string Digest64(string value, string parameter)
    {
        var trimmed = Text(value, parameter).ToLowerInvariant();

        if (trimmed.Length != 64 || !trimmed.All(Uri.IsHexDigit))
        {
            throw new DomainValidationException(
                parameter,
                "must be a SHA-256 digest: 64 hexadecimal characters.");
        }

        return trimmed;
    }
}

/// <summary>
/// A recorded answer to an interpretive question, bound to the authority that gave it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This type cannot manufacture a permission.</strong> Every path that would make a
/// decision active requires an authority kind the operator configured, a reference somebody can
/// follow, and the digest of the document the decision was read from. A decision assembled without
/// those is refused at construction rather than stored and filtered later, because a stored
/// unauthorised decision is one query away from being treated as a real one.
/// </para>
/// <para>
/// <strong>What the digest covers, and what it deliberately does not.</strong>
/// <see cref="RecordedAtUtc"/> is when somebody typed the decision in; it is a property of a run,
/// not of the ruling, so it is excluded - two people recording the same ruling on different days
/// must produce the same digest. <see cref="EffectiveFromUtc"/> is part of the ruling and is
/// included. Conditions are sorted before hashing so their order in a file is not semantic.
/// </para>
/// </remarks>
public sealed class ShariahInterpretationDecision
{
    private ShariahInterpretationDecision(
        string reviewId,
        string questionDigest,
        string methodologyKey,
        string methodologyDigest,
        string clausePath,
        ShariahDecisionStatus status,
        string? chosenOptionKey,
        IReadOnlyList<string> conditions,
        DateTime? effectiveFromUtc,
        string scope,
        ShariahDecisionAuthorityKind authorityKind,
        string? authorityReference,
        string? decisionDocumentDigest,
        DateTime recordedAtUtc,
        string? supersedesDecisionDigest,
        string notes)
    {
        ReviewId = reviewId;
        QuestionDigest = questionDigest;
        MethodologyKey = methodologyKey;
        MethodologyDigest = methodologyDigest;
        ClausePath = clausePath;
        Status = status;
        ChosenOptionKey = chosenOptionKey;
        Conditions = conditions;
        EffectiveFromUtc = effectiveFromUtc;
        Scope = scope;
        AuthorityKind = authorityKind;
        AuthorityReference = authorityReference;
        DecisionDocumentDigest = decisionDocumentDigest;
        RecordedAtUtc = recordedAtUtc;
        SupersedesDecisionDigest = supersedesDecisionDigest;
        Notes = notes;
    }

    public string ReviewId { get; }

    /// <summary>The digest of the exact question this answers.</summary>
    public string QuestionDigest { get; }

    public string MethodologyKey { get; }

    public string MethodologyDigest { get; }

    public string ClausePath { get; }

    public ShariahDecisionStatus Status { get; }

    /// <summary>The option chosen, or null while pending.</summary>
    public string? ChosenOptionKey { get; }

    /// <summary>Conditions attached to the answer, canonically ordered.</summary>
    public IReadOnlyList<string> Conditions { get; }

    /// <summary>When the ruling takes effect, when the authority stated one.</summary>
    public DateTime? EffectiveFromUtc { get; }

    /// <summary>What the answer covers.</summary>
    public string Scope { get; }

    public ShariahDecisionAuthorityKind AuthorityKind { get; }

    /// <summary>A reference a reader can follow to the authority. Never a personal credential.</summary>
    public string? AuthorityReference { get; }

    /// <summary>The digest of the document the decision was read from.</summary>
    public string? DecisionDocumentDigest { get; }

    /// <summary>When this was written down. Excluded from the digest on purpose.</summary>
    public DateTime RecordedAtUtc { get; }

    public string? SupersedesDecisionDigest { get; }

    public string Notes { get; }

    /// <summary>Whether this decision may affect executable semantics.</summary>
    /// <remarks>
    /// Only <see cref="ShariahDecisionStatus.Resolved"/> and
    /// <see cref="ShariahDecisionStatus.ResolvedWithConditions"/> are active.
    /// <see cref="ShariahDecisionStatus.Disputed"/> is not: a disagreement between authorities is
    /// not an answer, and resolving it in either direction would be the platform casting a vote.
    /// </remarks>
    public bool IsActive =>
        Status is ShariahDecisionStatus.Resolved or ShariahDecisionStatus.ResolvedWithConditions;

    /// <summary>The question this decision is still open on, if any.</summary>
    public static ShariahInterpretationDecision Pending(
        ShariahInterpretationQuestion question,
        string scope,
        DateTime recordedAtUtc,
        string notes = "")
        => Create(
            question,
            ShariahDecisionStatus.Pending,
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

    public static ShariahInterpretationDecision Create(
        ShariahInterpretationQuestion question,
        ShariahDecisionStatus status,
        string? chosenOptionKey,
        IReadOnlyList<string> conditions,
        DateTime? effectiveFromUtc,
        string scope,
        ShariahDecisionAuthorityKind authorityKind,
        string? authorityReference,
        string? decisionDocumentDigest,
        DateTime recordedAtUtc,
        string? supersedesDecisionDigest,
        string notes)
    {
        ArgumentNullException.ThrowIfNull(question);

        if (!Enum.IsDefined(status))
        {
            throw new DomainValidationException(nameof(status), $"'{status}' is not a decision status.");
        }

        if (!Enum.IsDefined(authorityKind))
        {
            throw new DomainValidationException(nameof(authorityKind), $"'{authorityKind}' is not an authority kind.");
        }

        var active = status is ShariahDecisionStatus.Resolved or ShariahDecisionStatus.ResolvedWithConditions;

        if (active && !IsAuthoritative(authorityKind))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.UnauthorisedDecision",
                $"'{authorityKind}' cannot resolve {question.ReviewId}. An interpretive answer may "
                + "come only from an official AAOIFI interpretation, an authorised qualified "
                + "reviewer, or an authorised Shari'ah board - never from a model, a developer, a "
                + "preference or a commercial screener.");
        }

        if (!active && IsAuthoritative(authorityKind))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.UnresolvedDecisionCitesAuthority",
                $"A {status} decision may not cite an authority. Citing one on an answer that does "
                + "not resolve anything invites the citation to be read as the answer.");
        }

        var orderedConditions = (conditions ?? Array.Empty<string>())
            .Select(condition => ShariahInterpretationQuestion.Text(condition, nameof(conditions)))
            .OrderBy(condition => condition, StringComparer.Ordinal)
            .ToList();

        if (status == ShariahDecisionStatus.ResolvedWithConditions && orderedConditions.Count == 0)
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.ConditionsMissing",
                "A decision resolved with conditions must state them. Conditions nobody wrote down "
                + "cannot be enforced and will be forgotten.");
        }

        if (status == ShariahDecisionStatus.Resolved && orderedConditions.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.UnconditionalDecisionCarriesConditions",
                "A decision carrying conditions is ResolvedWithConditions. Recording it as "
                + "Resolved would let the conditions be dropped without changing the status.");
        }

        if (active)
        {
            var key = ShariahInterpretationQuestion.Text(chosenOptionKey ?? string.Empty, nameof(chosenOptionKey));

            if (!question.Options.Any(option => string.Equals(option.OptionKey, key, StringComparison.Ordinal)))
            {
                throw new DomainRuleViolationException(
                    "ShariahInterpretation.OptionNotOffered",
                    $"'{key}' is not one of the options {question.ReviewId} offers. A decision must "
                    + "choose between the readings that were actually put to the reviewer.");
            }

            chosenOptionKey = key;

            if (string.IsNullOrWhiteSpace(authorityReference))
            {
                throw new DomainRuleViolationException(
                    "ShariahInterpretation.AuthorityReferenceMissing",
                    "An active decision must carry a reference a reader can follow. An authority "
                    + "kind on its own proves nothing.");
            }

            authorityReference = authorityReference.Trim();
            decisionDocumentDigest = ShariahInterpretationQuestion.Digest64(
                decisionDocumentDigest ?? string.Empty,
                nameof(decisionDocumentDigest));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(chosenOptionKey))
            {
                throw new DomainRuleViolationException(
                    "ShariahInterpretation.UnresolvedDecisionChoosesOption",
                    $"A {status} decision may not name a chosen option. An unanswered question with "
                    + "an answer attached is the exact shape of a permission nobody granted.");
            }

            chosenOptionKey = null;
            authorityReference = string.IsNullOrWhiteSpace(authorityReference) ? null : authorityReference.Trim();
            decisionDocumentDigest = string.IsNullOrWhiteSpace(decisionDocumentDigest)
                ? null
                : ShariahInterpretationQuestion.Digest64(decisionDocumentDigest, nameof(decisionDocumentDigest));
        }

        if (effectiveFromUtc is { } effective && effective.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(nameof(effectiveFromUtc), "must be UTC.");
        }

        if (recordedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(nameof(recordedAtUtc), "must be UTC.");
        }

        var supersedes = string.IsNullOrWhiteSpace(supersedesDecisionDigest)
            ? null
            : ShariahInterpretationQuestion.Digest64(supersedesDecisionDigest, nameof(supersedesDecisionDigest));

        return new ShariahInterpretationDecision(
            question.ReviewId,
            question.Digest(),
            question.MethodologyKey,
            question.MethodologyDigest,
            question.ClausePath,
            status,
            chosenOptionKey,
            orderedConditions,
            effectiveFromUtc,
            ShariahInterpretationQuestion.Text(scope, nameof(scope)),
            authorityKind,
            authorityReference,
            decisionDocumentDigest,
            recordedAtUtc,
            supersedes,
            notes?.Trim() ?? string.Empty);
    }

    /// <summary>Whether this kind of source may resolve an interpretive question at all.</summary>
    public static bool IsAuthoritative(ShariahDecisionAuthorityKind kind) =>
        kind is ShariahDecisionAuthorityKind.OfficialAAOIFIInterpretation
            or ShariahDecisionAuthorityKind.AuthorizedQualifiedShariahReviewer
            or ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision;

    /// <summary>The semantic identity of the decision. Excludes <see cref="RecordedAtUtc"/>.</summary>
    public string Digest() => SemanticDigest.Of("shar-review-1-decision@1", Canonical());

    private List<string> Canonical()
    {
        var lines = new List<string>
        {
            $"review={ReviewId}",
            $"question={QuestionDigest}",
            $"methodology={MethodologyKey}",
            $"methodologyDigest={MethodologyDigest}",
            $"clause={ClausePath}",
            $"status={Status}",
            $"option={ChosenOptionKey ?? "-"}",
            $"effectiveFrom={Instant(EffectiveFromUtc)}",
            $"scope={Scope}",
            $"authorityKind={AuthorityKind}",
            $"authorityReference={AuthorityReference ?? "-"}",
            $"decisionDocument={DecisionDocumentDigest ?? "-"}",
            $"supersedes={SupersedesDecisionDigest ?? "-"}",
            $"notes={Notes}",
        };

        lines.AddRange(Conditions.Select(condition => $"condition={condition}"));

        return lines;
    }

    private static string Instant(DateTime? value) => value is { } instant
        ? instant.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)
        : "-";

    public override string ToString() => $"{ReviewId} {Status} ({AuthorityKind})";
}

/// <summary>
/// The base methodology plus the interpretive decisions a policy needs before it can execute.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The sealed methodology is never rewritten.</strong> SHAR-REVIEW-1 §17 is explicit:
/// <c>c428cfc0…</c> is the digest of what AAOIFI published as transcribed, and an interpretation
/// is a separate semantic layer laid over it. This type is that layer. It combines the base digest
/// with the decision digests and produces a successor identity, so a reader can always tell which
/// part is the standard and which part is somebody's reading of it.
/// </para>
/// <para>
/// <strong><see cref="EffectivePolicyDigest"/> exists only when every required question is
/// answered.</strong> A partial policy digest would be a usable identity for an unusable policy,
/// and something would eventually execute against it.
/// </para>
/// </remarks>
public sealed class ShariahInterpretationProfile
{
    private readonly IReadOnlyList<ShariahInterpretationDecision> _decisions;

    private ShariahInterpretationProfile(
        string baseMethodologyDigest,
        IReadOnlyList<string> requiredReviewIds,
        IReadOnlyList<ShariahInterpretationDecision> decisions)
    {
        BaseMethodologyDigest = baseMethodologyDigest;
        RequiredReviewIds = requiredReviewIds;
        _decisions = decisions;
    }

    /// <summary>The digest of the sealed methodology this profile interprets.</summary>
    public string BaseMethodologyDigest { get; }

    /// <summary>The questions that must be answered before the policy can execute.</summary>
    public IReadOnlyList<string> RequiredReviewIds { get; }

    /// <summary>Every decision held, active or not, canonically ordered.</summary>
    public IReadOnlyList<ShariahInterpretationDecision> Decisions => _decisions;

    public static ShariahInterpretationProfile Create(
        string baseMethodologyDigest,
        IReadOnlyList<string> requiredReviewIds,
        IReadOnlyList<ShariahInterpretationDecision> decisions)
    {
        var required = (requiredReviewIds ?? Array.Empty<string>())
            .Select(id => ShariahInterpretationQuestion.Text(id, nameof(requiredReviewIds)))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        if (required.Count == 0)
        {
            throw new DomainValidationException(
                nameof(requiredReviewIds),
                "a profile that requires no interpretation would claim the standard needs none.");
        }

        var held = (decisions ?? Array.Empty<ShariahInterpretationDecision>())
            .OrderBy(decision => decision.ReviewId, StringComparer.Ordinal)
            .ThenBy(decision => decision.Digest(), StringComparer.Ordinal)
            .ToList();

        var base64 = ShariahInterpretationQuestion.Digest64(baseMethodologyDigest, nameof(baseMethodologyDigest));

        foreach (var decision in held.Where(decision => decision.MethodologyDigest != base64))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.DecisionFromAnotherMethodology",
                $"{decision.ReviewId} was decided against methodology {decision.MethodologyDigest}, "
                + $"which is not this profile's {base64}. A ruling on one transcription of a "
                + "standard is not a ruling on another.");
        }

        return new ShariahInterpretationProfile(base64, required, held);
    }

    /// <summary>The active decision for a question, or null when there is none.</summary>
    /// <remarks>
    /// Two active decisions for one question is a disagreement, not a choice, so this refuses
    /// rather than picking the newer. SHAR-REVIEW-1 §28 I requires exactly that.
    /// </remarks>
    public ShariahInterpretationDecision? ActiveDecision(string reviewId)
    {
        var matches = _decisions
            .Where(decision => string.Equals(decision.ReviewId, reviewId, StringComparison.Ordinal))
            .Where(decision => decision.IsActive)
            .ToList();

        if (matches.Count > 1)
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.ConflictingActiveDecisions",
                $"{reviewId} holds {matches.Count} active decisions. Choosing between them would be "
                + "the platform casting a vote on a question it is not permitted to answer.");
        }

        return matches.SingleOrDefault();
    }

    /// <summary>The questions still unanswered, canonically ordered.</summary>
    public IReadOnlyList<string> UnresolvedReviewIds() => RequiredReviewIds
        .Where(id => ActiveDecision(id) is null)
        .ToList();

    /// <summary>Whether every required question is answered by an active, authorised decision.</summary>
    public bool IsReady => UnresolvedReviewIds().Count == 0;

    /// <summary>
    /// The successor identity binding the base methodology to its interpretations, or null while
    /// any required question is unanswered.
    /// </summary>
    public string? EffectivePolicyDigest()
    {
        if (!IsReady)
        {
            return null;
        }

        var lines = new List<string> { $"base={BaseMethodologyDigest}" };

        lines.AddRange(RequiredReviewIds.Select(id => $"decision={id}={ActiveDecision(id)!.Digest()}"));

        return SemanticDigest.Of("shar-review-1-policy@1", lines);
    }

    /// <summary>The identity of the review layer itself, answered or not.</summary>
    /// <remarks>
    /// Unlike <see cref="EffectivePolicyDigest"/> this always exists, because a reader needs to be
    /// able to say which set of questions and answers a report was produced against even when the
    /// answer is "none of them".
    /// </remarks>
    public string ReviewDigest()
    {
        var lines = new List<string> { $"base={BaseMethodologyDigest}" };

        lines.AddRange(RequiredReviewIds.Select(id => $"required={id}"));
        lines.AddRange(_decisions.Select(decision => $"decision={decision.ReviewId}={decision.Digest()}"));

        return SemanticDigest.Of("shar-review-1-review@1", lines);
    }
}
