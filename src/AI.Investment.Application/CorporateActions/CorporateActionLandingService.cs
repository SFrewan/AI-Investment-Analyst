using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Application.CorporateActions;

/// <summary>
/// One corporate-action claim offered for landing, in the source's own terms.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two sources, and conflating them is the bug the identity declaration names.</strong>
/// <c>IdentifierSource</c> is whose identifier assertion the resolution relies on;
/// <c>SourceId</c> is the provenance of the event itself. The sealed declaration states the rule
/// directly: "A corporate action sourced eodhd-splits resolves its security against an identifier
/// assertion sourced eodhd-eod, and keeps eodhd-splits as its own provenance." They are distinct
/// registered datasets and this creates no alias between them.
/// </para>
/// <para>
/// Carries the source's identifier rather than a <see cref="SecurityId"/>, because resolving the two
/// is the landing's job and not the caller's. A caller that already knew the security would be
/// asserting the very thing the reference model exists to answer.
/// </remarks>
/// <param name="IdentifierKind">Which naming system the identifier belongs to.</param>
/// <param name="Identifier">The identifier exactly as the source states it.</param>
/// <param name="IdentifierSource">
/// The source of the IDENTIFIER ASSERTION to resolve against - not the provenance of the event.
/// </param>
/// <param name="SourceId">Who made the claim.</param>
/// <param name="SourceRecordId">Which of the source's records it came from.</param>
/// <param name="ActionType">The sealed wire kind.</param>
/// <param name="RatioNewSharesPerOldShare">For a split, the quotient the source stated.</param>
/// <param name="EffectiveDate">When it takes effect, as stated. Never inferred.</param>
/// <param name="AnnouncedDate">When announced, when stated.</param>
/// <param name="RecordDate">The holder-of-record date, when stated.</param>
/// <param name="PayableDate">When paid or delivered, when stated.</param>
/// <param name="EvidenceContentHash">The archived bytes this was read from.</param>
/// <param name="PublishedAtUtc">When the claim became knowable. The point-in-time key.</param>
public sealed record CorporateActionLandingRequest(
    SecurityIdentifierKind IdentifierKind,
    string Identifier,
    SourceId IdentifierSource,
    SourceId SourceId,
    string SourceRecordId,
    WireKind ActionType,
    decimal? RatioNewSharesPerOldShare,
    DateOnly? EffectiveDate,
    DateOnly? AnnouncedDate,
    DateOnly? RecordDate,
    DateOnly? PayableDate,
    ContentHash? EvidenceContentHash,
    DateTime PublishedAtUtc);

/// <summary>Audit parameters for a landing. Carries no credential and no payload.</summary>
internal sealed record CorporateActionLandingParameters(
    string Identifier,
    string SourceId,
    string SourceRecordId,
    string ActionType,
    string EffectiveDate) : IActionParameters
{
    public string Describe() =>
        $"land {ActionType} for '{Identifier}' effective {EffectiveDate} "
        + $"from {SourceId}/{SourceRecordId}";
}

/// <summary>
/// Lands corporate-action claims: resolve the security, validate the evidence, translate, and append
/// through the safety seam.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The order of the steps is the design.</strong> Identity first, because a claim that cannot
/// be attached to a security is not a claim about anything the platform can hold; then the sealed
/// evidence contract, which is reused rather than re-implemented; then translation; then the
/// duplicate and conflict checks; and only then the gateway. Every refusal happens before a proposal
/// is raised, so a claim that was never going to land does not consume an idempotency key.
/// </para>
/// <para>
/// <strong>There is no path from here to the database that skips the gateway.</strong> The append is
/// the effect the gateway invokes after the policy engine has permitted the proposal; the kill
/// switch, idempotency, audit and authorisation all sit inside that call. The store's write would be
/// refused by the persistence guard without the authorisation window the gateway opens.
/// </para>
/// <para>
/// <strong>Deterministic, and no AI participates.</strong> The classification is a constant action
/// type, the economics are "no financial effect", and the proposer is the platform. Nothing here
/// consults a model, and the policy decision is a function of the proposal.
/// </para>
/// </remarks>
public sealed class CorporateActionLandingService
{
    /// <summary>The action type every landing is classified as. Deterministic and constant.</summary>
    public const string LandingActionType = "corporate-action.land";

    private readonly SecurityResolver _resolver;
    private readonly ICorporateActionStore _store;
    private readonly IActionGateway _gateway;
    private readonly ICorrelationContext _correlation;
    private readonly IClock _clock;

    public CorporateActionLandingService(
        SecurityResolver resolver,
        ICorporateActionStore store,
        IActionGateway gateway,
        ICorrelationContext correlation,
        IClock clock)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _correlation = correlation ?? throw new ArgumentNullException(nameof(correlation));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Lands one claim, or refuses it with a reason.</summary>
    public async Task<CorporateActionLandingResult> LandAsync(
        CorporateActionLandingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _clock.UtcNow;

        // ---- 1. identity, as at the instant the claim became knowable -----------------------
        //
        // Resolved as at PublishedAtUtc rather than "now": which security a vendor symbol denoted
        // is itself a historical question, and a symbol recycled to another issuer since would
        // otherwise attach a 2021 split to the wrong instrument.
        var resolution = await _resolver
            .ResolveAsync(
                request.IdentifierKind,
                request.Identifier,
                request.IdentifierSource,
                request.PublishedAtUtc,
                cancellationToken)
            .ConfigureAwait(false);

        if (resolution.IsAmbiguous)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.IdentityAmbiguous,
                $"'{request.Identifier}' resolved to {resolution.Candidates.Count} securities as at "
                + $"{request.PublishedAtUtc:O}. Refused rather than guessed.");
        }

        if (!resolution.IsResolved || resolution.SecurityId is not { } resolvedId)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.IdentityUnresolved,
                $"'{request.Identifier}' ({request.IdentifierKind}, {request.IdentifierSource}) resolved to "
                + $"no security as at {request.PublishedAtUtc:O}: {resolution.Failure}. A corporate "
                + "action is never attached to a symbol, and no security is created here.");
        }

        var securityId = resolvedId;

        // ---- 2. the sealed evidence contract, reused ----------------------------------------
        var candidate = new CorporateActionCandidate(
            securityId,
            request.ActionType,
            request.RatioNewSharesPerOldShare,
            request.AnnouncedDate,
            request.EffectiveDate,
            request.RecordDate,
            request.PayableDate,
            request.SourceId,
            request.EvidenceContentHash);

        var verdict = CorporateActionCandidateRule.Validate(candidate);

        if (!verdict.IsAccepted)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidEvidence,
                "The sealed corporate-action contract refused this candidate: "
                + string.Join(", ", verdict.Refusals));
        }

        // ---- 3. candidate -> entity ---------------------------------------------------------
        var translated = CorporateActionTranslation.Translate(
            candidate,
            request.SourceRecordId,
            request.PublishedAtUtc,
            now);

        if (!translated.IsAccepted || translated.Action is null)
        {
            return translated;
        }

        var action = translated.Action;

        // ---- 4. already held? ---------------------------------------------------------------
        var existing = await _store
            .FindByFingerprintAsync(action.DeduplicationFingerprint, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.Duplicate,
                null,
                existing.Id,
                "The platform already holds this exact claim from this source. Nothing was written.");
        }

        // ---- 5. the same source record, saying something else --------------------------------
        var sameRecord = await _store
            .FindBySourceRecordAsync(securityId, request.SourceId, request.SourceRecordId, cancellationToken)
            .ConfigureAwait(false);

        // A conflict unless the new claim explicitly names the held one as its predecessor: a source
        // restating its own record is a correction, and a correction says so.
        var conflicting = sameRecord.FirstOrDefault(held => action.SupersedesId != held.Id);

        if (conflicting is not null)
        {
            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.SourceConflict,
                null,
                conflicting.Id,
                $"{request.SourceId}/{request.SourceRecordId} already landed for this security with "
                + "different content. A source restating its own record is a correction and must "
                + "name what it supersedes; it is never an overwrite and never silent coexistence.");
        }

        // ---- 6. the seam --------------------------------------------------------------------
        var parameters = new CorporateActionLandingParameters(
            request.Identifier,
            request.SourceId.Value,
            request.SourceRecordId,
            action.Type.ToString(),
            action.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var proposal = ActionProposal.Create(
            _correlation.Current,
            Capability.ReferenceDataManagement,
            ActionType.Create(LandingActionType),
            ActionTarget.Create("Security", securityId.ToString()),
            parameters,
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service(nameof(CorporateActionLandingService)),

            // The fingerprint IS the idempotency key: the same claim proposed twice is the same
            // action, so the seam suppresses the second before the effect runs.
            idempotencyKey: "corporate-action:" + action.DeduplicationFingerprint,
            now);

        var outcome = await _gateway
            .DispatchAsync(
                proposal,
                async ct =>
                {
                    await _store.AppendAsync(action, ct).ConfigureAwait(false);
                    return action;
                },
                cancellationToken)
            .ConfigureAwait(false);

        return Interpret(outcome, action);
    }

    private static CorporateActionLandingResult Interpret(
        ActionOutcome<CorporateAction> outcome,
        CorporateAction action)
    {
        if (outcome.WasExecuted)
        {
            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.Accepted,
                action,
                null,
                $"{action.Type} for {action.SecurityId} effective "
                + $"{action.EffectiveDate:yyyy-MM-dd}.");
        }

        if (outcome.Status == ActionOutcomeStatus.DuplicateSuppressed)
        {
            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.Duplicate,
                null,
                null,
                "The seam suppressed this landing as a duplicate: " + outcome.Reason);
        }

        // The kill switch surfaces as a denial with its own reason. Reported as its own outcome
        // because "the platform is stopped" and "policy refused this action" are different facts to
        // an operator reading the audit trail, even though the seam denies both the same way.
        var isKillSwitch = outcome.Reason.Contains("kill switch", StringComparison.OrdinalIgnoreCase)
            || outcome.Reason.Contains("kill-switch", StringComparison.OrdinalIgnoreCase);

        return CorporateActionLandingResult.Refused(
            isKillSwitch
                ? CorporateActionLandingOutcome.KillSwitch
                : CorporateActionLandingOutcome.DeniedByPolicy,
            outcome.Reason);
    }
}
