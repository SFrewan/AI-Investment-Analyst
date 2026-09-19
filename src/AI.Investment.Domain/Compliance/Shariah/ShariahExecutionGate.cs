using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Whether a specific instrument may be held, independently of its issuer's standing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An eligible company does not make every instrument it issues eligible.</strong> A
/// permissible issuer can also issue a preferred share carrying a fixed entitlement, a
/// convertible, a warrant or a debt instrument, and the structure of the contract is a separate
/// question from the business behind it. Collapsing the two would let an issuer-level pass
/// authorise anything that names the issuer.
/// </para>
/// <para>
/// The zero value is <see cref="NotEvaluated"/>, so an instrument nobody has assessed is not
/// permitted.
/// </para>
/// </remarks>
public enum InstrumentEligibility
{
    /// <summary>Not assessed. The zero value, and refused.</summary>
    NotEvaluated = 0,

    /// <summary>The instrument's structure raises no separate objection.</summary>
    StructurePermissible = 1,

    /// <summary>The instrument's own structure excludes it, whatever the issuer's standing.</summary>
    StructureExcluded = 2,

    /// <summary>Not enough evidence about what the instrument actually is.</summary>
    InsufficientInstrumentEvidence = 3,

    /// <summary>Authorities disagree about this structure.</summary>
    DisputedNeedsReview = 4,
}

/// <summary>
/// Whether the shape of a proposed transaction is permissible, independently of what is traded.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A seam, deliberately empty of rulings.</strong> Methodologies address how a trade is
/// done as well as what is traded - questions about selling what one does not own, about
/// interest-bearing financing, about settlement and possession, about derivative structures.
/// Every one of those is a ruling this stage has no authoritative source for, so none is
/// implemented and none is guessed.
/// </para>
/// <para>
/// What exists is the place they will go and the default that holds until they do:
/// <see cref="NotEvaluated"/> is zero and refuses.
/// </para>
/// </remarks>
public enum TransactionEligibility
{
    /// <summary>Not assessed. The zero value, and refused.</summary>
    NotEvaluated = 0,

    /// <summary>The transaction's structure raises no objection under the sealed methodology.</summary>
    StructurePermissible = 1,

    /// <summary>The transaction's structure is excluded.</summary>
    StructureExcluded = 2,

    /// <summary>Not enough is known about how the transaction would be executed.</summary>
    InsufficientTransactionEvidence = 3,

    /// <summary>Authorities disagree about this transaction shape.</summary>
    DisputedNeedsReview = 4,
}

/// <summary>What the Shariah gate concluded about a proposed action.</summary>
public enum ShariahGateOutcome
{
    /// <summary>Not evaluated. The zero value, and treated exactly like a refusal.</summary>
    NotEvaluated = 0,

    /// <summary>
    /// Nothing in the Shariah layer objects. <strong>Not an authorisation</strong> - every other
    /// gate still applies, and this one only declines to veto.
    /// </summary>
    NoObjection = 1,

    /// <summary>The gate vetoes. No autonomy level, configuration or agent may override it.</summary>
    Veto = 2,
}

/// <summary>
/// The three-layer Shariah veto that must pass before any future execution.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This gate can only refuse.</strong> It never authorises anything: a
/// <see cref="ShariahGateOutcome.NoObjection"/> means the Shariah layer declines to veto, and the
/// kill switch, the capability policy, the approval requirement, the risk tier and the autonomy
/// ceiling all still apply afterwards. Reading it as permission would make a compliance check
/// into a trading authorisation.
/// </para>
/// <para>
/// <strong>It is deliberately not wired into <c>PolicyEngine</c> yet, and that is the honest
/// state.</strong> There is no execution plane - <c>PolicyEngine</c> refuses
/// <c>Capability.FinancialExecution</c> structurally, because no venue, no credential and no
/// order path exist. Wiring a veto into a path that is already refused would add a gate that has
/// never been exercised and would let a later stage believe the integration was proven. What
/// exists here is the gate, its tests, and an architecture guard that the two orderings cannot be
/// inverted when the execution path is eventually built.
/// </para>
/// <para>
/// <strong>Strict mode is the only mode.</strong> <see cref="ShariahStrictMode.PermitUnresolved"/>
/// is nameable so that its absence is a visible decision, and is refused at construction.
/// </para>
/// </remarks>
public static class ShariahExecutionGate
{
    /// <summary>The rule identity, in the same shape as the existing policy identifiers.</summary>
    public const string GateRule = "shariah.execution-veto@1";

    /// <summary>
    /// Evaluates the veto over the three layers.
    /// </summary>
    /// <param name="company">The issuer's standing at the relevant cutoff.</param>
    /// <param name="instrument">The specific instrument's structural standing.</param>
    /// <param name="transaction">The proposed transaction's structural standing.</param>
    /// <param name="mode">The execution posture. Only fail-closed is permitted.</param>
    public static ShariahGateVerdict Evaluate(
        CompanyShariahAssessment? company,
        InstrumentEligibility instrument,
        TransactionEligibility transaction,
        ShariahStrictMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == ShariahStrictMode.Unjudged)
        {
            throw new DomainValidationException(
                nameof(mode), "The Shariah gate must be given an execution posture.");
        }

        if (mode != ShariahStrictMode.FailClosed)
        {
            throw new DomainRuleViolationException(
                "ShariahExecutionGate.PermissiveModeForbidden",
                $"'{mode}' would let an unresolved case execute. There is no configuration under "
                + "which uncertainty becomes permission, and the value exists only so that its "
                + "absence is a decision somebody made rather than a gap somebody may fill.");
        }

        if (company is null)
        {
            return Veto(
                "No Shariah assessment exists for the issuer. An unassessed company is not an "
                + "eligible one, and absence is never consent.");
        }

        if (!company.MethodologyCanonical)
        {
            return Veto(
                "The assessment was produced under a methodology that is not bound to an "
                + "authoritative source, so it is a mechanism check rather than a ruling. Nothing "
                + "may be executed on it.");
        }

        if (company.Eligibility != ShariahEligibility.Eligible)
        {
            return Veto($"The issuer's standing is {company.Eligibility}.");
        }

        if (company.AutoInvestable != ShariahAutoInvestable.Yes)
        {
            return Veto(
                $"The issuer is {company.Eligibility} but not automatically investable "
                + $"({company.AutoInvestable}).");
        }

        if (instrument != InstrumentEligibility.StructurePermissible)
        {
            return Veto(
                $"The instrument's structure is {instrument}. An eligible issuer does not make "
                + "every instrument it issues eligible.");
        }

        if (transaction != TransactionEligibility.StructurePermissible)
        {
            return Veto(
                $"The transaction's structure is {transaction}. How a trade is done is a separate "
                + "question from what is traded.");
        }

        return new ShariahGateVerdict(
            ShariahGateOutcome.NoObjection,
            company.Eligibility,
            instrument,
            transaction,
            "The Shariah layer raises no objection. This is not an authorisation: every other "
            + "policy gate still applies.");
    }

    private static ShariahGateVerdict Veto(string reason) => new(
        ShariahGateOutcome.Veto,
        ShariahEligibility.NotEvaluated,
        InstrumentEligibility.NotEvaluated,
        TransactionEligibility.NotEvaluated,
        reason);
}

/// <summary>The gate's verdict, with the three layers it rests on.</summary>
public sealed record ShariahGateVerdict(
    ShariahGateOutcome Outcome,
    ShariahEligibility Company,
    InstrumentEligibility Instrument,
    TransactionEligibility Transaction,
    string Reason)
{
    /// <summary>Whether the Shariah layer declines to veto. Never an authorisation on its own.</summary>
    public bool RaisesNoObjection => Outcome == ShariahGateOutcome.NoObjection;

    public IReadOnlyList<string> Canonical() =>
    [
        $"gate={ShariahExecutionGate.GateRule}",
        $"outcome={Outcome}",
        $"company={Company}",
        $"instrument={Instrument}",
        $"transaction={Transaction}",
    ];

    public override string ToString() => $"{Outcome}: {Reason}";
}
