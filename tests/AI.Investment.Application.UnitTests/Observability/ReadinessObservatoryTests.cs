using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Application.UnitTests.Fakes;
using AI.Investment.Domain.Enums;
using Xunit;

namespace AI.Investment.Application.UnitTests.Observability;

/// <summary>
/// PAPER-REAL-READINESS-1: the observatory's strategy panel and real-security eligibility breakdown. Read only; every gate is
/// reported on its own; the Shari'ah state is "pending external review", never a permissibility label; nothing authorises.
/// </summary>
public sealed class ReadinessObservatoryTests
{
    private static readonly DateTime T0 = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);

    private static readonly string[] UnknownFactGates = ["MarketData", "AccountRisk", "StrategyRisk", "InstrumentEligibility"];

    private sealed class KillSwitchReader(KillSwitchState state) : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(state);
    }

    private static OperationsObservatory Observatory(KillSwitchState killSwitch = KillSwitchState.Disengaged) =>
        new(new KillSwitchReader(killSwitch), new PaperExecutionStateNotConfigured(), new RiskAssessmentsNotRecorded(), new FixedClock(T0), new RuntimeEnvironmentNotDeclared());

    [Fact]
    public async Task Without_a_readiness_source_strategies_are_not_configured_and_nothing_is_fabricated()
    {
        var panel = await Observatory().ReadStrategiesAsync();

        Assert.Equal("NotConfigured", panel.State);
        Assert.Empty(panel.Strategies);
        Assert.False(panel.AuthorizesExecution);
    }

    [Theory]
    [InlineData("4e1d5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7")]
    [InlineData("c0a7ed00-0000-0000-0000-000000000001")]
    public async Task Every_security_is_refused_gate_by_gate_with_the_shariah_state_pending_external_review(string id)
    {
        var view = await Observatory().ReadEligibilityAsync(Guid.Parse(id));

        Assert.Equal("Refused", view.Decision);
        Assert.False(view.AuthorizesExecution);
        Assert.Equal("PendingExternalShariahReview", view.ShariahState);
        Assert.Equal(12, view.Gates.Count); // 11 + the independent issuer-status gate (D-ICF-7A Option B)
        Assert.Equal(("NotEvaluable", "IssuerStatusNotEvidenced"), view.Gates.Single(g => g.Gate == "IssuerStatus") is var i ? (i.Status, i.Reason) : default);
        Assert.Equal(("Fail", "QualifiedExternalShariahApprovalPending"), view.Gates.Single(g => g.Gate == "Shariah") is var s ? (s.Status, s.Reason) : default);
        Assert.Equal(("Fail", "RealSecurityPaperDisabled"), view.Gates.Single(g => g.Gate == "RealSecurityPaperSwitch") is var r ? (r.Status, r.Reason) : default);
        Assert.Equal("Pass", view.Gates.Single(g => g.Gate == "LiveSwitch").Status);

        // Unknown facts are NotEvaluable - never a pass.
        Assert.All(UnknownFactGates,
            gate => Assert.Equal("NotEvaluable", view.Gates.Single(g => g.Gate == gate).Status));

        // No permissibility wording anywhere in the view.
        var text = string.Join("|", view.Decision, view.ShariahState, string.Join("|", view.Gates.Select(g => g.Gate + g.Status + g.Reason)));
        Assert.DoesNotContain("Halal", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Compliant", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Investable", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_engaged_or_unknown_kill_switch_is_its_own_failing_gate()
    {
        foreach (var state in new[] { KillSwitchState.Engaged, KillSwitchState.Unknown })
        {
            var view = await Observatory(state).ReadEligibilityAsync(Guid.NewGuid());
            Assert.Equal("Fail", view.Gates.Single(g => g.Gate == "KillSwitch").Status);
        }
    }
}
