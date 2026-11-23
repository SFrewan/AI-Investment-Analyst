using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Observability;

/// <summary>PAPER-REAL-READINESS-1: one strategy limit as the dashboard shows it. Within / Exceeded / NotConfigured.</summary>
public sealed record StrategyLimitView(string Kind, decimal? Ceiling, decimal? Observed, string Status);

/// <summary>One registered strategy and its measured exposure in the observed account. Read only.</summary>
public sealed record StrategyView(
    Guid StrategyId,
    string StrategyKey,
    int Version,
    string DisplayNameKey,
    bool Enabled,
    bool PaperEligible,
    bool LiveEligible,
    string RiskPolicyReference,
    string Currency,
    string ExposureState,
    decimal? GrossNotional,
    decimal? NetNotional,
    int? OpenPositions,
    int? OpenOrders,
    decimal? DailyNewNotional,
    IReadOnlyList<StrategyLimitView> Limits,
    string? LatestRiskDecision,
    DateTime? LatestRiskAtUtc);

/// <summary>The strategy registry and per-strategy exposure. <see cref="AuthorizesExecution"/> is always false.</summary>
public sealed record StrategyPanelView(string State, string? ObservedAccountId, bool AuthorizesExecution, IReadOnlyList<StrategyView> Strategies);

public sealed record EligibilityGateView(string Gate, string Status, string Reason);

/// <summary>
/// The real-security eligibility breakdown, gate by gate. Never "Halal", "Compliant" or "Investable": the Shari'ah state is
/// reported as what it is - pending a qualified external review.
/// </summary>
public sealed record EligibilityBreakdownView(Guid SecurityId, string Decision, bool AuthorizesExecution, string ShariahState, IReadOnlyList<EligibilityGateView> Gates);

/// <summary>
/// PAPER-REAL-READINESS-1: the read source behind the strategy panel and the eligibility breakdown. Read only; no commands.
/// </summary>
public interface IPaperReadinessSource
{
    Task<StrategyPanelView> ReadStrategiesAsync(DateTime projectedAtUtc, CancellationToken cancellationToken = default);

    Task<RealSecurityEligibilityFacts> ReadFactsAsync(SecurityId securityId, KillSwitchState killSwitch, DateTime asOfUtc, CancellationToken cancellationToken = default);
}

/// <summary>No readiness source is configured: no strategies, and every fact unknown - so every gate that needs one is NotEvaluable.</summary>
public sealed class PaperReadinessNotConfigured : IPaperReadinessSource
{
    public Task<StrategyPanelView> ReadStrategiesAsync(DateTime projectedAtUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(new StrategyPanelView("NotConfigured", null, false, []));

    public Task<RealSecurityEligibilityFacts> ReadFactsAsync(SecurityId securityId, KillSwitchState killSwitch, DateTime asOfUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(Unknown(securityId, killSwitch, asOfUtc));

    /// <summary>The facts when nothing is known: the Shari'ah answer is the blocking gate's; both switches are off.</summary>
    public static RealSecurityEligibilityFacts Unknown(SecurityId securityId, KillSwitchState killSwitch, DateTime asOfUtc) => new(
        securityId, asOfUtc, null, null, null, null, null, TimeSpan.FromMinutes(15), null, null, null, null,
        new FinalShariahExecutionEligibilityGate().Evaluate(securityId), RealSecurityPaperEnabled: false, LiveVenueEnabled: false, killSwitch);
}
