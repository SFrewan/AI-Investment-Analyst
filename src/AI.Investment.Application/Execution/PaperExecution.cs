using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Application.Execution;

/// <summary>What a paper venue did with one submission or one later snapshot.</summary>
public enum PaperVenueOutcomeKind
{
    Unknown = 0,

    /// <summary>The fill policy ran; its attempt says whether anything filled.</summary>
    Attempted = 1,

    /// <summary>The venue refused the order.</summary>
    Rejected = 2,

    /// <summary>The outcome is unknown. Never retried by the caller.</summary>
    Ambiguous = 3,
}

public sealed record PaperVenueOutcome(PaperVenueOutcomeKind Kind, PaperFillAttempt? Attempt, string Reason);

/// <summary>
/// Where a paper order is simulated. Every implementation in the solution is simulated and reaches no
/// network; an architecture rule says so.
/// </summary>
public interface IPaperVenue
{
    string VenueId { get; }

    bool IsSimulated { get; }

    PaperVenueOutcome Execute(PaperOrder order, PaperMarketSnapshot snapshot, PaperFillPolicyV1 policy, DateTime nowUtc);
}

/// <summary>The paper path's runtime switch. The default is Disabled, and Live is never honoured.</summary>
public sealed class PaperExecutionOptions
{
    public const string SectionName = "PaperExecution";

    public ExecutionMode Mode { get; init; } = ExecutionMode.Disabled;
}

/// <summary>One request to place a paper order. Every input is supplied; nothing is fetched.</summary>
public sealed record PaperOrderRequest(
    ActionProposal Proposal,
    PolicyDecision PolicyDecision,
    SecurityId SecurityId,
    string? DisplayInstrument,
    RiskSide Side,
    decimal Quantity,
    PaperOrderType OrderType,
    Money? LimitPrice,
    PaperTimeInForce TimeInForce,
    string IdempotencyKey,
    OpportunityId OpportunityId,
    PaperMarketSnapshot Snapshot,
    decimal? AverageDailyVolume,
    string? Sector,
    StrategyRiskInput? Strategy = null);

public enum PaperSubmissionStatus
{
    Unknown = 0,

    /// <summary>An order was created and submitted.</summary>
    Submitted = 1,

    /// <summary>The same idempotency key and request: the existing order is returned and nothing is repeated.</summary>
    Duplicate = 2,

    /// <summary>Refused before any order existed.</summary>
    Refused = 3,
}

public sealed record PaperSubmission(PaperSubmissionStatus Status, PaperRefusalCode Refusal, PaperOrder? Order, RiskAssessment? Risk);

/// <summary>
/// The paper execution path (master architecture §11.1 PAPER, §21 stage S):
/// mode → idempotency → kill switch → Shari'ah eligibility → policy decision → RK-1 risk assessment →
/// account state and books → order intent → simulated venue → fills on the existing ledger and position events.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here reaches a database, a network or a broker.</strong> The account is an in-memory
/// aggregate over the existing books; the venue is simulated; persistence is a later, governed step.
/// </para>
/// <para>
/// <strong>Every refusal happens before an order exists.</strong> A risk assessment that is Refused or
/// NotEvaluable creates no intent. Risk acceptance is not Shari'ah eligibility: the eligibility gate is a
/// separate, earlier check, and in production it blocks every security.
/// </para>
/// </remarks>
public sealed class PaperExecutionService
{
    private readonly PaperExecutionOptions _options;
    private readonly IKillSwitch _killSwitch;
    private readonly IPaperExecutionEligibility _eligibility;
    private readonly IPaperVenue _venue;
    private readonly IClock _clock;

    public PaperExecutionService(PaperExecutionOptions options, IKillSwitch killSwitch, IPaperExecutionEligibility eligibility, IPaperVenue venue, IClock clock)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _killSwitch = killSwitch ?? throw new ArgumentNullException(nameof(killSwitch));
        _eligibility = eligibility ?? throw new ArgumentNullException(nameof(eligibility));
        _venue = venue ?? throw new ArgumentNullException(nameof(venue));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public ExecutionMode Mode => _options.Mode;

    public async Task<PaperSubmission> SubmitAsync(PaperAccount account, PaperOrderRequest request, RiskPolicy riskPolicy, PaperFillPolicyV1 fillPolicy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(riskPolicy);
        ArgumentNullException.ThrowIfNull(fillPolicy);

        var now = _clock.UtcNow;
        var subject = request.IdempotencyKey;

        // 1. Mode. Shadow has no execution surface; Live does not exist.
        var modeRefusal = _options.Mode switch
        {
            ExecutionMode.Paper => PaperRefusalCode.None,
            ExecutionMode.Shadow => PaperRefusalCode.ShadowHasNoExecutionSurface,
            ExecutionMode.Live => PaperRefusalCode.LiveModeUnavailable,
            _ => PaperRefusalCode.ExecutionDisabled,
        };

        if (modeRefusal != PaperRefusalCode.None)
        {
            return Refused(modeRefusal, null);
        }

        // 2. Idempotency, before anything is re-evaluated: a duplicate repeats nothing, a conflict is refused.
        var fingerprint = OrderIntent.Fingerprint(request.Proposal.ProposalId, request.SecurityId, request.Side, request.Quantity,
            request.OrderType, request.LimitPrice, request.TimeInForce, request.Strategy?.Strategy.StrategyId);
        var idempotency = account.CheckIdempotency(request.IdempotencyKey, fingerprint);

        if (idempotency.Duplicate)
        {
            return new PaperSubmission(PaperSubmissionStatus.Duplicate, PaperRefusalCode.None, idempotency.Order, null);
        }

        if (idempotency.Refusal == PaperRefusalCode.IdempotencyConflict)
        {
            account.RecordDecision(PaperAuditKind.IntentRefused, now, subject, PaperRefusalCode.IdempotencyConflict.ToString());

            return Refused(PaperRefusalCode.IdempotencyConflict, null);
        }

        // 3. Kill switch. Unknown is engaged.
        var killSwitch = await _killSwitch.ReadAsync(request.Proposal.Capability, cancellationToken).ConfigureAwait(false);

        if (killSwitch != KillSwitchState.Disengaged)
        {
            account.RecordDecision(PaperAuditKind.IntentRefused, now, subject, PaperRefusalCode.KillSwitchEngaged + " (" + killSwitch + ")");

            return Refused(PaperRefusalCode.KillSwitchEngaged, null);
        }

        // 4. Shari'ah execution eligibility - never inferred from risk, research or ranking.
        var eligibility = _eligibility.Evaluate(request.SecurityId);
        account.RecordDecision(PaperAuditKind.EligibilityChecked, now, subject, eligibility.Basis + ": " + (eligibility.Eligible ? "eligible" : "blocked"));

        if (!eligibility.Eligible)
        {
            return Refused(PaperRefusalCode.ShariahExecutionEligibilityUnresolved, null);
        }

        // 5. Policy: a decision for this proposal that permits execution.
        if (request.PolicyDecision.ProposalId != request.Proposal.ProposalId || !request.PolicyDecision.PermitsExecution)
        {
            account.RecordDecision(PaperAuditKind.PolicyChecked, now, subject, "not permitted: " + request.PolicyDecision.Outcome);

            return Refused(PaperRefusalCode.PolicyNotPermitted, null);
        }

        account.RecordDecision(PaperAuditKind.PolicyChecked, now, subject, "permitted: decision " + request.PolicyDecision.DecisionId.ToString("D"));

        // 6. RK-1 deterministic risk, over the account's own book and the request's snapshot.
        var risk = RiskAssessor.Assess(
            new RiskAssessmentRequest(
                request.Proposal, request.SecurityId, request.Side, request.Quantity, request.Snapshot.ReferencePrice,
                request.Snapshot.ObservedAtUtc, request.AverageDailyVolume, request.Sector,
                account.RiskSnapshot(now, request.Sector is null ? null : new Dictionary<SecurityId, string> { [request.SecurityId] = request.Sector }),
                request.Strategy),
            riskPolicy,
            now);

        account.RecordDecision(PaperAuditKind.RiskAssessed, now, subject,
            risk.Decision + "|assessment=" + risk.AssessmentId.ToString("D") + "|policyDigest=" + risk.PolicyDigest + "|digest=" + risk.Digest());

        if (risk.Decision != RiskDecision.Accepted)
        {
            return Refused(risk.Decision == RiskDecision.Refused ? PaperRefusalCode.RiskRefused : PaperRefusalCode.RiskNotEvaluable, risk);
        }

        // 7. Account state and books, then the intent.
        var intent = OrderIntent.Create(account.AccountId, request.Proposal.ProposalId, request.SecurityId, request.DisplayInstrument, request.Side,
            request.Quantity, request.OrderType, request.LimitPrice, request.TimeInForce, now, risk.AssessmentId, request.PolicyDecision.DecisionId,
            request.IdempotencyKey, ExecutionMode.Paper, request.OpportunityId, request.Strategy?.Strategy.StrategyId);

        var reservation = request.LimitPrice ?? fillPolicy.ExecutionPrice(request.Snapshot.ReferencePrice, request.Side);
        var admission = account.Admit(intent, reservation, killSwitchEngaged: false, now);

        if (!admission.Admitted)
        {
            return Refused(admission.Refusal, risk);
        }

        // 8. The simulated venue. An ambiguous outcome is never retried.
        var order = admission.Order!;
        account.Submit(order, now);
        Apply(account, order, _venue.Execute(order, request.Snapshot, fillPolicy, now), now);

        return new PaperSubmission(PaperSubmissionStatus.Submitted, PaperRefusalCode.None, order, risk);
    }

    /// <summary>A later snapshot for an open order: a further fill attempt, never a new order.</summary>
    public void OnSnapshot(PaperAccount account, PaperOrder order, PaperMarketSnapshot snapshot, PaperFillPolicyV1 fillPolicy)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(order);

        var now = _clock.UtcNow;
        account.ExpireDue(now);

        if (order.IsOpen)
        {
            Apply(account, order, _venue.Execute(order, snapshot, fillPolicy, now), now);
        }
    }

    private static void Apply(PaperAccount account, PaperOrder order, PaperVenueOutcome outcome, DateTime now)
    {
        switch (outcome.Kind)
        {
            case PaperVenueOutcomeKind.Attempted when outcome.Attempt is { } attempt:
                account.ApplyAttempt(order, attempt, now);
                break;

            case PaperVenueOutcomeKind.Ambiguous:
                account.RecordDecision(PaperAuditKind.VenueOutcome, now, order.Intent.OrderIntentId.ToString("D"), "Ambiguous: " + outcome.Reason);
                account.MarkAmbiguous(order, now, "venue outcome unknown: " + outcome.Reason);
                break;

            default:
                account.RecordDecision(PaperAuditKind.VenueOutcome, now, order.Intent.OrderIntentId.ToString("D"), "Rejected: " + outcome.Reason);
                account.Reject(order, now, "venue rejected: " + outcome.Reason);
                break;
        }
    }

    private static PaperSubmission Refused(PaperRefusalCode code, RiskAssessment? risk) => new(PaperSubmissionStatus.Refused, code, null, risk);
}
