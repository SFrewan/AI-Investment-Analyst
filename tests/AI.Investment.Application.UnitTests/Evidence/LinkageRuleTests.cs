using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Securities;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>Company linkage by CIK, and the temporal contract - each refusing what F6v refuses.</summary>
public sealed class LinkageRuleTests
{
    private static readonly DateTime Now = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    private static Company CompanyWith(string? cik, string name = "Shapeways Holdings, Inc.") =>
        Company.Create(CompanyId.New(), name, Now, cik: cik is null ? null : Cik.Create(cik));

    // ---------- company ----------

    [Fact]
    public void An_exact_cik_binds_exactly_one_company()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var other = CompanyWith(EvidenceFixtures.Qumu, "Qumu Corp");

        var result = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, EvidenceFixtures.Shpw, [other, shapeways]);

        Assert.True(result.IsResolved);
        Assert.Equal(shapeways.Id, result.CompanyId);
    }

    [Fact]
    public void A_missing_company_is_unresolved_and_nothing_is_created()
    {
        var companies = new List<Company> { CompanyWith(EvidenceFixtures.Qumu) };

        var result = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, companies);

        Assert.False(result.IsResolved);
        Assert.Equal(CompanyLinkFailure.NoCompany, result.Failure);
        Assert.Single(companies);
    }

    [Fact]
    public void A_missing_or_invalid_cik_is_unresolved()
    {
        var companies = new[] { CompanyWith(EvidenceFixtures.Shpw) };

        Assert.Equal(CompanyLinkFailure.MissingCik, CompanyCikLinkage.Link(null, null, companies).Failure);
        Assert.Equal(CompanyLinkFailure.MissingCik, CompanyCikLinkage.Link("  ", null, companies).Failure);
        Assert.Equal(CompanyLinkFailure.InvalidCik, CompanyCikLinkage.Link("1784851", null, companies).Failure);
    }

    [Fact]
    public void A_cover_cik_that_disagrees_with_the_subject_is_unresolved_and_neither_is_preferred()
    {
        var companies = new[] { CompanyWith(EvidenceFixtures.Shpw), CompanyWith(EvidenceFixtures.Qumu) };

        var result = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, EvidenceFixtures.Qumu, companies);

        Assert.Equal(CompanyLinkFailure.ConflictingCik, result.Failure);
        Assert.Null(result.CompanyId);
    }

    [Fact]
    public void Two_companies_claiming_one_cik_are_a_conflicting_identity()
    {
        var result = CompanyCikLinkage.Link(
            EvidenceFixtures.Shpw,
            null,
            [CompanyWith(EvidenceFixtures.Shpw), CompanyWith(EvidenceFixtures.Shpw, "Shapeways duplicate")]);

        Assert.Equal(CompanyLinkFailure.ConflictingIdentity, result.Failure);
    }

    [Fact]
    public void A_name_match_without_the_cik_never_binds()
    {
        var result = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [CompanyWith(null, "SHAPEWAYS HOLDINGS, INC.")]);

        Assert.Equal(CompanyLinkFailure.NoCompany, result.Failure);
    }

    [Fact]
    public void The_same_company_binds_whatever_symbols_its_registered_classes_state()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var evidence = FilingFactDigestTests.ShpwEvidence();

        Assert.Equal(["SHPW", "SHPWW"], evidence.RegisteredClasses.Select(c => c.TradingSymbol));
        Assert.Equal(shapeways.Id, CompanyCikLinkage.Link(evidence, [shapeways]).CompanyId);
    }

    [Fact]
    public void The_linkage_rule_accepts_no_name_ticker_or_symbol_argument()
    {
        var parameters = typeof(CompanyCikLinkage).GetMethods()
            .Where(m => m.DeclaringType == typeof(CompanyCikLinkage))
            .SelectMany(m => m.GetParameters())
            .Select(p => p.Name!)
            .ToList();

        Assert.DoesNotContain(parameters, n =>
            n.Contains("name", StringComparison.OrdinalIgnoreCase)
            || n.Contains("ticker", StringComparison.OrdinalIgnoreCase)
            || n.Contains("symbol", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- temporal ----------

    private static readonly BreachInterval Interval = new(new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 3));

    private static TemporalEvidence Dates(
        DateOnly? filing = null,
        DateTime? accepted = null,
        DateOnly? report = null,
        DateOnly? eventDate = null,
        DateOnly[]? effective = null,
        DateOnly[]? stated = null) =>
        new(filing, accepted, report, eventDate, effective ?? [], stated ?? []);

    [Fact]
    public void Both_boundaries_are_inside_and_the_days_beyond_are_outside()
    {
        foreach (var inside in new[] { new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 3) })
        {
            Assert.Equal(
                TemporalCorrespondence.InsideInterval,
                TemporalLinkEvaluator.Evaluate(TemporalLinkPurpose.BreachCorrespondence, Interval, Dates(eventDate: inside)).Correspondence);
        }

        foreach (var outside in new[] { new DateOnly(2024, 7, 1), new DateOnly(2024, 7, 4) })
        {
            Assert.Equal(
                TemporalCorrespondence.OutsideInterval,
                TemporalLinkEvaluator.Evaluate(TemporalLinkPurpose.BreachCorrespondence, Interval, Dates(eventDate: outside)).Correspondence);
        }
    }

    [Fact]
    public void Selection_reads_only_the_report_date()
    {
        var inside = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.Selection,
            Interval,
            Dates(filing: new DateOnly(2024, 7, 10), accepted: new DateTime(2024, 7, 10, 12, 0, 0, DateTimeKind.Utc), report: new DateOnly(2024, 7, 2), eventDate: new DateOnly(2024, 8, 1)));

        Assert.Equal(TemporalCorrespondence.InsideInterval, inside.Correspondence);
        Assert.Equal([(TemporalDateRole.ReportDate, new DateOnly(2024, 7, 2))], inside.DatesUsed);
    }

    [Fact]
    public void Correspondence_never_substitutes_the_report_date_filing_date_or_acceptance_instant()
    {
        var result = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.BreachCorrespondence,
            Interval,
            Dates(
                filing: new DateOnly(2024, 7, 3),
                accepted: new DateTime(2024, 7, 2, 21, 45, 28, DateTimeKind.Utc),
                report: new DateOnly(2024, 7, 2)));

        Assert.Equal(TemporalCorrespondence.NoAdmissibleDate, result.Correspondence);
        Assert.Empty(result.DatesUsed);
    }

    [Fact]
    public void Several_stated_dates_without_a_single_event_date_are_not_admissible()
    {
        var result = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.BreachCorrespondence,
            Interval,
            Dates(stated: [new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 19)]));

        Assert.Equal(TemporalCorrespondence.NoAdmissibleDate, result.Correspondence);
    }

    [Fact]
    public void Event_and_effective_dates_on_both_sides_are_ambiguous()
    {
        var result = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.BreachCorrespondence,
            Interval,
            Dates(eventDate: new DateOnly(2024, 7, 2), effective: [new DateOnly(2024, 9, 1)]));

        Assert.Equal(TemporalCorrespondence.Ambiguous, result.Correspondence);
        Assert.Equal(2, result.DatesUsed.Count);
    }

    [Fact]
    public void An_unstated_purpose_and_an_inverted_interval_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TemporalLinkEvaluator.Evaluate(TemporalLinkPurpose.Unknown, Interval, Dates(report: new DateOnly(2024, 7, 2))));

        Assert.Throws<ArgumentException>(() => new BreachInterval(new DateOnly(2024, 7, 3), new DateOnly(2024, 7, 2)));
    }

    // ---------- eligibility ----------

    [Fact]
    public void The_sealed_eligibility_rule_refuses_every_failing_part_at_once()
    {
        var refused = FilingPointer.Parse("1784851", "000162828024030980", "xslF345X03/doc4.xml", "8-K/A", "07/03/2024", "2024-07-02", null, null);

        Assert.False(refused.IsEligible);
        Assert.Equal(
            [
                FilingEligibilityRefusal.CikNotTenDigits,
                FilingEligibilityRefusal.AccessionNotDashedForm,
                FilingEligibilityRefusal.PrimaryDocumentNotAddressable,
                FilingEligibilityRefusal.FormNotExactlyEightK,
                FilingEligibilityRefusal.FilingDateNotIso,
            ],
            refused.Refusals);
    }

    [Theory]
    [InlineData("doc?.htm")]
    [InlineData("doc#1.htm")]
    [InlineData("..htm")]
    [InlineData("a\\b.htm")]
    public void A_query_fragment_dot_segment_or_separator_is_not_addressable(string document)
    {
        var refused = FilingPointer.Parse(EvidenceFixtures.Shpw, "0001628280-24-030980", document, "8-K", "2024-07-03", null, null, null);

        Assert.Contains(FilingEligibilityRefusal.PrimaryDocumentNotAddressable, refused.Refusals);
    }

    // ---------- security binding: SHPW / SHPWW ----------

    private static readonly RegisteredClassStatement Common =
        new("Common stock, par value $0.0001", "SHPW", "The NASDAQ Stock Market LLC", "us-gaap:CommonStockMember");

    private static readonly RegisteredClassStatement Warrants =
        new("Warrants to purchase Common Stock", "SHPWW", "The NASDAQ Stock Market LLC", "us-gaap:WarrantMember");

    [Fact]
    public void Shpw_and_shpww_are_unresolved_when_no_security_is_held_and_nothing_is_created()
    {
        var company = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [CompanyWith(EvidenceFixtures.Shpw)]);
        var candidates = new List<SecurityBindingCandidate>();

        Assert.Equal(SecurityBindingFailure.NoCandidateSecurity, SecurityBindingRule.Bind(company, Common, candidates).Failure);
        Assert.Equal(SecurityBindingFailure.NoCandidateSecurity, SecurityBindingRule.Bind(company, Warrants, candidates).Failure);
        Assert.Empty(candidates);
    }

    [Fact]
    public void Two_securities_without_a_recorded_class_are_unresolved_and_never_collapsed_by_symbol()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var company = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [shapeways]);

        SecurityBindingCandidate[] candidates =
        [
            new(SecurityId.New(), shapeways.Id, null, true),
            new(SecurityId.New(), shapeways.Id, null, true),
        ];

        Assert.Equal(SecurityBindingFailure.NoRecordedClass, SecurityBindingRule.Bind(company, Common, candidates).Failure);
        Assert.Equal(SecurityBindingFailure.NoRecordedClass, SecurityBindingRule.Bind(company, Warrants, candidates).Failure);
    }

    [Fact]
    public void With_recorded_classes_common_and_warrants_bind_to_two_distinct_securities_by_title()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var company = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [shapeways]);
        var common = SecurityId.New();
        var warrants = SecurityId.New();

        SecurityBindingCandidate[] candidates =
        [
            new(common, shapeways.Id, "Common stock, par value $0.0001", true),
            new(warrants, shapeways.Id, "Warrants to purchase Common Stock", true),
        ];

        var commonBinding = SecurityBindingRule.Bind(company, Common, candidates);
        var warrantBinding = SecurityBindingRule.Bind(company, Warrants, candidates);

        Assert.Equal(common, commonBinding.SecurityId);
        Assert.Equal(warrants, warrantBinding.SecurityId);
        Assert.NotEqual(commonBinding.SecurityId, warrantBinding.SecurityId);

        // Swapping the symbols changes nothing: the symbol takes no part in the binding.
        var swapped = SecurityBindingRule.Bind(company, Common with { TradingSymbol = "SHPWW" }, candidates);
        Assert.Equal(common, swapped.SecurityId);
    }

    [Fact]
    public void Two_securities_recording_the_same_class_are_ambiguous_not_a_best_guess()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var company = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [shapeways]);

        SecurityBindingCandidate[] candidates =
        [
            new(SecurityId.New(), shapeways.Id, "Common stock, par value $0.0001", true),
            new(SecurityId.New(), shapeways.Id, "COMMON STOCK,  par value $0.0001", true),
        ];

        var result = SecurityBindingRule.Bind(company, Common, candidates);

        Assert.False(result.IsResolved);
        Assert.True(result.IsAmbiguous);
    }

    [Fact]
    public void A_security_not_resolved_at_the_statement_date_or_of_another_company_never_binds()
    {
        var shapeways = CompanyWith(EvidenceFixtures.Shpw);
        var company = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [shapeways]);

        Assert.Equal(
            SecurityBindingFailure.NoResolvedIdentifierAssertion,
            SecurityBindingRule.Bind(company, Common, [new(SecurityId.New(), shapeways.Id, "Common stock, par value $0.0001", false)]).Failure);

        Assert.Equal(
            SecurityBindingFailure.NoCandidateSecurity,
            SecurityBindingRule.Bind(company, Common, [new(SecurityId.New(), CompanyId.New(), "Common stock, par value $0.0001", true)]).Failure);

        Assert.Equal(
            SecurityBindingFailure.CompanyUnresolved,
            SecurityBindingRule.Bind(CompanyCikLinkage.Link(null, null, []), Common, []).Failure);
    }

    [Fact]
    public void The_binding_candidate_carries_no_symbol_so_no_ticker_can_be_a_key()
    {
        Assert.DoesNotContain(
            typeof(SecurityBindingCandidate).GetProperties().Select(p => p.Name),
            n => n.Contains("Symbol", StringComparison.OrdinalIgnoreCase) || n.Contains("Ticker", StringComparison.OrdinalIgnoreCase));
    }
}
