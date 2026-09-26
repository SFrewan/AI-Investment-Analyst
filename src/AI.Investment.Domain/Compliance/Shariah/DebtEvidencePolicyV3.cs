using System.Globalization;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>The four canonical debt concepts the V2 definition relies on.</summary>
public enum CanonicalDebtConcept
{
    /// <summary>Not a canonical concept. The zero value, and unusable.</summary>
    None = 0,

    /// <summary><c>DebtLongtermAndShorttermCombinedAmount</c>: long-term debt with current maturities, plus short-term debt.</summary>
    CombinedLongAndShortTerm = 1,

    /// <summary><c>LongTermDebt</c>: current plus noncurrent long-term debt, net, excluding leases.</summary>
    LongTerm = 2,

    /// <summary><c>LongTermDebtCurrent</c>: the current part of <see cref="LongTerm"/>.</summary>
    LongTermCurrent = 3,

    /// <summary><c>LongTermDebtNoncurrent</c>: the noncurrent part of <see cref="LongTerm"/>.</summary>
    LongTermNoncurrent = 4,
}

/// <summary>One consolidated-scope canonical debt fact, as a filer reported it.</summary>
/// <param name="Accession">The filing that carried it.</param>
/// <param name="PublishedAtUtc">When it became knowable.</param>
/// <param name="Instant">The balance-sheet date it states.</param>
/// <param name="Concept">Which canonical concept.</param>
/// <param name="Amount">The value, scale and sign applied. Never negative; zero is a statement.</param>
/// <param name="Currency">The ISO 4217 currency as reported.</param>
/// <param name="Decimals">
/// The XBRL <c>decimals</c> the source stated: an integer, <see cref="int.MaxValue"/> for
/// <c>INF</c>, or null when the source carries no precision.
/// </param>
/// <param name="Source">Which evidence family carried it. Informational only.</param>
public sealed record CanonicalDebtFact(
    string Accession,
    DateTime PublishedAtUtc,
    DateOnly Instant,
    CanonicalDebtConcept Concept,
    decimal Amount,
    string Currency,
    int? Decimals,
    string Source);

/// <summary>What one filing says about debt on one balance-sheet date.</summary>
public enum DebtStateClass
{
    /// <summary>Not classified. The zero value.</summary>
    Unclassified = 0,

    /// <summary>A positive direct total, not contradicted by its own components.</summary>
    CompleteDirect = 1,

    /// <summary>No direct total; both components present, summed.</summary>
    CompleteCalculated = 2,

    /// <summary>A direct total inconsistent with a contained component beyond source precision.</summary>
    CanonicalDebtConflict = 3,

    /// <summary>Inconsistent at face value, consistent within the widest rounding the digits allow.</summary>
    PrecisionUnresolved = 4,

    /// <summary>One concept stated twice with different values, or components in two currencies.</summary>
    ConflictingFacts = 5,

    /// <summary>Canonical debt evidence that does not establish a total (one component, or a zero total).</summary>
    Incomplete = 6,
}

/// <summary>The classified evidence of one filing on one balance-sheet date.</summary>
public sealed record DebtEvidenceState(
    string Accession,
    DateOnly Instant,
    DateTime PublishedAtUtc,
    DebtStateClass Class,
    decimal? Amount,
    string? Currency,
    CanonicalDebtConcept DirectConcept,
    bool Corroborated,
    string Reason);

/// <summary>The outcome of a V3 selection. There is no generic "missing".</summary>
public enum DebtEvidenceStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>A direct total was selected.</summary>
    SelectedDirect = 1,

    /// <summary>A total calculated from both components was selected.</summary>
    SelectedCalculated = 2,

    /// <summary>The latest evidence contradicts itself. Refused; neither side is chosen.</summary>
    CanonicalDebtConflict = 3,

    /// <summary>
    /// Newer canonical debt evidence exists that does not establish a total, so an older total is
    /// not carried through it. Refused.
    /// </summary>
    SupersededByNewerIncompleteDebtEvidence = 4,

    /// <summary>Equal-authority facts disagree. Refused.</summary>
    ConflictingFacts = 5,

    /// <summary>No canonical debt evidence of any date exists.</summary>
    NoDebtEvidence = 6,

    /// <summary>Evidence exists, none of it published by the cutoff.</summary>
    NotYetPublished = 7,

    /// <summary>Same-day evidence for the same date disagrees on whether a total is established.</summary>
    ContextAmbiguous = 8,

    /// <summary>Consistency cannot be decided within source precision. Refused.</summary>
    PrecisionUnresolved = 9,

    /// <summary>Only incomplete evidence has ever been published; there is no total to supersede.</summary>
    IncompleteDebtEvidenceOnly = 10,
}

/// <summary>The V3 answer at one cutoff.</summary>
public sealed record DebtEvidenceSelection(
    DebtEvidenceStatus Status,
    DebtEvidenceState? State,
    DateOnly? LatestInstant,
    IReadOnlyList<DebtEvidenceState> LatestStates,
    string Reason)
{
    /// <summary>True only when a figure was selected.</summary>
    public bool IsSelected => Status is DebtEvidenceStatus.SelectedDirect or DebtEvidenceStatus.SelectedCalculated;
}

/// <summary>
/// The V3 debt evidence policy: which canonical debt evidence may answer at a cutoff, and when
/// evidence that contradicts itself, or newer evidence that is incomplete, must refuse instead.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A filing's statements on one date are judged together.</strong> A direct total smaller
/// than a component it contains, or a long-term total that differs from its own current plus
/// noncurrent beyond the precision the filer stated, is a contradiction. Neither number is chosen,
/// neither is averaged, and the larger is not preferred: the platform has no authority to decide
/// which of the filer's two statements is the true one, so the date refuses as a conflict.
/// </para>
/// <para>
/// <strong>Precision is the source's, never a tolerance chosen here.</strong> Each value is an
/// interval half a unit of its stated <c>decimals</c> wide. Where the source states no precision,
/// the widest rounding its written digits could carry bounds it: a value ending in six zeros can
/// have been rounded to millions and no further. A contradiction that survives the widest bound is a
/// conflict; one that exists only at face value is <see cref="DebtEvidenceStatus.PrecisionUnresolved"/>.
/// </para>
/// <para>
/// <strong>The latest balance-sheet date decides, whatever it says.</strong> The newest instant
/// carrying any canonical evidence is examined, not merely the newest complete total. If that newest
/// evidence establishes no total, an older total is not carried through it, because doing so would
/// assert that debt was unchanged across a balance sheet that said otherwise. A filing with no
/// canonical debt evidence supersedes nothing.
/// </para>
/// <para>
/// <strong>Time only runs forward.</strong> Only evidence published at or before the cutoff is
/// seen, so a later clean filing ends a conflict from its own publication and cannot repair an
/// earlier cutoff. Restatement of a date keeps the sealed rule: the newest publication day wins.
/// </para>
/// </remarks>
public static class DebtEvidencePolicyV3
{
    /// <summary>The policy identity.</summary>
    public const string PolicyId = "research.shariah.debt-evidence-policy@3";

    /// <summary>Selects the debt evidence state that answers at <paramref name="cutoffUtc"/>.</summary>
    public static DebtEvidenceSelection Select(IReadOnlyList<CanonicalDebtFact> facts, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.Count == 0)
        {
            return Refuse(DebtEvidenceStatus.NoDebtEvidence, null, [], "no canonical debt evidence exists");
        }

        var states = Classify(facts.Where(f => f.PublishedAtUtc <= cutoffUtc));

        if (states.Count == 0)
        {
            return Refuse(DebtEvidenceStatus.NotYetPublished, null, [],
                "canonical debt evidence exists but none was published by the cutoff");
        }

        var latest = states.Max(s => s.Instant);
        var atLatest = states.Where(s => s.Instant == latest).ToList();
        var newestDay = atLatest.Max(s => DateOnly.FromDateTime(s.PublishedAtUtc));
        var winners = atLatest
            .Where(s => DateOnly.FromDateTime(s.PublishedAtUtc) == newestDay)
            .OrderBy(s => s.Accession, StringComparer.Ordinal)
            .ToList();

        if (winners.Any(s => s.Class == DebtStateClass.CanonicalDebtConflict))
        {
            return Refuse(DebtEvidenceStatus.CanonicalDebtConflict, latest, winners,
                "the latest evidence contradicts itself: " + string.Join("; ", winners
                    .Where(s => s.Class == DebtStateClass.CanonicalDebtConflict).Select(s => s.Reason)));
        }

        if (winners.Any(s => s.Class == DebtStateClass.PrecisionUnresolved))
        {
            return Refuse(DebtEvidenceStatus.PrecisionUnresolved, latest, winners,
                "the latest evidence is inconsistent at face value and its precision cannot decide it");
        }

        if (winners.Any(s => s.Class == DebtStateClass.ConflictingFacts))
        {
            return Refuse(DebtEvidenceStatus.ConflictingFacts, latest, winners,
                "the latest evidence states one concept twice with different values");
        }

        var complete = winners
            .Where(s => s.Class is DebtStateClass.CompleteDirect or DebtStateClass.CompleteCalculated)
            .ToList();

        if (complete.Count > 0)
        {
            if (complete.Select(s => (s.Amount, s.Currency)).Distinct().Count() > 1)
            {
                return Refuse(DebtEvidenceStatus.ConflictingFacts, latest, winners,
                    "two equally authoritative totals for the latest date disagree");
            }

            if (complete.Count != winners.Count)
            {
                return Refuse(DebtEvidenceStatus.ContextAmbiguous, latest, winners,
                    "same-day evidence for the latest date disagrees on whether a total is established");
            }

            var chosen = complete[0];

            return new DebtEvidenceSelection(
                chosen.Class == DebtStateClass.CompleteDirect
                    ? DebtEvidenceStatus.SelectedDirect
                    : DebtEvidenceStatus.SelectedCalculated,
                chosen, latest, winners, "the latest balance-sheet date establishes a total");
        }

        var olderComplete = states.Any(s => s.Instant < latest
            && s.Class is DebtStateClass.CompleteDirect or DebtStateClass.CompleteCalculated);

        return olderComplete
            ? Refuse(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence, latest, winners,
                "newer canonical debt evidence establishes no total, so the older total is not carried through it: "
                + string.Join("; ", winners.Select(s => s.Reason)))
            : Refuse(DebtEvidenceStatus.IncompleteDebtEvidenceOnly, latest, winners,
                "canonical debt evidence exists, none of it establishes a total");
    }

    /// <summary>Groups facts by filing and date and classifies each group.</summary>
    public static IReadOnlyList<DebtEvidenceState> Classify(IEnumerable<CanonicalDebtFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return facts
            .GroupBy(f => (f.Accession, f.Instant))
            .Select(g => ClassifyState(g.ToList()))
            .OrderBy(s => s.Instant)
            .ThenBy(s => s.Accession, StringComparer.Ordinal)
            .ToList();
    }

    private static DebtEvidenceState ClassifyState(List<CanonicalDebtFact> facts)
    {
        var accession = facts[0].Accession;
        var instant = facts[0].Instant;
        var published = facts.Min(f => f.PublishedAtUtc);

        DebtEvidenceState State(DebtStateClass cls, decimal? amount, string? currency, CanonicalDebtConcept direct,
            bool corroborated, string reason) =>
            new(accession, instant, published, cls, amount, currency, direct, corroborated, reason);

        var byConcept = new Dictionary<CanonicalDebtConcept, Value>();

        foreach (var group in facts.GroupBy(f => f.Concept))
        {
            var distinct = group.Select(f => (f.Amount, f.Currency)).Distinct().ToList();

            if (distinct.Count > 1)
            {
                return State(DebtStateClass.ConflictingFacts, null, null, CanonicalDebtConcept.None, false,
                    group.Key + " stated with " + distinct.Count + " different values");
            }

            // Twins of one fact carried by two evidence families collapse; the coarsest stated
            // precision is kept, which can only make a contradiction harder to establish.
            var decimals = group.Where(f => f.Decimals is not null).Select(f => f.Decimals!.Value).DefaultIfEmpty().ToList();
            int? coarsest = group.Any(f => f.Decimals is not null) ? decimals.Min() : null;

            byConcept[group.Key] = new Value(group.Key, Canonical(distinct[0].Amount), distinct[0].Currency, coarsest);
        }

        byConcept.TryGetValue(CanonicalDebtConcept.CombinedLongAndShortTerm, out var combined);
        byConcept.TryGetValue(CanonicalDebtConcept.LongTerm, out var longTerm);
        byConcept.TryGetValue(CanonicalDebtConcept.LongTermCurrent, out var current);
        byConcept.TryGetValue(CanonicalDebtConcept.LongTermNoncurrent, out var noncurrent);

        // The sealed preference: the combined total if stated, else long-term debt.
        var direct = combined ?? longTerm;

        if (direct is not null)
        {
            var contained = (direct.Concept == CanonicalDebtConcept.CombinedLongAndShortTerm
                    ? new[] { longTerm, current, noncurrent }
                    : new[] { current, noncurrent })
                .Where(v => v is not null).Select(v => v!).ToList();

            if (contained.Any(c => !string.Equals(c.Currency, direct.Currency, StringComparison.Ordinal))
                || (current is not null && noncurrent is not null
                    && !string.Equals(current.Currency, noncurrent.Currency, StringComparison.Ordinal)))
            {
                return State(DebtStateClass.ConflictingFacts, null, null, direct.Concept, false,
                    "the direct total and its components are in different currencies; nothing is converted");
            }

            var widest = Contradiction(direct, contained, current, noncurrent, widest: true);

            if (widest is not null)
            {
                return State(DebtStateClass.CanonicalDebtConflict, null, direct.Currency, direct.Concept, false, widest);
            }

            var faceValue = Contradiction(direct, contained, current, noncurrent, widest: false);

            if (faceValue is not null)
            {
                return State(DebtStateClass.PrecisionUnresolved, null, direct.Currency, direct.Concept, false,
                    faceValue + " at face value, within the widest rounding its digits allow");
            }

            if (direct.Amount <= 0m)
            {
                return State(DebtStateClass.Incomplete, null, direct.Currency, direct.Concept, false,
                    direct.Concept + " is stated as zero; the sealed rule admits no zero total");
            }

            return State(DebtStateClass.CompleteDirect, direct.Amount, direct.Currency, direct.Concept,
                current is not null && noncurrent is not null,
                direct.Concept + " stated directly");
        }

        if (current is not null && noncurrent is not null)
        {
            if (!string.Equals(current.Currency, noncurrent.Currency, StringComparison.Ordinal))
            {
                return State(DebtStateClass.ConflictingFacts, null, null, CanonicalDebtConcept.None, false,
                    "the components are in different currencies; nothing is converted");
            }

            var sum = Canonical(current.Amount + noncurrent.Amount);

            return sum > 0m
                ? State(DebtStateClass.CompleteCalculated, sum, current.Currency, CanonicalDebtConcept.None, false,
                    "current plus noncurrent long-term debt")
                : State(DebtStateClass.Incomplete, null, current.Currency, CanonicalDebtConcept.None, false,
                    "both components are zero; the sealed rule admits no zero total");
        }

        return State(DebtStateClass.Incomplete, null, (current ?? noncurrent)?.Currency, CanonicalDebtConcept.None, false,
            "only " + (current ?? noncurrent)!.Concept + " is stated; one component is not a total");
    }

    /// <summary>The contradiction, stated, or null when the evidence is consistent.</summary>
    private static string? Contradiction(Value direct, List<Value> contained, Value? current, Value? noncurrent, bool widest)
    {
        var d = Half(direct, widest);

        // A total can never be smaller than a non-overlapping part of itself.
        foreach (var part in contained)
        {
            if (direct.Amount + d < part.Amount - Half(part, widest))
            {
                return string.Create(CultureInfo.InvariantCulture,
                    $"{direct.Concept} {direct.Amount} is smaller than its own {part.Concept} {part.Amount}");
            }
        }

        if (current is null || noncurrent is null)
        {
            return null;
        }

        var sum = current.Amount + noncurrent.Amount;
        var spread = Half(current, widest) + Half(noncurrent, widest);

        if (direct.Amount + d < sum - spread)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{direct.Concept} {direct.Amount} is smaller than current plus noncurrent {sum}");
        }

        // Long-term debt is exactly current plus noncurrent. The combined total may exceed them by short-term debt.
        if (direct.Concept == CanonicalDebtConcept.LongTerm && direct.Amount - d > sum + spread)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{direct.Concept} {direct.Amount} exceeds current plus noncurrent {sum}");
        }

        return null;
    }

    /// <summary>Half the rounding interval of a value.</summary>
    /// <remarks>
    /// Stated decimals decide when present. Absent, face value is exact, and the widest reading is
    /// the coarsest rounding the written digits could carry: a correctly rounded value has at least
    /// as many trailing zeros as its rounding position, so this bound can never be narrower than the
    /// truth. It is derived from the value, not chosen.
    /// </remarks>
    internal static decimal Half(Value value, bool widest)
    {
        if (value.Decimals is { } decimals)
        {
            return decimals == int.MaxValue ? 0m : 0.5m * Pow10(-decimals);
        }

        if (!widest || value.Amount == 0m)
        {
            return 0m;
        }

        var amount = Math.Abs(value.Amount);

        if (amount != decimal.Truncate(amount))
        {
            var fraction = amount.ToString(CultureInfo.InvariantCulture).Split('.')[1].TrimEnd('0').Length;

            return 0.5m * Pow10(-fraction);
        }

        var zeros = 0;
        var whole = decimal.Truncate(amount);

        while (zeros < 12 && whole % 10m == 0m)
        {
            whole /= 10m;
            zeros++;
        }

        return 0.5m * Pow10(zeros);
    }

    /// <summary>
    /// One representation per value. <c>3114400000.0</c> and <c>3114400000</c> are equal but print
    /// differently, and twins from two evidence families would otherwise make a receipt depend on
    /// which twin was read first.
    /// </summary>
    public static decimal Canonical(decimal value) => value / 1.0000000000000000000000000000m;

    private static decimal Pow10(int exponent)
    {
        var result = 1m;

        for (var i = 0; i < Math.Abs(exponent); i++)
        {
            result = exponent > 0 ? result * 10m : result / 10m;
        }

        return result;
    }

    private static DebtEvidenceSelection Refuse(
        DebtEvidenceStatus status, DateOnly? latest, IReadOnlyList<DebtEvidenceState> states, string reason) =>
        new(status, null, latest, states, reason);

    internal sealed record Value(CanonicalDebtConcept Concept, decimal Amount, string Currency, int? Decimals);
}
