using System.Text;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Evidence;

/// <summary>One filing selected by Rule C, and every breach that selected it.</summary>
public sealed record SelectedFilingTarget(
    FilingDocumentKey Key,
    string Form,
    DateOnly ReportDate,
    DateOnly FilingDate,
    IReadOnlyList<ContentHash> BreachIds)
{
    /// <summary>The target's line in the target-list digest.</summary>
    public string CanonicalLine =>
        string.Join(
            '|',
            Key.Cik,
            Key.AccessionNumber,
            Key.PrimaryDocument,
            Form,
            CanonicalDate.Text(ReportDate),
            CanonicalDate.Text(FilingDate));
}

/// <summary>
/// A Rule C target set: what could be acquired to reach a breach, stated as a selection and nothing else.
/// </summary>
/// <remarks>
/// <strong>Selection is not authorisation, approval, dispatch or consumption.</strong> This type carries a
/// target list and its digest. It carries no ceiling, no expiry, no approval flag and no consumption
/// count, and nothing in this namespace can turn it into a request. <see cref="Status"/> says so in the
/// same words the sealed pilot declaration uses for itself.
/// </remarks>
public sealed record FilingSelection(
    string RuleId,
    string ContractDigest,
    string Status,
    ContentHash BreachListDigest,
    IReadOnlyList<SelectedFilingTarget> Targets,
    ContentHash TargetListDigest);

/// <summary>
/// F6v Rule C: every eligible 8-K whose report date lies inside a breach interval.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Exactly the sealed rule.</strong> Eligibility is the pilot declaration's rule - already
/// enforced by <see cref="FilingPointer.Parse"/>, including form exactly <c>8-K</c>. The predicate is
/// <c>From ≤ reportDate ≤ To</c>, inclusive at both ends, matched on the issuer CIK. A filing with no
/// report date is never selected. No acceptance instant, filing date, item type, nearest-before or
/// nearest-after is consulted, and no cap is applied.
/// </para>
/// <para>
/// <strong>Deterministic.</strong> Targets are de-duplicated by <c>CIK|accession|primaryDocument</c>,
/// keep every breach that selected them, and are ordered by CIK, then report date, then accession -
/// a total order, because accession numbers are unique. The breach list and the target list each have a
/// SHA-256 digest over canonical lines, so the same inputs in any order give the same fingerprints.
/// </para>
/// </remarks>
public static class EventDateIntersectionSelection
{
    /// <summary>The breach-list digest header.</summary>
    public const string BreachListHeader = "gate6-breach-list@1";

    public static FilingSelection Select(IEnumerable<FilingPointer> filings, IEnumerable<BreachReference> breaches)
    {
        ArgumentNullException.ThrowIfNull(filings);
        ArgumentNullException.ThrowIfNull(breaches);

        var orderedBreaches = breaches
            .DistinctBy(b => b.Id.Value, StringComparer.Ordinal)
            .OrderBy(b => b.Cik, StringComparer.Ordinal)
            .ThenBy(b => b.Interval.From)
            .ThenBy(b => b.Interval.To)
            .ThenBy(b => b.Id.Value, StringComparer.Ordinal)
            .ToList();

        var eligible = DistinctPointers(filings)
            .Where(p => string.Equals(p.Form, FilingPointer.EligibleForm, StringComparison.Ordinal) && p.ReportDate is not null)
            .ToList();

        var targets = new Dictionary<string, (FilingPointer Filing, SortedSet<string> BreachIds)>(StringComparer.Ordinal);

        foreach (var breach in orderedBreaches)
        {
            foreach (var filing in eligible)
            {
                if (BreachEvidenceLinker.Candidate(breach, filing) is null)
                {
                    continue;
                }

                if (!targets.TryGetValue(filing.Key.Identifier, out var entry))
                {
                    entry = (filing, new SortedSet<string>(StringComparer.Ordinal));
                    targets[filing.Key.Identifier] = entry;
                }

                entry.BreachIds.Add(breach.Id.Value);
            }
        }

        var selected = targets.Values
            .OrderBy(t => t.Filing.Key.Cik, StringComparer.Ordinal)
            .ThenBy(t => t.Filing.ReportDate)
            .ThenBy(t => t.Filing.Key.AccessionNumber, StringComparer.Ordinal)
            .Select(t => new SelectedFilingTarget(
                t.Filing.Key,
                t.Filing.Form,
                t.Filing.ReportDate!.Value,
                t.Filing.FilingDate,
                t.BreachIds.Select(ContentHash.Create).ToList().AsReadOnly()))
            .ToList()
            .AsReadOnly();

        var breachListDigest = ContentHash.Compute(Encoding.UTF8.GetBytes(
            string.Join('\n', new[] { BreachListHeader }.Concat(orderedBreaches.Select(b => b.Id.Value)))));

        var targetListDigest = ContentHash.Compute(Encoding.UTF8.GetBytes(
            string.Join(
                '\n',
                new[] { GateSixResolutionContract.SelectionRuleId, GateSixResolutionContract.Digest, breachListDigest.Value }
                    .Concat(selected.Select(t => t.CanonicalLine)))));

        return new FilingSelection(
            GateSixResolutionContract.SelectionRuleId,
            GateSixResolutionContract.Digest,
            GateSixResolutionContract.SelectionStatus,
            breachListDigest,
            selected,
            targetListDigest);
    }

    /// <summary>
    /// One pointer per <c>CIK|accession|primaryDocument</c>. Identical repetitions collapse; repetitions that state a
    /// different form, filing date, report date, acceptance instant or item list are refused. F8.
    /// </summary>
    /// <remarks>
    /// Merging by identifier kept the first pointer's metadata, so a second pointer with another report date could
    /// select a breach under dates the target then did not carry. The selection now has one answer or none.
    /// </remarks>
    private static List<FilingPointer> DistinctPointers(IEnumerable<FilingPointer> filings)
    {
        var groups = filings
            .GroupBy(p => p.Key.Identifier, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var conflicting = groups
            .Where(g => g.Select(PointerStatement).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (conflicting.Count > 0)
        {
            throw new ArgumentException(
                "The same filing is supplied with different index metadata: " + string.Join(", ", conflicting) + ". No selection is made.",
                nameof(filings));
        }

        return groups.Select(g => g.OrderBy(PointerStatement, StringComparer.Ordinal).First()).ToList();
    }

    private static string PointerStatement(FilingPointer filing) =>
        string.Join(
            '|',
            filing.Form,
            CanonicalDate.Text(filing.FilingDate),
            filing.ReportDate is { } report ? CanonicalDate.Text(report) : string.Empty,
            filing.AcceptedAtUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            string.Join(',', filing.Items));
}
