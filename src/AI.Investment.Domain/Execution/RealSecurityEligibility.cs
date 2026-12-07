using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>PAPER-REAL-READINESS-1: one independent gate of real-security paper eligibility. Never collapsed into one message.</summary>
public enum RealSecurityGate
{
    Unknown = 0,
    SecurityMasterIntegrity = 1,
    InstrumentEligibility = 2,
    MarketData = 3,
    AccountRisk = 4,
    StrategyRisk = 5,
    SafetyState = 6,
    Reconciliation = 7,
    Shariah = 8,
    RealSecurityPaperSwitch = 9,
    LiveSwitch = 10,
    KillSwitch = 11,

    /// <summary>
    /// INSTRUMENT-CLASS-FOUNDATION (D-ICF-7A Option B): the independent, mandatory issuer-status gate. Structure
    /// (<see cref="InstrumentEligibility"/>) never implies eligibility; unknown status is NotEvaluable, anything but an
    /// evidenced operating company is refused.
    /// </summary>
    IssuerStatus = 12,
}

public enum RealSecurityGateStatus
{
    Unknown = 0,
    Pass = 1,
    Fail = 2,
    NotEvaluable = 3,
}

public enum RealSecurityEligibilityDecision
{
    Unknown = 0,

    /// <summary>Every gate passed. Not reachable today: the Shari'ah gate and the real-security switch both fail.</summary>
    Eligible = 1,

    Refused = 2,
    NotEvaluable = 3,
}

/// <summary>One gate's answer and its machine-readable reason.</summary>
public sealed record RealSecurityGateResult(RealSecurityGate Gate, RealSecurityGateStatus Status, string Reason);

/// <summary>The market data a real-security evaluation would rest on. Every field is supplied; nothing is fetched.</summary>
public sealed record RealSecurityMarketData(Money? Price, DateTime? ObservedAtUtc, string? SourceEvidence, bool? CorporateActionAdjustmentKnown);

/// <summary>
/// The facts one real-security evaluation reads. A null fact is unknown and makes its gate NotEvaluable - never a pass.
/// </summary>
public sealed record RealSecurityEligibilityFacts(
    SecurityId SecurityId,
    DateTime AsOfUtc,
    bool? InSecurityMaster,
    string? RegisteredInstrumentKind,
    bool? InstrumentClassSupported,
    ListingStatus? ListingStatus,
    RealSecurityMarketData? MarketData,
    TimeSpan MaxMarketDataAge,
    RiskDecision? AccountRisk,
    RiskDecision? StrategyRisk,
    AccountExecutionState? AccountState,
    bool? ReconciliationRequired,
    PaperExecutionEligibility Shariah,
    bool RealSecurityPaperEnabled,
    bool LiveVenueEnabled,
    KillSwitchState KillSwitch,
    // PAPER-REAL-READINESS-DEPLOY-PLAN-1: whether the latest imported Security Master reference snapshot still lists the
    // security (null: no reference snapshot is held, or the reference tables are not deployed). An ended security fails.
    bool? InLatestReferenceSnapshot = null,
    // INSTRUMENT-CLASS-FOUNDATION (D-ICF-7A Option B): digest-verified issuer-status facts. Null or empty is unknown
    // (NotEvaluable). There is no other input to the issuer-status gate and no way to switch it off.
    IReadOnlyCollection<IssuerStatusFact>? IssuerStatusFacts = null,
    // LISTING-FOUNDATION-OFFLINE-1: a digest-bound, venue-qualified point-in-time listing projection. Null: none (the
    // shipping state - no listing source is approved). Supplying it together with ListingStatus is ambiguous and fails.
    ListingStatusProjection? ListingStatusProjection = null);

public sealed record RealSecurityEligibilityBreakdown(SecurityId SecurityId, RealSecurityEligibilityDecision Decision, IReadOnlyList<RealSecurityGateResult> Gates)
{
    /// <summary>Always false: the breakdown reports; it authorises nothing.</summary>
    public static bool AuthorizesExecution => false;
}

/// <summary>
/// PAPER-REAL-READINESS-1: the future real-security paper eligibility, as an AND-gate over independent deterministic gates.
/// A real security is eligible only if every gate passes; any Fail refuses, otherwise any NotEvaluable is NotEvaluable.
/// There is no AI input, no override and no weighting. Today the Shari'ah gate (qualified external approval pending) and
/// the real-security paper switch (false) fail for every security, so nothing is eligible.
/// </summary>
public static class RealSecurityEligibilityEvaluator
{
    public static RealSecurityEligibilityBreakdown Evaluate(RealSecurityEligibilityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        RealSecurityGateResult[] gates =
        [
            SecurityMaster(facts),
            Instrument(facts),
            Issuer(facts),
            Market(facts),
            Risk(RealSecurityGate.AccountRisk, facts.AccountRisk),
            Risk(RealSecurityGate.StrategyRisk, facts.StrategyRisk),
            facts.AccountState switch
            {
                null => new(RealSecurityGate.SafetyState, RealSecurityGateStatus.NotEvaluable, "AccountStateUnknown"),
                AccountExecutionState.Normal => new(RealSecurityGate.SafetyState, RealSecurityGateStatus.Pass, "AccountNormal"),
                var s => new(RealSecurityGate.SafetyState, RealSecurityGateStatus.Fail, "Account" + s),
            },
            facts.ReconciliationRequired switch
            {
                null => new(RealSecurityGate.Reconciliation, RealSecurityGateStatus.NotEvaluable, "ReconciliationStateUnknown"),
                true => new(RealSecurityGate.Reconciliation, RealSecurityGateStatus.Fail, "ReconciliationRequired"),
                false => new(RealSecurityGate.Reconciliation, RealSecurityGateStatus.Pass, "NoReconciliationBlock"),
            },
            Shariah(facts.Shariah),
            facts.RealSecurityPaperEnabled
                ? new(RealSecurityGate.RealSecurityPaperSwitch, RealSecurityGateStatus.Pass, "RealSecurityPaperEnabled")
                : new(RealSecurityGate.RealSecurityPaperSwitch, RealSecurityGateStatus.Fail, "RealSecurityPaperDisabled"),
            facts.LiveVenueEnabled
                ? new(RealSecurityGate.LiveSwitch, RealSecurityGateStatus.Fail, "LiveVenueMustStayDisabledForPaper")
                : new(RealSecurityGate.LiveSwitch, RealSecurityGateStatus.Pass, "LiveVenueDisabled"),
            facts.KillSwitch == KillSwitchState.Disengaged
                ? new(RealSecurityGate.KillSwitch, RealSecurityGateStatus.Pass, "KillSwitchDisengaged")
                : new(RealSecurityGate.KillSwitch, RealSecurityGateStatus.Fail, "KillSwitch" + facts.KillSwitch),
        ];

        var decision = gates.Any(g => g.Status is RealSecurityGateStatus.Fail or RealSecurityGateStatus.Unknown) ? RealSecurityEligibilityDecision.Refused
            : gates.Any(g => g.Status == RealSecurityGateStatus.NotEvaluable) ? RealSecurityEligibilityDecision.NotEvaluable
            : RealSecurityEligibilityDecision.Eligible;

        return new RealSecurityEligibilityBreakdown(facts.SecurityId, decision, gates);
    }

    /// <summary>
    /// The market-data rule a future real-security order would need: a positive price in a known currency, a source/evidence
    /// binding, an observation time that is not in the future and not older than the maximum age, and known corporate-action
    /// adjustment semantics. Unknown is NotEvaluable; a future timestamp is a Fail.
    /// </summary>
    public static RealSecurityGateResult Market(RealSecurityEligibilityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        const RealSecurityGate gate = RealSecurityGate.MarketData;

        if (facts.MarketData is not { } m)
        {
            return new(gate, RealSecurityGateStatus.NotEvaluable, "MarketDataMissing");
        }

        if (m.Price is not { } price || !price.IsPositive)
        {
            return new(gate, RealSecurityGateStatus.NotEvaluable, "PriceMissingOrNotPositive");
        }

        if (string.IsNullOrWhiteSpace(m.SourceEvidence))
        {
            return new(gate, RealSecurityGateStatus.NotEvaluable, "SourceEvidenceMissing");
        }

        if (m.ObservedAtUtc is not { } observed)
        {
            return new(gate, RealSecurityGateStatus.NotEvaluable, "ObservationTimeMissing");
        }

        if (observed > facts.AsOfUtc)
        {
            return new(gate, RealSecurityGateStatus.Fail, "MarketDataFromFuture");
        }

        if (facts.AsOfUtc - observed > facts.MaxMarketDataAge)
        {
            return new(gate, RealSecurityGateStatus.NotEvaluable, "MarketDataStale");
        }

        return m.CorporateActionAdjustmentKnown switch
        {
            true => new(gate, RealSecurityGateStatus.Pass, "MarketDataValid"),
            false => new(gate, RealSecurityGateStatus.NotEvaluable, "CorporateActionAdjustmentUnknown"),
            null => new(gate, RealSecurityGateStatus.NotEvaluable, "CorporateActionAdjustmentUnknown"),
        };
    }

    private static RealSecurityGateResult SecurityMaster(RealSecurityEligibilityFacts facts)
    {
        const RealSecurityGate gate = RealSecurityGate.SecurityMasterIntegrity;

        if (ControlledPaperInstrument.IsReservedIdentity(facts.SecurityId) || facts.RegisteredInstrumentKind == "Synthetic")
        {
            return new(gate, RealSecurityGateStatus.Fail, "SyntheticIdentityPresentedAsReal");
        }

        return facts.InSecurityMaster switch
        {
            null => new(gate, RealSecurityGateStatus.NotEvaluable, "SecurityMasterUnavailable"),
            false => new(gate, RealSecurityGateStatus.Fail, "NotInSecurityMaster"),
            true => facts.RegisteredInstrumentKind != "SecurityMaster" ? new(gate, RealSecurityGateStatus.Fail, "NotRegisteredAsPaperInstrument")
                : facts.InLatestReferenceSnapshot switch
                {
                    false => new(gate, RealSecurityGateStatus.Fail, "EndedInLatestReferenceSnapshot"),
                    null => new(gate, RealSecurityGateStatus.NotEvaluable, "NoReferenceSnapshotHeld"),
                    true => new(gate, RealSecurityGateStatus.Pass, "SecurityMasterIdentityRegistered"),
                },
        };
    }

    /// <remarks>
    /// LISTING-FOUNDATION-OFFLINE-1: the instrument structure and the listing are judged independently and then combined in
    /// this one gate slot (the 12-gate set is unchanged). A Fail from either refuses - so an authoritative non-listed status
    /// is never hidden behind an unrecorded class - then any NotEvaluable, class first; only both passing passes. Every
    /// reason reachable before this stage is unchanged.
    /// </remarks>
    private static RealSecurityGateResult Instrument(RealSecurityEligibilityFacts facts)
    {
        const RealSecurityGate gate = RealSecurityGate.InstrumentEligibility;

        (RealSecurityGateStatus Status, string Reason) structure = facts.InstrumentClassSupported switch
        {
            null => (RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"),
            false => (RealSecurityGateStatus.Fail, "InstrumentClassUnsupported"),
            true => (RealSecurityGateStatus.Pass, "InstrumentClassSupported"),
        };
        var listing = ListingJudgement(facts);

        var (status, reason) = structure.Status == RealSecurityGateStatus.Fail ? structure
            : listing.Status == RealSecurityGateStatus.Fail ? listing
            : structure.Status == RealSecurityGateStatus.NotEvaluable ? structure
            : listing;
        return new(gate, status, reason);
    }

    /// <summary>
    /// LISTING-FOUNDATION-OFFLINE-1: the listing half of the instrument gate. Unknown or incomplete is NotEvaluable; an
    /// authoritative removal or suspension, conflicting or untrusted evidence, a tampered or misdirected projection, or
    /// a projection from after the evaluation instant fails.
    /// </summary>
    public static (RealSecurityGateStatus Status, string Reason) ListingJudgement(RealSecurityEligibilityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.ListingStatusProjection is not { } d)
        {
            return facts.ListingStatus switch
            {
                Securities.ListingStatus.Listed => (RealSecurityGateStatus.Pass, "Listed"),
                null or Securities.ListingStatus.Unknown => (RealSecurityGateStatus.NotEvaluable, "ListingStatusUnknown"),
                var s => (RealSecurityGateStatus.Fail, "Listing" + s),
            };
        }

        if (facts.ListingStatus is not null)
        {
            return (RealSecurityGateStatus.Fail, "ListingInputAmbiguous");
        }

        if (d.SecurityId != facts.SecurityId)
        {
            return (RealSecurityGateStatus.Fail, "ListingProjectionForAnotherSecurity");
        }

        if (!d.DigestMatches())
        {
            return (RealSecurityGateStatus.Fail, "ListingProjectionDigestMismatch");
        }

        if (d.KnowledgeCutoffUtc > facts.AsOfUtc)
        {
            return (RealSecurityGateStatus.Fail, "ListingProjectionAfterEvaluationTime");
        }

        if (d.AsOf != DateOnly.FromDateTime(facts.AsOfUtc))
        {
            return (RealSecurityGateStatus.NotEvaluable, "ListingProjectionNotAtEvaluationDate");
        }

        return d.Outcome switch
        {
            ListingProjectionOutcome.Listed => (RealSecurityGateStatus.Pass, "Listed"),
            ListingProjectionOutcome.NotListed or ListingProjectionOutcome.Refused => (RealSecurityGateStatus.Fail, d.Reason),
            ListingProjectionOutcome.NotEvaluable => (RealSecurityGateStatus.NotEvaluable, d.Reason),
            _ => (RealSecurityGateStatus.Fail, "ListingProjectionUnrecognised"),
        };
    }

    private static RealSecurityGateResult Issuer(RealSecurityEligibilityFacts facts)
    {
        var (pass, reason) = IssuerStatusPolicy.Judge(facts.IssuerStatusFacts, facts.AsOfUtc);
        return new(RealSecurityGate.IssuerStatus, pass switch { true => RealSecurityGateStatus.Pass, false => RealSecurityGateStatus.Fail, null => RealSecurityGateStatus.NotEvaluable }, reason);
    }

    private static RealSecurityGateResult Risk(RealSecurityGate gate, RiskDecision? decision) => decision switch
    {
        null => new(gate, RealSecurityGateStatus.NotEvaluable, "NoOrderAssessed"),
        RiskDecision.Accepted => new(gate, RealSecurityGateStatus.Pass, "Accepted"),
        RiskDecision.Refused => new(gate, RealSecurityGateStatus.Fail, "Refused"),
        _ => new(gate, RealSecurityGateStatus.NotEvaluable, "NotEvaluable"),
    };

    /// <summary>
    /// Only a qualified external Shari'ah authority's gate can pass this. A controlled-paper declaration, a test fixture, an
    /// owner research interpretation, an AI classification or a commercial screener is never a real-security basis.
    /// </summary>
    private static RealSecurityGateResult Shariah(PaperExecutionEligibility eligibility) =>
        eligibility.Basis switch
        {
            PaperEligibilityBasis.BlockedFinalShariahExecutionEligibilityUnresolved => new(RealSecurityGate.Shariah, RealSecurityGateStatus.Fail, "QualifiedExternalShariahApprovalPending"),
            PaperEligibilityBasis.ControlledPaperDeclaredInstrument or PaperEligibilityBasis.TestOnlyComplianceFixture
                => new(RealSecurityGate.Shariah, RealSecurityGateStatus.Fail, "NotARealSecurityShariahBasis"),
            _ => new(RealSecurityGate.Shariah, RealSecurityGateStatus.Fail, "UnrecognisedShariahBasis"),
        };
}
