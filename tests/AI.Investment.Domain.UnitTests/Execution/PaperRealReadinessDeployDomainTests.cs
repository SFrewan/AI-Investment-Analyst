using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: the instrument class is never guessed (Unknown is NotEvaluable), and the dedicated
/// real-security paper account needs owner-approved capital, accepts only Security Master instruments and authorises nothing.
/// </summary>
public sealed class PaperRealReadinessDeployDomainTests
{
    [Fact]
    public void Unknown_instrument_class_is_not_evaluable_and_only_common_equity_is_in_scope()
    {
        Assert.Equal(InstrumentClass.Unknown, default(InstrumentClass));
        Assert.Null(InstrumentClassPolicy.Supported(InstrumentClass.Unknown));
        Assert.True(InstrumentClassPolicy.Supported(InstrumentClass.CommonEquity));
        Assert.All(Enum.GetValues<InstrumentClass>().Where(c => c is not (InstrumentClass.Unknown or InstrumentClass.CommonEquity)),
            c => Assert.False(InstrumentClassPolicy.Supported(c)));
    }

    [Fact]
    public void The_dedicated_account_needs_owner_approved_capital_and_accepts_only_security_master_instruments()
    {
        var pending = new RealSecurityPaperAccountPolicy("USD", null, []);

        // No default capital exists: provisioning waits for the owner's decision.
        Assert.Equal(RealSecurityAccountProvisioning.CapitalOwnerDecisionRequired, pending.Provisioning(RealSecurityPaperAccountPolicy.DedicatedAccountId));
        Assert.Equal(RealSecurityAccountProvisioning.CapitalOwnerDecisionRequired, new RealSecurityPaperAccountPolicy("USD", 0m, []).Provisioning(RealSecurityPaperAccountPolicy.DedicatedAccountId));
        Assert.Equal(RealSecurityAccountProvisioning.NotTheDedicatedAccount, pending.Provisioning("controlled-paper-synthetic-1"));
        Assert.Equal(RealSecurityAccountProvisioning.Permitted, new RealSecurityPaperAccountPolicy("USD", 1m, []).Provisioning(RealSecurityPaperAccountPolicy.DedicatedAccountId));
        Assert.False(RealSecurityPaperAccountPolicy.AuthorizesExecution);

        // Synthetic instruments never; Security Master instruments only.
        Assert.False(RealSecurityPaperAccountPolicy.AcceptsInstrument(new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001")), "Synthetic"));
        Assert.False(RealSecurityPaperAccountPolicy.AcceptsInstrument(new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001")), "SecurityMaster"));
        Assert.False(RealSecurityPaperAccountPolicy.AcceptsInstrument(new SecurityId(Guid.NewGuid()), null));
        Assert.True(RealSecurityPaperAccountPolicy.AcceptsInstrument(new SecurityId(Guid.NewGuid()), "SecurityMaster"));

        // The synthetic strategy is not approved for it; no real strategy is approved yet.
        Assert.False(pending.AcceptsStrategy(StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-000000000001"))));
        Assert.Empty(pending.ApprovedStrategies);
    }
}
