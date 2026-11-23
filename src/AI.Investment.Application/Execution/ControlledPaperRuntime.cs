using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Application.Execution;

/// <summary>
/// PAPER-ENABLEMENT-1: how the paper runtime writer is configured. Built by Infrastructure only after the environment
/// guard has passed; everywhere else <see cref="Mode"/> is Disabled and the runtime writes nothing.
/// </summary>
public sealed class ControlledPaperRuntimeOptions
{
    /// <summary>Paper only in a ControlledPaperEnvironment whose guard passed; Disabled otherwise. Live is never honoured.</summary>
    public ExecutionMode Mode { get; init; } = ExecutionMode.Disabled;

    public string AccountId { get; init; } = string.Empty;

    public Currency Currency { get; init; } = Currency.Create("USD");

    /// <summary>Simulation-only capital, posted once by <see cref="ControlledPaperRuntime.BootstrapAsync"/>.</summary>
    public decimal InitialFunding { get; init; }

    public RiskPolicy? RiskPolicy { get; init; }

    public PaperFillPolicyV1? FillPolicy { get; init; }

    /// <summary>
    /// PAPER-REAL-READINESS-1: the registered strategies. When set - as the shipping composition always sets it - every new
    /// order must name an enabled, paper-eligible strategy and passes that strategy's own risk limits as well as the
    /// account's. Null only where options are built by hand without a registry (the legacy, strategy-less path).
    /// </summary>
    public PaperStrategyRegistry? Strategies { get; init; }
}

/// <summary>
/// PAPER-REAL-READINESS-1: a strategy's exposure inside an account, measured from every persisted order that carries the
/// strategy (not only the records a bounded account holds in memory).
/// </summary>
public interface IPaperStrategyExposureSource
{
    Task<StrategyExposure> ReadAsync(string accountId, StrategyId strategyId, Currency currency, DateTime dayUtc, CancellationToken cancellationToken = default);
}

/// <summary>Deterministic, local market snapshots, addressed by their declared sequence. Nothing is fetched.</summary>
public interface IControlledPaperMarketData
{
    /// <summary>The snapshot declared under <paramref name="sequence"/>, or null.</summary>
    PaperMarketSnapshot? Snapshot(long sequence);
}

/// <summary>One controlled order request. SecurityId is the identity; <see cref="DisplayInstrument"/> is a label.</summary>
public sealed record ControlledPaperOrderCommand(
    string IdempotencyKey,
    SecurityId SecurityId,
    string? DisplayInstrument,
    RiskSide Side,
    decimal Quantity,
    long SnapshotSequence,
    DateTime AtUtc,
    StrategyId? StrategyId = null);

public enum ControlledPaperOutcome
{
    Unknown = 0,

    /// <summary>The operation changed the account and the change was persisted.</summary>
    Persisted = 1,

    /// <summary>Nothing needed doing (the account is already funded; the identical request was already placed).</summary>
    NoChange = 2,

    /// <summary>Refused. A refusal permitted by policy is persisted as an audit record; one the policy denied writes nothing.</summary>
    Refused = 3,
}

public sealed record ControlledPaperResult(
    ControlledPaperOutcome Outcome,
    PaperRefusalCode Refusal,
    string Detail,
    PaperOrder? Order = null,
    RiskAssessment? Risk = null,
    ReconciliationResult? Reconciliation = null);

/// <summary>
/// PAPER-ENABLEMENT-1: the paper runtime writer - the narrow, controlled operator boundary through which a paper
/// account is created, funded and traded, and the only shipping code that persists paper state.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every write is a governed action.</strong> Each operation is an <see cref="ActionProposal"/> under
/// <see cref="Capability.SimulatedExecution"/>, evaluated by the policy engine; only a decision that permits execution
/// opens the write-authorization window, and the window closes when the save returns. A denied decision - the kill
/// switch, an undefined or disabled capability - writes nothing at all.
/// </para>
/// <para>
/// <strong>Orders take the existing paper path.</strong> <see cref="PaperExecutionService"/> runs mode, idempotency, kill
/// switch, eligibility, policy, RK-1 risk, account state and the simulated venue, with a clock fixed to the command's
/// time, so the same commands produce the same books.
/// </para>
/// <para>
/// <strong>No autonomy.</strong> Nothing here runs by itself: there is no loop, timer or hosted service. An operation
/// happens only when a caller asks for it.
/// </para>
/// </remarks>
public sealed class ControlledPaperRuntime
{
    public static readonly ActionType FundType = ActionType.Create("paper.controlled.fund");
    public static readonly ActionType OrderType = ActionType.Create("paper.controlled.order");
    public static readonly ActionType AdvanceType = ActionType.Create("paper.controlled.advance");
    public static readonly ActionType ReconcileType = ActionType.Create("paper.controlled.reconcile");
    public static readonly ActionType ResolveType = ActionType.Create("paper.controlled.resolve-reconciliation");
    public static readonly ActionType StateType = ActionType.Create("paper.controlled.change-state");
    public static readonly ActionType RedeliverType = ActionType.Create("paper.controlled.redeliver-fill");

    private readonly ControlledPaperRuntimeOptions _options;
    private readonly IPaperAccountStore _store;
    private readonly IWriteAuthorization _authorization;
    private readonly IPolicyEngine _policy;
    private readonly IPolicyContextProvider _policyContext;
    private readonly IKillSwitch _killSwitch;
    private readonly IPaperExecutionEligibility _eligibility;
    private readonly IPaperVenue _venue;
    private readonly IControlledPaperMarketData _market;
    private readonly IPaperStrategyExposureSource? _strategyExposure;

    public ControlledPaperRuntime(
        ControlledPaperRuntimeOptions options,
        IPaperAccountStore store,
        IWriteAuthorization authorization,
        IPolicyEngine policy,
        IPolicyContextProvider policyContext,
        IKillSwitch killSwitch,
        IPaperExecutionEligibility eligibility,
        IPaperVenue venue,
        IControlledPaperMarketData market,
        IPaperStrategyExposureSource? strategyExposure = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _policyContext = policyContext ?? throw new ArgumentNullException(nameof(policyContext));
        _killSwitch = killSwitch ?? throw new ArgumentNullException(nameof(killSwitch));
        _eligibility = eligibility ?? throw new ArgumentNullException(nameof(eligibility));
        _venue = venue ?? throw new ArgumentNullException(nameof(venue));
        _market = market ?? throw new ArgumentNullException(nameof(market));
        _strategyExposure = strategyExposure;
    }

    public ExecutionMode Mode => _options.Mode == ExecutionMode.Paper ? ExecutionMode.Paper : ExecutionMode.Disabled;

    public string AccountId => _options.AccountId;

    /// <summary>The persisted account, or null. Reading writes nothing.</summary>
    public Task<PaperAccount?> LoadAsync(CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(_options.AccountId) ? Task.FromResult<PaperAccount?>(null) : _store.LoadAsync(_options.AccountId, cancellationToken);

    /// <summary>
    /// Creates the account and posts its one InitialFunding, idempotently: an account that exists is never funded again,
    /// so a restart - or a second call - changes nothing.
    /// </summary>
    public async Task<ControlledPaperResult> BootstrapAsync(DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        try
        {
            if (await LoadAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                return new(ControlledPaperOutcome.NoChange, PaperRefusalCode.None, "the account exists and is already funded; nothing is posted again");
            }
        }
        catch (PaperAccountUnavailableException e)
        {
            return Unavailable(e);
        }

        if (_options.InitialFunding <= 0m)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "no positive initial funding is configured");
        }

        var amount = Money.Create(_options.InitialFunding, _options.Currency);
        var decision = await DecideAsync(FundType, "fund:" + _options.AccountId, ActionEconomics.NoFinancialEffect(_options.Currency), atUtc, cancellationToken).ConfigureAwait(false);

        if (decision.Outcome != PolicyOutcome.Execute)
        {
            return Denied(decision);
        }

        var account = new PaperAccount(_options.AccountId, _options.Currency);
        account.Fund(amount, atUtc);

        return await SaveAsync(account, decision, null, "funded " + amount, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Places one paper order through the full paper path, then persists the account and the RK-1 assessment.</summary>
    public async Task<ControlledPaperResult> SubmitAsync(ControlledPaperOrderCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var (account, refused) = await LoadWritableAsync(cancellationToken).ConfigureAwait(false);

        if (refused is not null)
        {
            return refused;
        }

        if (account is null)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "the account has not been bootstrapped");
        }

        // Command-level idempotency: the same key with the same order semantics is the request already placed, whatever
        // proposal carried it then. A different request under the same key goes on to the paper path, which refuses it as
        // an idempotency conflict and audits the refusal.
        if (account.FindByIdempotencyKey(command.IdempotencyKey) is { } existing
            && existing.Intent.SecurityId == command.SecurityId && existing.Intent.Side == command.Side && existing.Intent.Quantity == command.Quantity
            && existing.Intent.OrderType == PaperOrderType.Market && existing.Intent.TimeInForce == PaperTimeInForce.Day
            && existing.Intent.StrategyId == command.StrategyId)
        {
            return new(ControlledPaperOutcome.NoChange, PaperRefusalCode.None, "the identical request was already placed; nothing is repeated", existing);
        }

        if (_market.Snapshot(command.SnapshotSequence) is not { } snapshot || snapshot.SecurityId != command.SecurityId)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "no declared market snapshot " + command.SnapshotSequence + " for this security");
        }

        // PAPER-REAL-READINESS-1: the strategy gate. Resolved by StrategyId only, then measured; refused before anything is written.
        StrategyRiskInput? strategy = null;

        if (_options.Strategies is { } registry)
        {
            var resolution = registry.Resolve(command.StrategyId);

            if (!resolution.Accepted)
            {
                return new(ControlledPaperOutcome.Refused, StrategyRefusal(resolution.Status), "strategy " + (command.StrategyId?.ToString() ?? "(none)") + ": " + resolution.Status + "; nothing was written");
            }

            if (_strategyExposure is null)
            {
                return new(ControlledPaperOutcome.Refused, PaperRefusalCode.StrategyExposureUnavailable, "no strategy exposure source is composed; strategy risk is not evaluable");
            }

            try
            {
                strategy = new StrategyRiskInput(resolution.Strategy!,
                    await _strategyExposure.ReadAsync(account.AccountId, resolution.Strategy!.StrategyId, _options.Currency, command.AtUtc.Date, cancellationToken).ConfigureAwait(false));
            }
            catch (PaperAccountUnavailableException e)
            {
                return Unavailable(e);
            }
        }
        else if (command.StrategyId is not null)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.StrategyUnknown, "no strategy registry is composed, so no strategy can be resolved; nothing was written");
        }

        var exposure = snapshot.ReferencePrice.MultiplyBy(command.Quantity).Abs();
        // RK-1: an order proposal targets the security itself, by SecurityId - never a ticker, never the account.
        var proposal = Proposal(OrderType, command.IdempotencyKey, ActionEconomics.Create(Money.Zero(_options.Currency), exposure, ReversibilityClass.ReversibleWithCost), command.AtUtc,
            ActionTarget.Create("Security", RiskPortfolioSnapshot.Key(command.SecurityId)));
        var context = await _policyContext.GetAsync(cancellationToken).ConfigureAwait(false);
        var decision = _policy.Evaluate(proposal, context, command.AtUtc);

        var service = new PaperExecutionService(new PaperExecutionOptions { Mode = ExecutionMode.Paper }, _killSwitch, _eligibility, _venue, new FixedClock(command.AtUtc));
        var request = new PaperOrderRequest(proposal, decision, command.SecurityId, command.DisplayInstrument, command.Side, command.Quantity,
            PaperOrderType.Market, null, PaperTimeInForce.Day, command.IdempotencyKey, OpportunityFor(command.IdempotencyKey), snapshot, null, null, strategy);

        var submission = await service.SubmitAsync(account, request, RiskPolicy(), FillPolicy(), cancellationToken).ConfigureAwait(false);

        if (submission.Status == PaperSubmissionStatus.Duplicate)
        {
            return new(ControlledPaperOutcome.NoChange, PaperRefusalCode.None, "the identical request was already placed; nothing is repeated", submission.Order);
        }

        // A denied decision opens no window: the refusal is returned and nothing - not even its audit - is written.
        if (decision.Outcome != PolicyOutcome.Execute)
        {
            return new(ControlledPaperOutcome.Refused, submission.Refusal == PaperRefusalCode.None ? PaperRefusalCode.PolicyNotPermitted : submission.Refusal,
                "policy " + decision.Outcome + ": " + decision.Reason + "; nothing was written");
        }

        var saved = await SaveAsync(account, decision, submission.Risk, submission.Status.ToString(), cancellationToken).ConfigureAwait(false);

        // PAPER-SOAK-1: the order is reported only when it was persisted. A refused save (for example PrecisionExceeded)
        // committed nothing, so no order exists to report.
        return submission.Status == PaperSubmissionStatus.Submitted
            ? saved.Outcome == ControlledPaperOutcome.Persisted ? saved with { Order = submission.Order, Risk = submission.Risk } : saved
            : saved.Outcome == ControlledPaperOutcome.Persisted
                ? new(ControlledPaperOutcome.Refused, submission.Refusal, "refused and audited: " + submission.Refusal + RiskDetail(submission.Risk), null, submission.Risk)
                : saved;
    }

    /// <summary>A later declared snapshot for an open order: a further fill attempt, never a new order.</summary>
    public async Task<ControlledPaperResult> AdvanceAsync(string idempotencyKey, long snapshotSequence, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var (account, refused) = await LoadWritableAsync(cancellationToken).ConfigureAwait(false);

        if (refused is not null)
        {
            return refused;
        }

        var order = account?.FindByIdempotencyKey(idempotencyKey);

        if (account is null || order is null)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "no order with this idempotency key");
        }

        if (!order.IsOpen)
        {
            return new(ControlledPaperOutcome.NoChange, PaperRefusalCode.None, "the order is " + order.State + "; nothing to advance", order);
        }

        if (_market.Snapshot(snapshotSequence) is not { } snapshot || snapshot.SecurityId != order.Intent.SecurityId)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "no declared market snapshot " + snapshotSequence + " for this order's security");
        }

        var decision = await DecideAsync(AdvanceType, "advance:" + idempotencyKey + ":" + snapshotSequence, ActionEconomics.NoFinancialEffect(_options.Currency), atUtc, cancellationToken).ConfigureAwait(false);

        if (decision.Outcome != PolicyOutcome.Execute)
        {
            return Denied(decision);
        }

        var service = new PaperExecutionService(new PaperExecutionOptions { Mode = ExecutionMode.Paper }, _killSwitch, _eligibility, _venue, new FixedClock(atUtc));
        service.OnSnapshot(account, order, snapshot, FillPolicy());

        return (await SaveAsync(account, decision, null, "advanced", cancellationToken).ConfigureAwait(false)) with { Order = account.Find(order.Intent.OrderIntentId) };
    }

    /// <summary>Records a reconciliation against an external statement. A mismatch marks the account; nothing is corrected.</summary>
    public Task<ControlledPaperResult> ReconcileAsync(ExternalStatement statement, DateTime atUtc, CancellationToken cancellationToken = default) =>
        MutateAsync(ReconcileType, "reconcile:" + atUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), atUtc,
            account => account.Reconcile(statement, atUtc), cancellationToken);

    /// <summary>The explicit operator resolution of an outstanding reconciliation; only a fully matching statement resolves it.</summary>
    public Task<ControlledPaperResult> ResolveReconciliationAsync(ExternalStatement statement, DateTime atUtc, string reason, CancellationToken cancellationToken = default) =>
        MutateAsync(ResolveType, "resolve:" + atUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), atUtc,
            account => account.ResolveReconciliation(statement, atUtc, reason), cancellationToken);

    /// <summary>Normal, NoNewPositions, CloseOnly or Killed - recorded in the account's audit.</summary>
    public Task<ControlledPaperResult> ChangeStateAsync(AccountExecutionState state, DateTime atUtc, string reason, CancellationToken cancellationToken = default) =>
        MutateAsync(StateType, "state:" + state + ":" + atUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), atUtc,
            account =>
            {
                account.ChangeState(state, atUtc, reason);

                return null;
            },
            cancellationToken);

    /// <summary>
    /// A venue reporting a fill it already reported. The account ignores it (no cash, position, P&amp;L or quantity change)
    /// and records that it did; no fill row is written.
    /// </summary>
    public async Task<ControlledPaperResult> RedeliverFillAsync(string fillId, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var (account, refused) = await LoadWritableAsync(cancellationToken).ConfigureAwait(false);

        if (refused is not null)
        {
            return refused;
        }

        // PAPER-HARDENING-1B: found wherever it is - in memory, or in the persisted history before the snapshot.
        var fill = string.IsNullOrWhiteSpace(fillId) ? null : account?.FindFill(fillId);

        if (account is null || fill is null)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "no such fill");
        }

        var decision = await DecideAsync(RedeliverType, "redeliver:" + fillId + ":" + atUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ActionEconomics.NoFinancialEffect(_options.Currency), atUtc, cancellationToken).ConfigureAwait(false);

        if (decision.Outcome != PolicyOutcome.Execute)
        {
            return Denied(decision);
        }

        var applied = account.ApplyFill(fill);

        return (await SaveAsync(account, decision, null, applied ? "applied" : "duplicate ignored", cancellationToken).ConfigureAwait(false)) with
        {
            Detail = applied ? "applied" : "duplicate ignored",
        };
    }

    // ---- shared ----------------------------------------------------------------------------------------------

    private async Task<ControlledPaperResult> MutateAsync(ActionType type, string key, DateTime atUtc, Func<PaperAccount, ReconciliationResult?> change, CancellationToken cancellationToken)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var (account, refused) = await LoadWritableAsync(cancellationToken).ConfigureAwait(false);

        if (refused is not null)
        {
            return refused;
        }

        if (account is null)
        {
            return new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, "the account has not been bootstrapped");
        }

        var decision = await DecideAsync(type, key, ActionEconomics.NoFinancialEffect(_options.Currency), atUtc, cancellationToken).ConfigureAwait(false);

        if (decision.Outcome != PolicyOutcome.Execute)
        {
            return Denied(decision);
        }

        var result = change(account);

        return (await SaveAsync(account, decision, null, type.Value, cancellationToken).ConfigureAwait(false)) with { Reconciliation = result };
    }

    private async Task<ControlledPaperResult> SaveAsync(PaperAccount account, PolicyDecision decision, RiskAssessment? risk, string detail, CancellationToken cancellationToken)
    {
        using (_authorization.Authorize(decision))
        {
            // PAPER-HARDENING-1A: the account and its RK-1 assessment are one unit of work - one transaction. A refused save
            // (for instance PrecisionExceeded) or any failure before the commit leaves neither; a commit leaves both. Before
            // this stage the assessment followed in a second transaction, and an interruption between the two left the
            // account's audit naming an assessment the read model did not hold (PAPER-SOAK-1 F3).
            var saved = await _store.SaveAsync(account, risk is null ? null : new RecordedRiskAssessment(risk, null), cancellationToken).ConfigureAwait(false);

            return saved.Outcome switch
            {
                PaperSaveOutcome.Saved => new(ControlledPaperOutcome.Persisted, PaperRefusalCode.None, detail),
                PaperSaveOutcome.NothingToSave => new(ControlledPaperOutcome.NoChange, PaperRefusalCode.None, saved.Detail),
                PaperSaveOutcome.IdempotencyConflict => new(ControlledPaperOutcome.Refused, PaperRefusalCode.IdempotencyConflict, saved.Detail),
                PaperSaveOutcome.RequiresDigestTransition => new(ControlledPaperOutcome.Refused, PaperRefusalCode.AccountRequiresDigestTransition, saved.Detail),
                _ => new(ControlledPaperOutcome.Refused, PaperRefusalCode.InvalidRequest, saved.Outcome + ": " + saved.Detail),
            };
        }
    }

    private async Task<PolicyDecision> DecideAsync(ActionType type, string key, ActionEconomics economics, DateTime atUtc, CancellationToken cancellationToken)
    {
        var context = await _policyContext.GetAsync(cancellationToken).ConfigureAwait(false);

        return _policy.Evaluate(Proposal(type, key, economics, atUtc), context, atUtc);
    }

    private ActionProposal Proposal(ActionType type, string key, ActionEconomics economics, DateTime atUtc, ActionTarget? target = null) =>
        ActionProposal.Create(
            CorrelationId.New(),
            Capability.SimulatedExecution,
            type,
            target ?? ActionTarget.Create("PaperAccount", _options.AccountId),
            new ControlledPaperParameters(type.Value + " " + key),
            economics,
            ProposedBy.Service("controlled-paper-runtime", "1"),
            key,
            atUtc);

    /// <summary>
    /// PAPER-HARDENING-1B: the account for a write. An @1 account is read-only under this runtime until its operator
    /// transition; an @2 account that cannot be loaded safely (no valid snapshot, inconsistent tail, oversized tail) refuses
    /// every write until the operator acts. Neither case writes anything.
    /// </summary>
    private async Task<(PaperAccount? Account, ControlledPaperResult? Refused)> LoadWritableAsync(CancellationToken cancellationToken)
    {
        try
        {
            var account = await LoadAsync(cancellationToken).ConfigureAwait(false);

            return account is { DigestVersion: 1 }
                ? (null, new(ControlledPaperOutcome.Refused, PaperRefusalCode.AccountRequiresDigestTransition,
                    PaperAccount.RequiresDigestTransitionCode + ": the account is on the @1 digests and is read-only until the operator transition; nothing was written"))
                : (account, null);
        }
        catch (PaperAccountUnavailableException e)
        {
            return (null, Unavailable(e));
        }
    }

    private static ControlledPaperResult Unavailable(PaperAccountUnavailableException e) =>
        new(ControlledPaperOutcome.Refused, PaperRefusalCode.AccountHistoryUnavailable, e.Status + ": " + e.Message + "; nothing was written");

    private ControlledPaperResult? Disabled() =>
        Mode == ExecutionMode.Paper && !string.IsNullOrWhiteSpace(_options.AccountId)
            ? null
            : new(ControlledPaperOutcome.Refused, PaperRefusalCode.ExecutionDisabled, "the paper runtime writer is not enabled in this environment; nothing is written");

    private static ControlledPaperResult Denied(PolicyDecision decision) =>
        new(ControlledPaperOutcome.Refused,
            decision.EvaluatedPolicies.Count > 0 && decision.EvaluatedPolicies[^1] == PolicyEngine.KillSwitchPolicy ? PaperRefusalCode.KillSwitchEngaged : PaperRefusalCode.PolicyNotPermitted,
            "policy " + decision.Outcome + ": " + decision.Reason + "; nothing was written");

    private static string RiskDetail(RiskAssessment? risk) =>
        risk is null || risk.Decision == RiskDecision.Accepted
            ? string.Empty
            : " (" + string.Join(", ", risk.LimitResults.Where(r => r.Status != Domain.Limits.LimitCheckStatus.Pass).Select(r => r.Kind + ":" + r.Status + ":" + r.Reason)) + ")";

    private RiskPolicy RiskPolicy() => _options.RiskPolicy ?? throw new InvalidOperationException("No RK-1 risk policy is configured for the paper runtime.");

    private PaperFillPolicyV1 FillPolicy() => _options.FillPolicy ?? throw new InvalidOperationException("No fill policy is configured for the paper runtime.");

    /// <summary>A deterministic opportunity identity per request, so the same commands produce the same books.</summary>
    private static OpportunityId OpportunityFor(string idempotencyKey) =>
        new(new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("controlled-paper-opportunity|" + idempotencyKey)).AsSpan(0, 16)));

    private static PaperRefusalCode StrategyRefusal(StrategyResolutionStatus status) => status switch
    {
        StrategyResolutionStatus.StrategyRequired => PaperRefusalCode.StrategyRequired,
        StrategyResolutionStatus.StrategyDisabled => PaperRefusalCode.StrategyDisabled,
        StrategyResolutionStatus.StrategyNotPaperEligible => PaperRefusalCode.StrategyNotPaperEligible,
        _ => PaperRefusalCode.StrategyUnknown,
    };

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }

    private sealed record ControlledPaperParameters(string Description) : IActionParameters
    {
        public string Describe() => Description;
    }
}
