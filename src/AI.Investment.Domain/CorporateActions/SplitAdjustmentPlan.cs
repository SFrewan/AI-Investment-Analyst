using System.Globalization;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>Why a split-adjustment plan could not be produced.</summary>
public enum SplitAdjustmentPlanRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>
    /// Two or more unsuperseded claims describe the same security and effective date with different
    /// ratios, and nothing in the architecture says which wins.
    /// </summary>
    UnresolvedConflict = 1,

    /// <summary>A claim was cancelled and another still stands for the same date.</summary>
    CancelledAndStanding = 2,
}

/// <summary>One split that applies, in the order it applies.</summary>
public sealed record SplitAdjustmentFactor(
    DateOnly EffectiveDate,
    decimal NewShares,
    decimal OldShares,
    CorporateActionId SourceActionId)
{
    /// <summary>Whether this step reduces the share count.</summary>
    public bool IsReverse => NewShares < OldShares;
}

/// <summary>
/// The deterministic set of split factors for one security, as known at an instant.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is a calculation, and it is deliberately not a corporate action.</strong> A
/// <see cref="CorporateAction"/> is what a source said; this is what follows from the ones the
/// platform held at a stated moment. Keeping them apart is the evidence ladder's central rule - an
/// inference may be an input to a decision and may never be recorded as a fact - and it is why this
/// type produces a value to be recorded as a <c>Determination</c> rather than writing anything
/// itself.
/// </para>
/// <para>
/// <strong>Pure.</strong> No clock, no database, no network. The as-at instant is an argument, the
/// actions are an argument, and the same arguments always produce the same plan - which is what
/// makes the determination reproducible rather than merely recorded.
/// </para>
/// <para>
/// <strong>Conflicts refuse; they never get resolved by preference.</strong> Two sources claiming
/// different ratios for the same security and date is a real state of the evidence base, and the
/// architecture defines no source precedence. Choosing one would silently discard evidence and make
/// the adjusted series depend on an unwritten rule, so the plan refuses and says which date it
/// refused on.
/// </para>
/// </remarks>
public sealed record SplitAdjustmentPlan
{
    /// <summary>The rule identity recorded on the determination.</summary>
    public const string RuleId = "corporate-action.split-adjustment";

    /// <summary>The rule version. Changing the arithmetic changes this.</summary>
    public const string RuleVersion = "1";

    private SplitAdjustmentPlan(
        SecurityId securityId,
        DateTime knownAtUtc,
        IReadOnlyList<SplitAdjustmentFactor> factors,
        SplitAdjustmentPlanRefusal refusal,
        string detail)
    {
        SecurityId = securityId;
        KnownAtUtc = knownAtUtc;
        Factors = factors;
        Refusal = refusal;
        Detail = detail;
    }

    public SecurityId SecurityId { get; }

    /// <summary>The instant the plan was computed as-at. Publication, never effective date.</summary>
    public DateTime KnownAtUtc { get; }

    /// <summary>The applicable splits, ordered by effective date then by action id.</summary>
    public IReadOnlyList<SplitAdjustmentFactor> Factors { get; }

    public SplitAdjustmentPlanRefusal Refusal { get; }

    public string Detail { get; }

    public bool IsRefused => Refusal != SplitAdjustmentPlanRefusal.None;

    /// <summary>
    /// Builds the plan from every claim the platform holds for a security.
    /// </summary>
    /// <remarks>
    /// <paramref name="actions"/> may contain anything - other securities, non-splits, claims
    /// published after <paramref name="knownAtUtc"/>, superseded claims. Filtering is this method's
    /// job precisely so that no caller can get it subtly wrong.
    /// </remarks>
    public static SplitAdjustmentPlan Build(
        SecurityId securityId,
        DateTime knownAtUtc,
        IReadOnlyList<CorporateAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);

        if (knownAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException(
                $"The as-at instant must be UTC. Received Kind={knownAtUtc.Kind}.",
                nameof(knownAtUtc));
        }

        // Only this security, only splits, and only what had been PUBLISHED by the instant. The
        // last of those three is the one that prevents look-ahead: a split that took effect in June
        // but was published in September is not knowable in July, however tempting its effective
        // date makes it.
        var relevant = actions
            .Where(a => a.SecurityId == securityId)
            .Where(a => CorporateAction.IsSplit(a.Type))
            .Where(a => a.WasKnownAt(knownAtUtc))
            .ToList();

        // A claim superseded by another claim that was ALSO knowable by the instant is out. One
        // superseded only by a later correction is still in, because at this instant the correction
        // had not been made - reconstructing what was believed then is the whole point.
        var supersededIds = relevant
            .Where(a => a.SupersedesId is not null)
            .Select(a => a.SupersedesId!.Value)
            .ToHashSet();

        var standing = relevant.Where(a => !supersededIds.Contains(a.Id)).ToList();

        // A cancellation withdraws its predecessor and contributes no factor of its own.
        var cancelled = standing
            .Where(a => a.SupersessionKind == CorporateActionSupersessionKind.Cancellation)
            .ToList();

        var contributing = standing
            .Where(a => a.SupersessionKind != CorporateActionSupersessionKind.Cancellation)
            .ToList();

        foreach (var group in contributing.GroupBy(a => a.EffectiveDate))
        {
            var distinctRatios = group
                .Select(a => (a.SplitNewShares, a.SplitOldShares))
                .Distinct()
                .Count();

            if (distinctRatios > 1)
            {
                return new SplitAdjustmentPlan(
                    securityId,
                    knownAtUtc,
                    [],
                    SplitAdjustmentPlanRefusal.UnresolvedConflict,
                    $"{group.Count()} unsuperseded claims disagree about the ratio effective "
                    + $"{group.Key:yyyy-MM-dd}. No source precedence is defined, so choosing one "
                    + "would discard evidence and make the adjusted series depend on an unwritten "
                    + "rule.");
            }
        }

        if (cancelled.Count > 0)
        {
            var cancelledDates = cancelled
                .Select(c => c.EffectiveDate)
                .ToHashSet();

            var stillStanding = contributing.Where(a => cancelledDates.Contains(a.EffectiveDate)).ToList();

            if (stillStanding.Count > 0)
            {
                return new SplitAdjustmentPlan(
                    securityId,
                    knownAtUtc,
                    [],
                    SplitAdjustmentPlanRefusal.CancelledAndStanding,
                    $"A claim effective {stillStanding[0].EffectiveDate:yyyy-MM-dd} was cancelled "
                    + "while another still stands for the same date.");
            }
        }

        // Duplicate ratios from independent sources collapse to one factor: two vendors agreeing is
        // corroboration, not two splits. Ordered by date then id so the plan is byte-stable.
        var factors = contributing
            .GroupBy(a => a.EffectiveDate)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var chosen = g.OrderBy(a => a.Id.Value).First();

                return new SplitAdjustmentFactor(
                    g.Key,
                    chosen.SplitNewShares!.Value,
                    chosen.SplitOldShares!.Value,
                    chosen.Id);
            })
            .ToList();

        return new SplitAdjustmentPlan(
            securityId,
            knownAtUtc,
            factors,
            SplitAdjustmentPlanRefusal.None,
            factors.Count == 0
                ? "No split was knowable for this security at this instant."
                : $"{factors.Count} split(s) apply.");
    }

    /// <summary>
    /// The canonical text a determination records as its output. Stable, exact, culture-invariant.
    /// </summary>
    /// <remarks>
    /// Scale-insensitive for the same reason <see cref="SplitRatio.Canonical"/> is: the halves come
    /// back from <c>numeric(28,10)</c> padded, and an output that changed on a round-trip would make
    /// a reproduced determination disagree with the one it reproduced.
    /// </remarks>
    public string CanonicalOutput()
    {
        if (IsRefused)
        {
            return $"refused:{Refusal}";
        }

        if (Factors.Count == 0)
        {
            return "none";
        }

        var builder = new StringBuilder();

        foreach (var factor in Factors)
        {
            if (builder.Length > 0)
            {
                builder.Append(';');
            }

            builder.Append(factor.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            builder.Append('=');
            builder.Append(SplitRatio.Create(factor.NewShares, factor.OldShares).Canonical);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The inputs the determination names, by content hash, in the order they applied.
    /// </summary>
    /// <remarks>
    /// The evidence hash of each contributing action, not the action's surrogate id: the
    /// reproducibility contract says inputs are named by content hash rather than by query, and an
    /// id would make the determination reproducible only against this database.
    /// </remarks>
    public IReadOnlyList<ContentHash> InputHashes(IReadOnlyList<CorporateAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);

        var byId = actions.ToDictionary(a => a.Id.Value, a => a.EvidenceContentHash);

        return Factors
            .Where(f => byId.ContainsKey(f.SourceActionId.Value))
            .Select(f => byId[f.SourceActionId.Value])
            .ToList();
    }
}
