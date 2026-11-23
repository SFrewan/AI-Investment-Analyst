using AI.Investment.Api.Security;
using AI.Investment.Application.Observability;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AI.Investment.Api.Controllers;

/// <summary>DASHBOARD-OPS-1: the operations dashboard's query API. Read only, by construction.</summary>
/// <remarks>
/// <para>
/// Three GETs and nothing else. There is no endpoint here that proposes, approves, submits, cancels,
/// enables paper or live, funds, resets, changes a limit or touches the kill switch: those are governed
/// commands, and the only path for a command is the operator console through the action gateway (master
/// architecture §15.1). <c>DashboardOpsRuleTests</c> fails if a non-GET action, or a dependency other than
/// the read facade, is added.
/// </para>
/// <para>
/// It requires <c>ViewPortfolio</c>, the read privilege: paper and risk state are financial state.
/// The read model is composed in the Application layer, so no logic lives here.
/// </para>
/// </remarks>
[ApiController]
[Route("api/observability")]
[Produces("application/json")]
[Authorize(Policy = OperatorPolicies.ViewPortfolio)]
public sealed class ObservabilityController : ControllerBase
{
    private readonly OperationsObservatory _observatory;

    public ObservabilityController(OperationsObservatory observatory) =>
        _observatory = observatory ?? throw new ArgumentNullException(nameof(observatory));

    /// <summary>Operational status, research, Shari'ah, health, freshness and blockers.</summary>
    [HttpGet("status")]
    [ProducesResponseType(typeof(OperationalStatusView), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Ok(await _observatory.ReadStatusAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Recorded RK-1 assessments. Acceptance authorises nothing.</summary>
    [HttpGet("risk")]
    [ProducesResponseType(typeof(RiskPanelView), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRiskAsync([FromQuery] int limit = 50, CancellationToken cancellationToken = default) =>
        Ok(await _observatory.ReadRiskAsync(limit, cancellationToken).ConfigureAwait(false));

    /// <summary>Paper orders, fills, positions, reconciliation and audit, or "not configured".</summary>
    [HttpGet("paper")]
    [ProducesResponseType(typeof(PaperOperationsView), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPaperAsync(CancellationToken cancellationToken = default) =>
        Ok(await _observatory.ReadPaperAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>PAPER-REAL-READINESS-1: registered strategies and their exposure. Read only.</summary>
    [HttpGet("strategies")]
    [ProducesResponseType(typeof(StrategyPanelView), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStrategiesAsync(CancellationToken cancellationToken = default) =>
        Ok(await _observatory.ReadStrategiesAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>PAPER-REAL-READINESS-1: the real-security eligibility breakdown for one SecurityId, gate by gate. Read only.</summary>
    [HttpGet("eligibility/{securityId:guid}")]
    [ProducesResponseType(typeof(EligibilityBreakdownView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetEligibilityAsync(Guid securityId, CancellationToken cancellationToken = default) =>
        securityId == Guid.Empty
            ? BadRequest()
            : Ok(await _observatory.ReadEligibilityAsync(securityId, cancellationToken).ConfigureAwait(false));
}
