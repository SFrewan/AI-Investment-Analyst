using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Ingestion;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// F8.3: the F8.2 candidate-explanation contract - two classifications, Item 1.03 only, the item's own dates, no
/// precedence, never first-wins - and nothing that touches a breach state, Gate 6 or a security.
/// </summary>
public sealed class CandidateExplanationClassifierTests
{
    private static readonly DateTime Now = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ContentHash Series = ContentHash.Create(new string('a', 64));

    /// <summary>SHPW's characterised breach 2024-07-02 → 07-03.</summary>
    private static readonly BreachReference OnTheBankruptcy = Breach(new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 3));

    /// <summary>SHPW's next breach, 2024-07-05 → 07-08.</summary>
    private static readonly BreachReference ThreeDaysLater = Breach(new DateOnly(2024, 7, 5), new DateOnly(2024, 7, 8));

    private static readonly DateOnly July2 = new(2024, 7, 2);

    private static readonly Company Shapeways =
        Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", Now, cik: Cik.Create(EvidenceFixtures.Shpw));

    private static BreachReference Breach(DateOnly from, DateOnly to) => new(EvidenceFixtures.Shpw, "SHPW.US", Series, from, to);

    private static CompanyLinkResult Bound() => CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [Shapeways]);

    private static StatementEvidence Bankruptcy => new(StatementClassification.BankruptcyPetition, "phrase.voluntary-petition@1", "filed a voluntary petition");

    private static StatementEvidence Cessation => new(StatementClassification.CessationOfOperations, "phrase.ceased-operations@1", "ceased operations");

    private static ItemEvidence Item(
        string code,
        DateOnly? eventDate = null,
        DateOnly[]? stated = null,
        EffectiveDateStatement[]? effective = null,
        StatementEvidence[]? statements = null) =>
        new(
            code,
            FilingItemCatalogue.CategoryOf(code),
            eventDate,
            stated ?? (eventDate is { } d ? [d] : []),
            effective ?? [],
            statements ?? []);

    private static FilingDocumentEvidence Document(params ItemEvidence[] items) => FilingFactDigestTests.ShpwEvidence(items: items);

    private static CandidateExplanationClassification Of(
        StatementClassification classification,
        FilingDocumentEvidence evidence,
        BreachReference? breach = null,
        CompanyLinkResult? company = null) =>
        CandidateExplanationClassifier.Classify(breach ?? OnTheBankruptcy, evidence, company ?? Bound())
            .Single(c => c.Classification == classification);

    private static string Canonical(IEnumerable<CandidateExplanationClassification> classifications) =>
        string.Join("\n---\n", classifications.Select(c => c.CanonicalOutput));

    // ---------- vocabulary ----------

    [Fact]
    public void The_vocabulary_is_closed_to_the_two_issuer_classifications_and_item_1_03()
    {
        Assert.Equal(
            [StatementClassification.CessationOfOperations, StatementClassification.BankruptcyPetition],
            CandidateExplanationClassifier.AdmissibleClassifications);
        Assert.Equal("1.03", CandidateExplanationClassifier.AdmissibleItemCode);
        Assert.Equal(FilingItemCategory.BankruptcyOrReceivership, FilingItemCatalogue.CategoryOf(CandidateExplanationClassifier.AdmissibleItemCode));
        Assert.Equal("2e619f3620fa6b00f4c1206ed0c2f9266a776acbe16bea0631b6da01d20167ae", CandidateExplanationClassifier.DecisionDigest);
    }

    [Fact]
    public void A_bankruptcy_petition_stated_in_item_1_03_on_the_breach_date_is_a_candidate_explanation()
    {
        var evidence = Document(Item("1.03", July2, statements: [Bankruptcy]));

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, evidence);

        Assert.Equal(CandidateExplanationStatus.CandidateExplanation, bankruptcy.Status);
        Assert.True(bankruptcy.IsCandidateExplanation);
        Assert.Equal("1.03", bankruptcy.ItemCode);
        Assert.Equal(TemporalCorrespondence.InsideInterval, bankruptcy.Temporal!.Correspondence);
        Assert.Equal([(TemporalDateRole.EventDate, July2)], bankruptcy.Temporal.DatesUsed);
        Assert.Equal(OnTheBankruptcy.Id, bankruptcy.BreachId);
        Assert.Equal(evidence.Key, bankruptcy.Document);
        Assert.Equal(evidence.FactSetDigest, bankruptcy.FactSetDigest);
        Assert.Equal(Shapeways.Id, bankruptcy.CompanyLink.CompanyId);
        Assert.Contains(bankruptcy.FactReferences, f => f.CanonicalLine == "filing-document.item.1.03.statement\tText\tBankruptcyPetition|phrase.voluntary-petition@1");
        Assert.Contains(bankruptcy.FactReferences, f => f.CanonicalLine == "filing-document.item.1.03.event-date\tDate\t2024-07-02");

        Assert.Equal(CandidateExplanationStatus.NoAdmissibleStatement, Of(StatementClassification.CessationOfOperations, evidence).Status);
    }

    [Fact]
    public void A_cessation_of_operations_stated_in_item_1_03_on_the_breach_date_is_a_candidate_explanation()
    {
        var evidence = Document(Item("1.03", July2, statements: [Cessation]));

        Assert.Equal(CandidateExplanationStatus.CandidateExplanation, Of(StatementClassification.CessationOfOperations, evidence).Status);
        Assert.Equal(CandidateExplanationStatus.NoAdmissibleStatement, Of(StatementClassification.BankruptcyPetition, evidence).Status);
    }

    [Fact]
    public void Both_statements_in_one_item_1_03_give_two_classifications_in_a_fixed_order_on_the_same_dates()
    {
        var result = CandidateExplanationClassifier.Classify(OnTheBankruptcy, FilingFactDigestTests.ShpwEvidence(), Bound());

        Assert.Equal([StatementClassification.CessationOfOperations, StatementClassification.BankruptcyPetition], result.Select(r => r.Classification));
        Assert.All(result, r => Assert.Equal(CandidateExplanationStatus.CandidateExplanation, r.Status));
        Assert.All(result, r => Assert.Equal([(TemporalDateRole.EventDate, July2)], r.Temporal!.DatesUsed));
    }

    // ---------- outside item 1.03 ----------

    [Theory]
    [InlineData("1.01")]
    [InlineData("2.03")]
    [InlineData("2.04")]
    [InlineData("8.01")]
    [InlineData("5.03")]
    public void A_bankruptcy_phrase_in_any_other_item_is_evidence_only_even_with_a_single_date_on_the_breach(string code)
    {
        var evidence = Document(Item(code, July2, statements: [Bankruptcy]));

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, evidence);

        Assert.Equal(CandidateExplanationStatus.StatementOutsideAdmissibleItem, bankruptcy.Status);
        Assert.False(bankruptcy.IsCandidateExplanation);
        Assert.Null(bankruptcy.ItemCode);
        Assert.Null(bankruptcy.Temporal);
    }

    [Theory]
    [InlineData("8.01")]
    [InlineData("2.01")]
    [InlineData("5.02")]
    public void A_cessation_phrase_outside_item_1_03_is_evidence_only(string code)
    {
        var evidence = Document(Item(code, July2, statements: [Cessation]));

        Assert.Equal(CandidateExplanationStatus.StatementOutsideAdmissibleItem, Of(StatementClassification.CessationOfOperations, evidence).Status);
    }

    [Fact]
    public void Default_and_acceleration_language_under_item_2_04_beside_a_dated_item_1_03_does_not_lend_its_statement_to_it()
    {
        // Item 1.03 dated on the breach but stating nothing; Item 2.04 stating the phrase. No cross-item borrowing.
        var evidence = Document(
            Item("1.03", July2),
            Item("2.04", statements: [Bankruptcy]));

        Assert.Equal(CandidateExplanationStatus.StatementOutsideAdmissibleItem, Of(StatementClassification.BankruptcyPetition, evidence).Status);
    }

    // ---------- item 9.01 ----------

    [Fact]
    public void An_item_9_01_exhibit_description_never_produces_a_candidate_or_lends_a_date_to_item_1_03()
    {
        var inExhibitIndex = Document(Item(
            "9.01",
            effective: [new EffectiveDateStatement(July2, EffectiveDateQualifier.Effective, "Plan effective July 2, 2024")],
            statements: [Bankruptcy]));

        Assert.Equal(CandidateExplanationStatus.StatementOutsideAdmissibleItem, Of(StatementClassification.BankruptcyPetition, inExhibitIndex).Status);

        var undatedItem = Document(
            Item("1.03", statements: [Bankruptcy]),
            Item("9.01", effective: [new EffectiveDateStatement(July2, EffectiveDateQualifier.Effective, "Petition effective July 2, 2024")]));

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, undatedItem);

        Assert.Equal(CandidateExplanationStatus.NoAdmissibleDate, bankruptcy.Status);
        Assert.Empty(bankruptcy.Temporal!.DatesUsed);
        Assert.DoesNotContain(bankruptcy.FactReferences, f => f.Attribute.StartsWith("filing-document.item.9.01", StringComparison.Ordinal));
    }

    // ---------- dates ----------

    [Fact]
    public void Several_stated_dates_for_the_item_are_refused_and_none_is_chosen_even_when_all_lie_inside()
    {
        var evidence = Document(Item(
            "1.03",
            eventDate: null,
            stated: [new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 3)],
            effective: [new EffectiveDateStatement(July2, EffectiveDateQualifier.Effective, "effective July 2, 2024")],
            statements: [Bankruptcy]));

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, evidence);

        Assert.Equal(CandidateExplanationStatus.SeveralStatedDates, bankruptcy.Status);
        Assert.Null(bankruptcy.Temporal);
        Assert.DoesNotContain(bankruptcy.FactReferences, f => f.Attribute.EndsWith(".event-date", StringComparison.Ordinal));
        Assert.Equal(2, bankruptcy.FactReferences.Count(f => f.Attribute == "filing-document.item.1.03.stated-date"));
    }

    [Fact]
    public void A_date_of_a_different_act_in_another_item_is_not_merged_into_the_item_1_03_date()
    {
        var trusteeAppointed = new DateOnly(2024, 7, 10);

        var evidence = Document(
            Item("1.03", July2, statements: [Bankruptcy]),
            Item("5.02", trusteeAppointed));

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, evidence);

        Assert.Equal(CandidateExplanationStatus.CandidateExplanation, bankruptcy.Status);
        Assert.Equal([(TemporalDateRole.EventDate, July2)], bankruptcy.Temporal!.DatesUsed);
        Assert.DoesNotContain(bankruptcy.FactReferences, f => f.Value == "2024-07-10");

        // And against a breach that only the other act's date would reach, it stays outside.
        var laterBreach = Breach(trusteeAppointed, trusteeAppointed.AddDays(1));
        Assert.Equal(CandidateExplanationStatus.OutsideInterval, Of(StatementClassification.BankruptcyPetition, evidence, laterBreach).Status);
    }

    [Fact]
    public void Filing_report_and_acceptance_dates_inside_the_interval_never_substitute_for_an_item_date()
    {
        var evidence = Document(Item("1.03", statements: [Bankruptcy]));

        Assert.Equal(new DateOnly(2024, 7, 2), evidence.Filing.ReportDate);
        Assert.Equal(new DateOnly(2024, 7, 3), evidence.Filing.FilingDate);
        Assert.NotNull(evidence.Filing.AcceptedAtUtc);
        Assert.Equal(new DateOnly(2024, 7, 2), evidence.Cover.DocumentPeriodEndDate);

        var bankruptcy = Of(StatementClassification.BankruptcyPetition, evidence);

        Assert.Equal(CandidateExplanationStatus.NoAdmissibleDate, bankruptcy.Status);
        Assert.Equal(TemporalCorrespondence.NoAdmissibleDate, bankruptcy.Temporal!.Correspondence);
        Assert.Empty(bankruptcy.Temporal.DatesUsed);
    }

    [Fact]
    public void Item_dates_on_both_sides_of_the_interval_are_ambiguous_and_not_a_candidate()
    {
        var evidence = Document(Item(
            "1.03",
            July2,
            effective: [new EffectiveDateStatement(new DateOnly(2024, 9, 1), EffectiveDateQualifier.Effective, "effective September 1, 2024")],
            statements: [Bankruptcy]));

        Assert.Equal(CandidateExplanationStatus.AmbiguousDates, Of(StatementClassification.BankruptcyPetition, evidence).Status);
    }

    // ---------- company ----------

    [Fact]
    public void Without_a_company_bound_by_cik_there_is_no_candidate()
    {
        var unbound = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, []);

        var result = CandidateExplanationClassifier.Classify(OnTheBankruptcy, FilingFactDigestTests.ShpwEvidence(), unbound);

        Assert.All(result, r => Assert.Equal(CandidateExplanationStatus.CompanyNotBound, r.Status));
        Assert.All(result, r => Assert.Contains("company=not-bound:NoCompany", r.CanonicalOutput, StringComparison.Ordinal));
    }

    [Fact]
    public void A_breach_of_another_issuer_is_refused_rather_than_classified()
    {
        var other = new BreachReference(EvidenceFixtures.Qumu, "QUMU.US", Series, July2, July2);

        Assert.Throws<ArgumentException>(() => CandidateExplanationClassifier.Classify(other, FilingFactDigestTests.ShpwEvidence(), Bound()));
    }

    // ---------- temporal ----------

    [Fact]
    public void The_same_item_1_03_is_a_candidate_for_the_breach_it_overlaps_and_evidence_only_for_the_next()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();

        Assert.All(CandidateExplanationClassifier.Classify(OnTheBankruptcy, evidence, Bound()), r => Assert.True(r.IsCandidateExplanation));

        var later = CandidateExplanationClassifier.Classify(ThreeDaysLater, evidence, Bound());

        Assert.All(later, r => Assert.Equal(CandidateExplanationStatus.OutsideInterval, r.Status));
        Assert.All(later, r => Assert.Equal(TemporalCorrespondence.OutsideInterval, r.Temporal!.Correspondence));
    }

    [Fact]
    public void Both_interval_boundaries_are_inside_under_the_existing_temporal_semantics()
    {
        var evidence = Document(Item("1.03", July2, statements: [Bankruptcy]));

        Assert.True(Of(StatementClassification.BankruptcyPetition, evidence, Breach(July2, July2.AddDays(1))).IsCandidateExplanation);
        Assert.True(Of(StatementClassification.BankruptcyPetition, evidence, Breach(July2.AddDays(-3), July2)).IsCandidateExplanation);
        Assert.False(Of(StatementClassification.BankruptcyPetition, evidence, Breach(July2.AddDays(1), July2.AddDays(2))).IsCandidateExplanation);
    }

    // ---------- determinism ----------

    [Fact]
    public void Identical_duplicate_statements_and_sections_give_the_same_classification()
    {
        var single = Document(Item("1.03", July2, statements: [Bankruptcy, Cessation]));
        var duplicated = Document(
            Item("1.03", July2, statements: [Cessation, Bankruptcy, Bankruptcy]),
            Item("1.03", July2, statements: [Bankruptcy, Cessation]));

        Assert.Equal(single.FactSetDigest, duplicated.FactSetDigest);
        Assert.Equal(
            Canonical(CandidateExplanationClassifier.Classify(OnTheBankruptcy, single, Bound())),
            Canonical(CandidateExplanationClassifier.Classify(OnTheBankruptcy, duplicated, Bound())));
    }

    [Fact]
    public void Item_order_and_the_order_of_breaches_and_documents_do_not_change_the_answer()
    {
        var a = Document(Item("1.03", July2, statements: [Bankruptcy]), Item("2.04"), Item("5.02"));
        var b = Document(Item("5.02"), Item("2.04"), Item("1.03", July2, statements: [Bankruptcy]));

        Assert.Equal(
            Canonical(CandidateExplanationClassifier.Classify(OnTheBankruptcy, a, Bound())),
            Canonical(CandidateExplanationClassifier.Classify(OnTheBankruptcy, b, Bound())));

        var other = FilingFactDigestTests.ShpwEvidence(documentHash: ContentHash.Create(new string('f', 64)), items: [Item("8.01")]);
        var otherKeyed = new FilingDocumentEvidence(
            FilingPointer.Parse(EvidenceFixtures.Shpw, "0001628280-24-028284", "shpw-20240610.htm", "8-K", "2024-06-14", "2024-06-10", "2024-06-14T16:04:09.000Z", "1.01").Filing!,
            other.DocumentHash,
            other.Cover,
            other.RegisteredClasses,
            other.Items,
            "test-parser@1");

        var forward = CandidateExplanationClassifier.Classify(
            [OnTheBankruptcy, ThreeDaysLater],
            [(a, Bound()), (otherKeyed, Bound())]);

        var reversed = CandidateExplanationClassifier.Classify(
            [ThreeDaysLater, OnTheBankruptcy, ThreeDaysLater],
            [(otherKeyed, Bound()), (a, Bound()), (a, Bound())]);

        Assert.Equal(8, forward.Classifications.Count);
        Assert.Empty(forward.ConflictingDocuments);
        Assert.Equal(Canonical(forward.Classifications), Canonical(reversed.Classifications));
        Assert.Single(forward.Classifications, c => c.IsCandidateExplanation);
    }

    [Fact]
    public void Two_different_item_1_03_sections_are_a_conflict_in_either_order_and_never_first_wins()
    {
        var first = Item("1.03", July2, statements: [Bankruptcy]);
        var second = Item("1.03", new DateOnly(2024, 7, 20), statements: [Bankruptcy]);

        var forward = Of(StatementClassification.BankruptcyPetition, Document(first, second));
        var reversed = Of(StatementClassification.BankruptcyPetition, Document(second, first));

        Assert.Equal(CandidateExplanationStatus.ConflictingAdmissibleItems, forward.Status);
        Assert.Equal(forward.CanonicalOutput, reversed.CanonicalOutput);
        Assert.Null(forward.Temporal);
    }

    [Fact]
    public void One_document_identity_supplied_with_different_evidence_is_refused_whatever_the_order()
    {
        var held = FilingFactDigestTests.ShpwEvidence();
        var changedBytes = FilingFactDigestTests.ShpwEvidence(documentHash: ContentHash.Create(new string('9', 64)));
        var unbound = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, []);

        foreach (var documents in new[]
        {
            new[] { (held, Bound()), (changedBytes, Bound()) },
            new[] { (changedBytes, Bound()), (held, Bound()) },
            new[] { (held, Bound()), (held, unbound) },
        })
        {
            var result = CandidateExplanationClassifier.Classify([OnTheBankruptcy], documents);

            Assert.Empty(result.Classifications);
            Assert.Equal(new[] { held.Key }, result.ConflictingDocuments);
        }
    }

    // ---------- shapes of the held evidence ----------

    [Fact]
    public void A_merger_filing_shaped_like_qumus_yields_no_candidate()
    {
        // Item 1.01 with two dated acts and no statement rule; Item 5.03 dated inside; Item 9.01 effective inside.
        var evidence = FilingFactDigestTests.ShpwEvidence(items:
        [
            Item("1.01", eventDate: null, stated: [new DateOnly(2022, 12, 17), new DateOnly(2022, 12, 19)]),
            Item("5.03", new DateOnly(2022, 12, 17), effective: [new EffectiveDateStatement(new DateOnly(2022, 12, 17), EffectiveDateQualifier.Effective, "amendments effective December 17, 2022")]),
            Item("9.01", effective: [new EffectiveDateStatement(new DateOnly(2022, 12, 17), EffectiveDateQualifier.Effective, "Amendments effective December 17, 2022")]),
        ]);

        var result = CandidateExplanationClassifier.Classify(Breach(new DateOnly(2022, 12, 16), new DateOnly(2022, 12, 19)), evidence, Bound());

        Assert.All(result, r => Assert.Equal(CandidateExplanationStatus.NoAdmissibleStatement, r.Status));
    }

    // ---------- boundaries ----------

    [Fact]
    public void No_output_carries_a_resolution_cause_attribution_or_market_status_term()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var outputs = CandidateExplanationClassifier.Classify(OnTheBankruptcy, evidence, Bound())
            .Concat(CandidateExplanationClassifier.Classify(ThreeDaysLater, evidence, CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [])))
            .Select(c => c.CanonicalOutput.ToUpperInvariant())
            .ToList();

        string[] forbidden = ["RESOLVED", "CAUSE", "ATTRIBUT", "EXPLAINED", "TRADING-CESSATION", "TRADINGCESSATION", "SUSPEN", "DELIST", "SPLIT", "CLEARED", "S5A", "S5B", "S6"];

        Assert.All(outputs, o => Assert.All(forbidden, term => Assert.DoesNotContain(term, o, StringComparison.Ordinal)));
        Assert.DoesNotContain(Enum.GetNames<CandidateExplanationStatus>(), n => forbidden.Any(t => n.ToUpperInvariant().Contains(t, StringComparison.Ordinal)));
    }

    [Fact]
    public void Classification_adds_no_breach_state_and_leaves_the_coverage_evaluator_and_its_verdicts_unchanged()
    {
        var parameters = typeof(CoverageEvaluation).GetMethod(nameof(CoverageEvaluation.Evaluate))!.GetParameters().Select(p => p.Name).ToList();
        var states = Enum.GetNames<BreachEvidenceState>();

        CoverageVerdict Verdict(bool refused) => CoverageEvaluation.Evaluate(
            acquirable: true,
            sessions: [July2, July2.AddDays(1)],
            spanFrom: July2,
            spanTo: July2.AddDays(1),
            refusedAsDiscontinuous: refused);

        var before = (Verdict(true), Verdict(false));

        foreach (var breach in EvidenceFixtures.BreachesOf(EvidenceFixtures.Shpw))
        {
            _ = CandidateExplanationClassifier.Classify(breach, FilingFactDigestTests.ShpwEvidence(), Bound());
        }

        var after = (Verdict(true), Verdict(false));

        Assert.Equal(["acquirable", "sessions", "spanFrom", "spanTo", "refusedAsDiscontinuous", "wasRequested"], parameters);
        Assert.Equal(["Unknown", "Candidate", "EvidencedEvent", "CompanyBound", "TemporallyLinked"], states);
        Assert.Equal(before.Item1.IsFault, after.Item1.IsFault);
        Assert.Equal(before.Item1.Faults, after.Item1.Faults);
        Assert.Equal([CoverageEvaluation.UnexplainedDiscontinuity], after.Item1.Faults);
        Assert.Equal(before.Item2.Faults, after.Item2.Faults);
        Assert.Equal(0, CoverageEvaluation.FaultThreshold);
        Assert.Equal(0.5m, GateSixResolutionContract.UnexplainedMoveRatio);
    }

    [Fact]
    public void The_classification_names_a_company_and_no_security_listing_or_corporate_action()
    {
        var propertyTypes = typeof(CandidateExplanationClassification).GetProperties()
            .Select(p => Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType)
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        Assert.DoesNotContain(propertyTypes, n =>
            n.Contains("Securit", StringComparison.Ordinal)
            || n.Contains("Listing", StringComparison.Ordinal)
            || n.Contains("CorporateAction", StringComparison.Ordinal)
            || n.Contains("Venue", StringComparison.Ordinal)
            || n.Contains("Coverage", StringComparison.Ordinal));

        Assert.Contains(typeof(CompanyLinkResult).FullName, propertyTypes);
    }
}
