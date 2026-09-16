using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.CorporateActions;

/// <summary>
/// Records a <see cref="SplitAdjustmentPlan"/> as a <see cref="Determination"/>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The split adjustment is a calculation, and this is where it becomes one.</strong> The
/// evidence ladder keeps a fact and a conclusion in different tables so that neither can be read back
/// as the other: <c>corporate_actions</c> holds what a source said, and <c>determinations</c> holds
/// what the platform worked out from it. Nothing here writes into the former, and the plan itself
/// never becomes a corporate action.
/// </para>
/// <para>
/// <strong>Reproducible by the five-part contract.</strong> The inputs are named by content hash and
/// not by query; the rule carries a version; the as-of instant is recorded and the inputs were
/// selected on publication; the rule is pure - no clock, no network, no database; and recomputing
/// from the same inputs yields byte-equal output. The last is what the idempotency test asserts.
/// </para>
/// <para>
/// <strong>A determination is never overwritten.</strong> Recomputing the same plan produces a row
/// with the same reproducibility key, which the store's unique index already treats as the same
/// determination. A changed input - a correction landing, a new split published - produces different
/// input hashes and therefore a new determination beside the old one, which stays exactly as it was
/// recorded and still describes what was concluded then.
/// </para>
/// </remarks>
public static class SplitAdjustmentDetermination
{
    /// <summary>
    /// Builds the determination for a plan.
    /// </summary>
    /// <param name="plan">The computed plan.</param>
    /// <param name="actions">The actions the plan was built from, for their evidence hashes.</param>
    /// <param name="recordedAtUtc">When this row is being written.</param>
    /// <param name="id">The surrogate id. Supplied so a caller can make a test deterministic.</param>
    public static Determination From(
        SplitAdjustmentPlan plan,
        IReadOnlyList<CorporateAction> actions,
        DateTime recordedAtUtc,
        DeterminationId? id = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(actions);

        return Determination.Record(
            id ?? DeterminationId.New(),
            ClaimKind.Calculation,
            SplitAdjustmentPlan.RuleId,
            SplitAdjustmentPlan.RuleVersion,
            plan.InputHashes(actions),
            OutputCanonical(plan),

            // The as-of instant IS the knowledge instant the plan was computed at. A determination
            // that recorded "now" instead could not be reproduced: the same inputs asked about a
            // different moment are a different question.
            plan.KnownAtUtc,
            recordedAtUtc);
    }

    /// <summary>
    /// The canonical output text: the security, then the ordered factors.
    /// </summary>
    /// <remarks>
    /// The security is part of the output rather than assumed from context, because two securities
    /// with no knowable splits would otherwise produce identical determinations and the reproducibility
    /// key would collapse them into one.
    /// </remarks>
    public static string OutputCanonical(SplitAdjustmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return $"{plan.SecurityId}|{plan.CanonicalOutput()}";
    }

    /// <summary>
    /// The content hash of the output, for a caller comparing two runs without holding both rows.
    /// </summary>
    public static ContentHash OutputHash(SplitAdjustmentPlan plan) =>
        ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes(OutputCanonical(plan)));
}
