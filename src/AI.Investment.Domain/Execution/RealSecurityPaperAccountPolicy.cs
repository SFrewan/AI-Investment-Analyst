using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>Why the dedicated real-security paper account may or may not be provisioned.</summary>
public enum RealSecurityAccountProvisioning
{
    Unknown = 0,

    /// <summary>Every precondition holds. Provisioning still authorises no execution.</summary>
    Permitted = 1,

    /// <summary>No owner-approved simulated capital exists. There is no default.</summary>
    CapitalOwnerDecisionRequired = 2,

    /// <summary>The id is not the dedicated account's.</summary>
    NotTheDedicatedAccount = 3,
}

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: the dedicated real-security paper account, separate from every synthetic account.
/// It accepts only Security Master instruments (never a synthetic one), hosts only strategies the owner approved, and
/// cannot be provisioned without an owner-approved simulated capital amount. Existing (provisioned or not) it authorises
/// no execution: the Shari'ah gate and RealSecurityPaperEnabled still stand in front of every order.
/// </summary>
public sealed class RealSecurityPaperAccountPolicy
{
    public const string DedicatedAccountId = "controlled-real-security-paper-1";

    public RealSecurityPaperAccountPolicy(string currency, decimal? ownerApprovedInitialCapital, IReadOnlyCollection<StrategyId> approvedStrategies)
    {
        ArgumentNullException.ThrowIfNull(approvedStrategies);
        Currency = Currency.Create(currency);
        OwnerApprovedInitialCapital = ownerApprovedInitialCapital is > 0m ? ownerApprovedInitialCapital : null;
        ApprovedStrategies = approvedStrategies;
    }

    public Currency Currency { get; }

    /// <summary>Null until the owner approves a simulated capital amount (InitialPaperCapital = OWNER_DECISION_REQUIRED).</summary>
    public decimal? OwnerApprovedInitialCapital { get; }

    /// <summary>The real-security strategies the owner approved for this account. Empty until limits are approved.</summary>
    public IReadOnlyCollection<StrategyId> ApprovedStrategies { get; }

    /// <summary>Always false: the account's existence authorises nothing.</summary>
    public static bool AuthorizesExecution => false;

    public RealSecurityAccountProvisioning Provisioning(string accountId) =>
        !string.Equals(accountId, DedicatedAccountId, StringComparison.Ordinal) ? RealSecurityAccountProvisioning.NotTheDedicatedAccount
        : OwnerApprovedInitialCapital is null ? RealSecurityAccountProvisioning.CapitalOwnerDecisionRequired
        : RealSecurityAccountProvisioning.Permitted;

    /// <summary>Only Security Master instruments; a synthetic (reserved) identity never belongs to this account.</summary>
    public static bool AcceptsInstrument(AI.Investment.Domain.Securities.SecurityId securityId, string? registeredKind) =>
        !ControlledPaperInstrument.IsReservedIdentity(securityId) && registeredKind == "SecurityMaster";

    public bool AcceptsStrategy(StrategyId strategyId) => ApprovedStrategies.Contains(strategyId);
}
