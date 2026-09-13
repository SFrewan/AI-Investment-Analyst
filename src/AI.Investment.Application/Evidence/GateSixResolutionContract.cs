using System.Globalization;
using AI.Investment.Domain.Opportunities.Equity;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// The sealed F6v design contract this evidence-landing code obeys, named so it can be checked.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A reference, not a policy.</strong> The contract lives in
/// <c>artifacts/verify/stage-f6v-gate6-resolution-and-evidence-contract.md</c> as 81 canonical lines
/// whose SHA-256 is <see cref="Digest"/>. Nothing here installs it in Gate 6, changes
/// <c>coverage-gate6.json</c>, or moves any verdict: the constants exist so that a selection or a
/// link can state which contract it was produced under, and so a later stage can refuse output
/// produced under a different one.
/// </para>
/// <para>
/// <strong>The threshold is inherited, never restated.</strong> <see cref="UnexplainedMoveRatio"/>
/// reads <see cref="SplitAdjustment.DefaultMaxUnexplainedMove"/> rather than repeating 0.5, and the
/// comparison is the executable one: a move is refused only when it is strictly greater than the
/// ratio. The sealed declaration's text says "50 per cent or more". That discrepancy predates this
/// code, affects no held breach (the smallest is 51.47%), and is recorded here for a separate gate
/// rather than resolved by whichever reading was convenient.
/// </para>
/// </remarks>
public static class GateSixResolutionContract
{
    /// <summary>SHA-256 of the F6v contract's canonical lines.</summary>
    public const string Digest = "df65f51e1265d5ee9037596946c533af300fb51696cf2697007873d2f4a84511";

    /// <summary>The contract's own identifier.</summary>
    public const string ContractId = "gate6-resolution-and-evidence-contract-2026-09";

    /// <summary>The only filing selection rule the contract admits.</summary>
    public const string SelectionRuleId = "event-date-intersection@1";

    /// <summary>What every selection says about itself, so it cannot be mistaken for a permission.</summary>
    public const string SelectionStatus = "SELECTION ONLY - NOT AUTHORIZATION";

    /// <summary>The breach-to-evidence link rule.</summary>
    public const string BreachEvidenceLinkRuleId = "gate6.breach-evidence-link";

    /// <summary>The link rule's version.</summary>
    public const string BreachEvidenceLinkRuleVersion = "1";

    /// <summary>The sealed pre-existing discrepancy between declaration text and code, stated once.</summary>
    public const string ThresholdTextDiscrepancy =
        "coverage-gate6.json states \"50 per cent or more\"; SplitAdjustment refuses a move only when it is strictly "
        + "greater than the ratio. No held breach equals the ratio. Owner decision outstanding; not changed here.";

    /// <summary>The unexplained-move ratio Gate 6 inherits from the executable rule.</summary>
    public static decimal UnexplainedMoveRatio => SplitAdjustment.DefaultMaxUnexplainedMove;

    /// <summary>The ratio in the invariant form a canonical line carries.</summary>
    public static string UnexplainedMoveRatioCanonical =>
        UnexplainedMoveRatio.ToString("0.0###", CultureInfo.InvariantCulture);
}
