using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// Rule C, on synthetic boundaries and on the repository's held pointers and breaches.
/// </summary>
/// <remarks>
/// The member cases are the ones F6u and F6v measured by hand: exactly five documents across the 23
/// breaches, one each for NGM, ONEM, QUMU, SDC's first breach and SHPW's 2024-07-02 breach, and none for
/// LGIQ. These tests make that measurement executable.
/// </remarks>
public sealed class EventDateIntersectionSelectionTests
{
    private static readonly ContentHash Series = ContentHash.Create(new string('a', 64));

    private static BreachReference Breach(string cik, DateOnly from, DateOnly to) =>
        new(cik, "TEST.US", Series, from, to);

    private static FilingPointer Filing(string cik, string accession, string reportDate, string form = "8-K", string filingDate = "2024-01-10") =>
        FilingPointer.Parse(cik, accession, "doc.htm", form, filingDate, reportDate, "2024-01-10T12:00:00.000Z", "8.01").Filing
            ?? throw new InvalidOperationException("fixture pointer was not eligible");

    // ---------- boundaries ----------

    [Fact]
    public void A_report_date_on_the_lower_boundary_is_selected()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        var selection = EventDateIntersectionSelection.Select([Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-05")], [breach]);

        Assert.Single(selection.Targets);
    }

    [Fact]
    public void A_report_date_on_the_upper_boundary_is_selected()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        var selection = EventDateIntersectionSelection.Select([Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-08")], [breach]);

        Assert.Single(selection.Targets);
    }

    [Fact]
    public void One_day_before_and_one_day_after_are_not_selected()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        var selection = EventDateIntersectionSelection.Select(
            [
                Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-04"),
                Filing(EvidenceFixtures.Sdc, "0000000001-24-000002", "2024-01-09"),
            ],
            [breach]);

        Assert.Empty(selection.Targets);
    }

    [Fact]
    public void Filing_date_and_acceptance_instant_are_never_the_predicate()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        // Filed and accepted inside the interval, reporting an event before it.
        var filedInside = FilingPointer.Parse(
            EvidenceFixtures.Sdc, "0000000001-24-000003", "doc.htm", "8-K", "2024-01-06", "2024-01-02", "2024-01-06T15:00:00.000Z", "1.01").Filing!;

        Assert.Empty(EventDateIntersectionSelection.Select([filedInside], [breach]).Targets);
    }

    [Fact]
    public void A_pointer_without_a_report_date_is_never_selected()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        var noReport = FilingPointer.Parse(
            EvidenceFixtures.Sdc, "0000000001-24-000004", "doc.htm", "8-K", "2024-01-06", "", "2024-01-06T15:00:00.000Z", "8.01").Filing!;

        Assert.Empty(EventDateIntersectionSelection.Select([noReport], [breach]).Targets);
    }

    [Fact]
    public void A_filing_of_another_issuer_is_never_selected_whatever_its_date()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 5), new DateOnly(2024, 1, 8));

        Assert.Empty(EventDateIntersectionSelection.Select([Filing(EvidenceFixtures.Ngm, "0000000001-24-000005", "2024-01-06")], [breach]).Targets);
    }

    [Fact]
    public void Multiple_filings_are_all_selected_with_no_cap_in_the_deterministic_order()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));

        var selection = EventDateIntersectionSelection.Select(
            [
                Filing(EvidenceFixtures.Sdc, "0000000009-24-000001", "2024-01-20"),
                Filing(EvidenceFixtures.Sdc, "0000000003-24-000001", "2024-01-10"),
                Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-10"),
                Filing(EvidenceFixtures.Sdc, "0000000002-24-000001", "2024-01-02"),
                Filing(EvidenceFixtures.Sdc, "0000000004-24-000001", "2024-01-15"),
                Filing(EvidenceFixtures.Sdc, "0000000005-24-000001", "2024-01-16"),
            ],
            [breach]);

        Assert.Equal(
            [
                "0000000002-24-000001",
                "0000000001-24-000001",
                "0000000003-24-000001",
                "0000000004-24-000001",
                "0000000005-24-000001",
                "0000000009-24-000001",
            ],
            selection.Targets.Select(t => t.Key.AccessionNumber));
    }

    [Fact]
    public void Ties_on_report_date_break_by_accession_and_input_order_changes_nothing()
    {
        var breach = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));

        FilingPointer[] filings =
        [
            Filing(EvidenceFixtures.Sdc, "0000000002-24-000001", "2024-01-10"),
            Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-10"),
        ];

        var forward = EventDateIntersectionSelection.Select(filings, [breach]);
        var backward = EventDateIntersectionSelection.Select(filings.Reverse(), [breach]);

        Assert.Equal("0000000001-24-000001", forward.Targets[0].Key.AccessionNumber);
        Assert.Equal(forward.TargetListDigest, backward.TargetListDigest);
        Assert.Equal(forward.BreachListDigest, backward.BreachListDigest);
    }

    [Fact]
    public void A_duplicate_pointer_and_a_filing_reached_by_two_breaches_are_one_target()
    {
        var first = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 10));
        var second = Breach(EvidenceFixtures.Sdc, new DateOnly(2024, 1, 10), new DateOnly(2024, 1, 11));
        var filing = Filing(EvidenceFixtures.Sdc, "0000000001-24-000001", "2024-01-10");

        var selection = EventDateIntersectionSelection.Select([filing, filing], [first, second, first]);

        var target = Assert.Single(selection.Targets);
        Assert.Equal(2, target.BreachIds.Count);
    }

    [Fact]
    public void A_selection_says_it_is_not_an_authorisation_and_carries_nothing_that_could_be_one()
    {
        var selection = EventDateIntersectionSelection.Select([], []);

        Assert.Equal("SELECTION ONLY - NOT AUTHORIZATION", selection.Status);
        Assert.Equal(GateSixResolutionContract.Digest, selection.ContractDigest);
        Assert.Equal("event-date-intersection@1", selection.RuleId);

        var names = typeof(FilingSelection).GetProperties().Select(p => p.Name)
            .Concat(typeof(SelectedFilingTarget).GetProperties().Select(p => p.Name))
            .ToList();

        Assert.DoesNotContain(names, n =>
            n.Contains("Authori", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Approv", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Dispatch", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Consum", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Ceiling", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Ticker", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Symbol", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- the repository's held pointers and breaches ----------

    [Fact]
    public void The_held_rows_reproduce_the_sealed_pilot_pointer_count()
    {
        // The sealed pilot declaration records SelectionInputPointerCount = 546 eligible 8-K pointers for
        // these six CIKs. The fixture also holds 8-K/A rows, which the sealed rule refuses by form.
        var parsed = EvidenceFixtures.PointerRows.Select(r => r.Parse()).ToList();

        Assert.Equal(546, parsed.Count(p => p.IsEligible));
        Assert.All(
            parsed.Where(p => !p.IsEligible),
            p => Assert.Equal([FilingEligibilityRefusal.FormNotExactlyEightK], p.Refusals));
    }

    [Fact]
    public void Across_all_23_held_breaches_rule_c_selects_exactly_five_documents()
    {
        Assert.Equal(23, EvidenceFixtures.BreachEntries.Count);

        var selection = EventDateIntersectionSelection.Select(
            EvidenceFixtures.EligiblePointers(),
            EvidenceFixtures.BreachEntries.Select(b => b.Breach));

        // Ordered by CIK, then report date, then accession: QUMU, ONEM, NGM, SDC, SHPW.
        Assert.Equal(
            [
                "0001493152-22-035853",
                "0001193125-22-199447",
                "0001193125-22-263369",
                "0001775625-23-000112",
                "0001628280-24-030980",
            ],
            selection.Targets.Select(t => t.Key.AccessionNumber));

        Assert.All(selection.Targets, t => Assert.Single(t.BreachIds));
    }

    [Fact]
    public void Ngm_case_selects_the_8k_reporting_2022_10_17()
    {
        var target = Assert.Single(Select(EvidenceFixtures.Ngm).Targets);

        Assert.Equal("0001193125-22-263369", target.Key.AccessionNumber);
        Assert.Equal(new DateOnly(2022, 10, 17), target.ReportDate);
    }

    [Fact]
    public void Onem_case_selects_the_8k_reporting_2022_07_20_although_it_was_filed_after_the_interval()
    {
        var target = Assert.Single(Select(EvidenceFixtures.Onem).Targets);

        Assert.Equal("0001193125-22-199447", target.Key.AccessionNumber);
        Assert.Equal(new DateOnly(2022, 7, 20), target.ReportDate);
        Assert.True(target.FilingDate > new DateOnly(2022, 7, 21), "The filing date lies after the breach, which is why a filing-date rule misses ONEM.");
    }

    [Fact]
    public void Sdc_case_selects_one_document_for_the_first_breach_and_none_for_the_second()
    {
        var breaches = EvidenceFixtures.BreachesOf(EvidenceFixtures.Sdc).ToList();
        var selection = EventDateIntersectionSelection.Select(EvidenceFixtures.EligiblePointers(), breaches);

        var target = Assert.Single(selection.Targets);
        Assert.Equal("0001775625-23-000112", target.Key.AccessionNumber);
        Assert.Equal(new DateOnly(2023, 9, 29), target.ReportDate);

        var first = breaches.Single(b => b.Interval.From == new DateOnly(2023, 9, 29));
        Assert.Equal([first.Id], target.BreachIds);

        // The other SDC 8-K filed 2023-10-02 reports an event dated 2023-09-25, outside both intervals.
        Assert.DoesNotContain(selection.Targets, t => t.Key.AccessionNumber == "0001775625-23-000109");
    }

    [Fact]
    public void Qumu_case_selects_the_merger_agreement_8k_reporting_2022_12_17()
    {
        var target = Assert.Single(Select(EvidenceFixtures.Qumu).Targets);

        Assert.Equal("0001493152-22-035853", target.Key.AccessionNumber);
        Assert.Equal(new DateOnly(2022, 12, 17), target.ReportDate);
    }

    [Fact]
    public void Shpw_case_selects_one_document_for_fifteen_breaches()
    {
        var target = Assert.Single(Select(EvidenceFixtures.Shpw).Targets);

        Assert.Equal("0001628280-24-030980", target.Key.AccessionNumber);
        Assert.Equal(new DateOnly(2024, 7, 2), target.ReportDate);
    }

    [Fact]
    public void Lgiq_case_selects_nothing()
    {
        Assert.Equal(3, EvidenceFixtures.BreachesOf(EvidenceFixtures.Lgiq).Count());
        Assert.Empty(Select(EvidenceFixtures.Lgiq).Targets);
    }

    [Fact]
    public void The_held_selection_fingerprint_is_reproducible()
    {
        var once = EventDateIntersectionSelection.Select(EvidenceFixtures.EligiblePointers(), EvidenceFixtures.BreachEntries.Select(b => b.Breach));
        var again = EventDateIntersectionSelection.Select(
            EvidenceFixtures.EligiblePointers().Reverse(),
            EvidenceFixtures.BreachEntries.Select(b => b.Breach).Reverse());

        Assert.Equal(once.TargetListDigest, again.TargetListDigest);
        Assert.Equal(once.BreachListDigest, again.BreachListDigest);
    }

    private static FilingSelection Select(string cik) =>
        EventDateIntersectionSelection.Select(EvidenceFixtures.EligiblePointers(), EvidenceFixtures.BreachesOf(cik));
}
