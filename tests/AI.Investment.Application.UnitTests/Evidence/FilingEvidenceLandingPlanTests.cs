using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// The F7 landing rules without a database: seals, links, the F6y D2 exclusion, the 8,000-character boundary and
/// the comparison with held rows that stops anything being overwritten.
/// </summary>
public sealed class FilingEvidenceLandingPlanTests
{
    private static readonly DateTime Now = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Retrieved = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Accepted = new(2024, 7, 2, 21, 45, 28, DateTimeKind.Utc);

    private static readonly BreachReference Breach = new(
        EvidenceFixtures.Shpw, "SHPW.US", ContentHash.Create(new string('a', 64)), new DateOnly(2024, 7, 1), new DateOnly(2024, 7, 3));

    private static readonly KnowableBreach Knowable = new(Breach, new DateTime(2024, 7, 4, 0, 0, 0, DateTimeKind.Utc));

    private static CompanyLinkResult Bound() =>
        CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", Now, cik: Cik.Create(EvidenceFixtures.Shpw))]);

    private static CompanyLinkResult Unbound() => CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, []);

    private static List<SecurityLink> SecurityLinks(FilingDocumentEvidence evidence, CompanyLinkResult company) =>
        evidence.RegisteredClasses.Select(c => new SecurityLink(c, SecurityBindingRule.Bind(company, c, []))).ToList();

    private static FilingEvidenceLandingSet Set(FilingDocumentEvidence evidence, CompanyLinkResult company, params KnowableBreach[] breaches)
    {
        var composition = FilingEvidenceLandingPlanner.Compose(evidence, Retrieved, breaches, company, SecurityLinks(evidence, company));

        Assert.True(composition.IsComposed, composition.Detail);

        return composition.Set!;
    }

    private static ItemEvidence ExhibitIndex(DateOnly stated) =>
        new("9.01", FilingItemCategory.FinancialStatementsAndExhibits, stated, [stated], [new EffectiveDateStatement(stated, EffectiveDateQualifier.Effective, "Exhibit 99.1 dated July 2, 2024")], []);

    private static ItemEvidence Governance(DateOnly? eventDate) =>
        new("5.02", FilingItemCategory.OfficerOrDirectorChange, eventDate, eventDate is { } d ? [d] : [], [], []);

    // ---------- 3, 4: immutable fact-set seal and its digest ----------

    [Fact]
    public void The_fact_set_seal_is_the_digest_of_the_document_bytes_at_the_acceptance_instant()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var seal = FilingFactSetSeal.Compose(evidence)!;

        Assert.Equal("test-parser", seal.RuleId);
        Assert.Equal("1", seal.RuleVersion);
        Assert.Equal([evidence.DocumentHash], seal.Inputs);
        Assert.Equal(FilingFactDigest.CanonicalText(evidence.Facts), seal.OutputCanonical);
        Assert.Equal(evidence.FactSetDigest, seal.OutputContentHash);
        Assert.Equal(Accepted, seal.AsOfUtc);

        var recorded = seal.ToDetermination(DeterminationId.New(), Now);

        Assert.Equal(ClaimKind.Calculation, recorded.Kind);
        Assert.Equal(evidence.FactSetDigest, recorded.OutputContentHash);
        Assert.True(seal.HasKeyOf(recorded));
        Assert.False(typeof(Determination).GetProperty(nameof(Determination.OutputCanonical))!.SetMethod?.IsPublic ?? false);
    }

    [Fact]
    public void The_same_evidence_composes_byte_identical_seals_and_links_every_time()
    {
        var first = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);
        var second = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);

        Assert.Equal(first.Seals.Select(s => s.OutputContentHash), second.Seals.Select(s => s.OutputContentHash));
        Assert.Equal(first.Seals.Select(s => s.InputsHash), second.Seals.Select(s => s.InputsHash));
    }

    [Fact]
    public void A_filing_without_an_acceptance_instant_is_refused_rather_than_given_a_guessed_instant()
    {
        var pointer = FilingPointer.Parse(EvidenceFixtures.Shpw, "0001628280-24-030980", "shpw-20240702.htm", "8-K", "2024-07-03", "2024-07-02", null, "1.03").Filing!;
        var original = FilingFactDigestTests.ShpwEvidence();
        var evidence = new FilingDocumentEvidence(pointer, original.DocumentHash, original.Cover, original.RegisteredClasses, original.Items, original.ParserId);

        var composition = FilingEvidenceLandingPlanner.Compose(evidence, Retrieved, [Knowable], Unbound(), []);

        Assert.False(composition.IsComposed);
        Assert.Equal(FilingLandingRefusal.NoAcceptanceInstant, composition.Refusal);
    }

    // ---------- 19: the 8,000-character boundary ----------

    [Fact]
    public void A_fact_set_of_exactly_8000_characters_is_sealed_and_one_more_is_refused_without_truncation()
    {
        var at8000 = EvidenceOfFactSetLength(Determination.MaxOutputLength);
        var at8001 = EvidenceOfFactSetLength(Determination.MaxOutputLength + 1);

        Assert.Equal(8000, FilingFactDigest.CanonicalText(at8000.Facts).Length);
        Assert.Equal(8001, FilingFactDigest.CanonicalText(at8001.Facts).Length);

        var accepted = FilingEvidenceLandingPlanner.Compose(at8000, Retrieved, [], Unbound(), []);
        var refused = FilingEvidenceLandingPlanner.Compose(at8001, Retrieved, [], Unbound(), []);

        Assert.True(accepted.IsComposed);
        Assert.Equal(8000, accepted.Set!.FactSetSeal.ToDetermination(DeterminationId.New(), Now).OutputCanonical.Length);

        Assert.False(refused.IsComposed);
        Assert.Equal(FilingLandingRefusal.FactSetTooLarge, refused.Refusal);
        Assert.Contains("8001", refused.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_link_beyond_8000_characters_is_refused_as_a_whole_document()
    {
        var items = Enumerable.Range(0, 80).Select(_ => Governance(new DateOnly(2024, 7, 2))).ToList();
        var evidence = FilingFactDigestTests.ShpwEvidence(items: items);

        var composition = FilingEvidenceLandingPlanner.Compose(evidence, Retrieved, [Knowable], Bound(), SecurityLinks(evidence, Bound()));

        Assert.False(composition.IsComposed);
        Assert.Equal(FilingLandingRefusal.LinkTooLarge, composition.Refusal);
    }

    // ---------- 12: Item 9.01 exclusion ----------

    [Fact]
    public void An_exhibit_index_date_inside_the_interval_is_not_evaluated_and_never_raises_the_state()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence(items: [Governance(null), ExhibitIndex(new DateOnly(2024, 7, 2))]);

        var link = BreachDocumentLinker.Compose(Knowable, evidence, Bound(), SecurityLinks(evidence, Bound()));

        var exhibit = link.Items.Single(i => i.Item.Code == "9.01");
        Assert.Equal(TemporalAdmissibility.InadmissibleExhibitIndex, exhibit.Admissibility);
        Assert.Null(exhibit.Temporal);
        Assert.Equal(BreachEvidenceState.CompanyBound, link.State);
        Assert.Contains("item=9.01|scope=Disclosure|purpose=BreachCorrespondence|relation=NotEvaluated|dates=|admissibility=inadmissible-f6y-d2", link.Seal.OutputCanonical.Split('\n'));
        Assert.DoesNotContain(link.Seal.OutputCanonical.Split('\n'), l => l.StartsWith("item=9.01", StringComparison.Ordinal) && l.Contains("InsideInterval", StringComparison.Ordinal));

        // The fact itself is kept: the exhibit index is still recorded in the fact set.
        Assert.Contains(evidence.Facts, f => f.Attribute == "filing-document.item" && f.Value == "9.01");
    }

    [Fact]
    public void The_admissibility_rule_classifies_by_item_category_alone()
    {
        Assert.Equal(TemporalAdmissibility.InadmissibleExhibitIndex, GateSixTemporalAdmissibility.Of(ExhibitIndex(new DateOnly(2024, 7, 2))));
        Assert.Equal(TemporalAdmissibility.Admissible, GateSixTemporalAdmissibility.Of(Governance(null)));
    }

    // ---------- 8, 11, 14, 16: company, temporal, aggregation, no resolution ----------

    [Fact]
    public void One_link_per_breach_and_document_carries_every_item_the_cik_and_the_temporal_lines()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence(items: [FilingFactDigestTests.ShpwEvidence().Items[0], Governance(new DateOnly(2024, 6, 1)), ExhibitIndex(new DateOnly(2024, 7, 2))]);
        var company = Bound();

        var link = BreachDocumentLinker.Compose(Knowable, evidence, company, SecurityLinks(evidence, company));
        var lines = link.Seal.OutputCanonical.Split('\n');

        Assert.Equal("gate6.breach-evidence-link", link.Seal.RuleId);
        Assert.Equal("2", link.Seal.RuleVersion);
        Assert.Equal([Breach.SeriesPayloadHash, Breach.Id, evidence.DocumentHash, evidence.FactSetDigest], link.Seal.Inputs);
        Assert.Equal(Knowable.KnowableAtUtc, link.Seal.AsOfUtc);
        Assert.Equal(3, link.Items.Count);
        Assert.Equal(3, lines.Count(l => l.StartsWith("item=", StringComparison.Ordinal)));
        Assert.Contains($"company-link=resolved|cik={EvidenceFixtures.Shpw}|cover-cik={EvidenceFixtures.Shpw}|company={company.CompanyId}|reason=None", lines);
        Assert.Contains("item=1.03|scope=IssuerEvent|purpose=BreachCorrespondence|relation=InsideInterval|dates=EventDate:2024-07-02|admissibility=admissible", lines);
        Assert.Contains("item=5.02|scope=Governance|purpose=BreachCorrespondence|relation=OutsideInterval|dates=EventDate:2024-06-01|admissibility=admissible", lines);
        Assert.Equal("state=TemporallyLinked", lines[^1]);
        Assert.Equal("breach=" + Breach.Id.Value, lines[2]);
    }

    [Fact]
    public void An_unbound_company_leaves_the_link_at_evidence_whatever_the_dates_say()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();

        var link = BreachDocumentLinker.Compose(Knowable, evidence, Unbound(), SecurityLinks(evidence, Unbound()));

        Assert.Equal(BreachEvidenceState.EvidencedEvent, link.State);
        Assert.Contains($"company-link=unresolved|cik={EvidenceFixtures.Shpw}|cover-cik={EvidenceFixtures.Shpw}|company=|reason=NoCompany", link.Seal.OutputCanonical.Split('\n'));
    }

    [Fact]
    public void The_link_is_as_of_the_later_of_acceptance_and_the_breach_close_publication()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var early = new KnowableBreach(Breach, new DateTime(2024, 7, 2, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(Accepted, BreachDocumentLinker.Compose(early, evidence, Unbound(), []).Seal.AsOfUtc);
        Assert.Equal(Knowable.KnowableAtUtc, BreachDocumentLinker.Compose(Knowable, evidence, Unbound(), []).Seal.AsOfUtc);
    }

    [Fact]
    public void The_breach_seal_output_hash_is_the_breach_id()
    {
        var seal = BreachSeal.Compose(Knowable);

        Assert.Equal(Breach.Id, seal.OutputContentHash);
        Assert.Equal([Breach.SeriesPayloadHash], seal.Inputs);
        Assert.Equal(Knowable.KnowableAtUtc, seal.AsOfUtc);
    }

    [Fact]
    public void Only_the_issuers_breaches_are_linked_and_a_repeated_breach_is_linked_once()
    {
        var other = new KnowableBreach(
            new BreachReference(EvidenceFixtures.Qumu, "QUMU.US", ContentHash.Create(new string('b', 64)), new DateOnly(2024, 7, 1), new DateOnly(2024, 7, 2)),
            Knowable.KnowableAtUtc);

        var set = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable, Knowable, other);

        Assert.Single(set.Links);
        Assert.Single(set.BreachSeals);
        Assert.Equal(3, set.Seals.Count);
    }

    [Fact]
    public void Two_breaches_from_one_series_both_closed_before_acceptance_get_two_distinct_link_keys()
    {
        var series = ContentHash.Create(new string('a', 64));
        var closedEarly = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var first = new KnowableBreach(new BreachReference(EvidenceFixtures.Shpw, "SHPW.US", series, new DateOnly(2024, 5, 1), new DateOnly(2024, 5, 2)), closedEarly);
        var second = new KnowableBreach(new BreachReference(EvidenceFixtures.Shpw, "SHPW.US", series, new DateOnly(2024, 5, 8), new DateOnly(2024, 5, 9)), closedEarly.AddDays(7));

        var set = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), first, second);

        Assert.Equal(2, set.Links.Count);
        Assert.All(set.Links, l => Assert.Equal(Accepted, l.Seal.AsOfUtc));
        Assert.NotEqual(set.Links[0].Seal.InputsHash, set.Links[1].Seal.InputsHash);

        var plan = FilingEvidenceLandingPlanner.Diff(set, [], [], []).Plan!;
        Assert.Equal(2, plan.SealsToRecord.Count(s => s.RuleId == BreachDocumentLinker.RuleId));
    }

    [Fact]
    public void Seals_of_one_set_that_share_a_key_with_different_outputs_are_refused_rather_than_one_being_dropped()
    {
        var set = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);
        var link = set.Links[0].Seal;
        var twin = set.Links[0] with { Seal = link with { OutputCanonical = link.OutputCanonical + "\nother" } };
        var colliding = set with { Links = [set.Links[0], twin] };

        var diff = FilingEvidenceLandingPlanner.Diff(colliding, [], [], []);

        Assert.False(diff.IsPlanned);
        Assert.Equal(FilingLandingRefusal.SealConflict, diff.Refusal);
    }

    [Fact]
    public void No_link_state_beyond_s4_can_be_composed()
    {
        Assert.Equal(
            [BreachEvidenceState.Unknown, BreachEvidenceState.Candidate, BreachEvidenceState.EvidencedEvent, BreachEvidenceState.CompanyBound, BreachEvidenceState.TemporallyLinked],
            Enum.GetValues<BreachEvidenceState>());

        Assert.DoesNotContain(Enum.GetNames<FilingLandingRefusal>(), n => n.Contains("Resolved", StringComparison.Ordinal));
    }

    // ---------- 9, 10: unresolved security, SHPW / SHPWW ----------

    [Fact]
    public void Shpw_and_shpww_stay_two_unresolved_security_lines_keyed_by_title_never_symbol()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var company = Bound();

        var lines = BreachDocumentLinker.Compose(Knowable, evidence, company, SecurityLinks(evidence, company)).Seal.OutputCanonical.Split('\n');

        Assert.Equal(
            [
                "security-link[class=Common stock, par value $0.0001]=unresolved|security=|reason=NoCandidateSecurity",
                "security-link[class=Warrants to purchase Common Stock]=unresolved|security=|reason=NoCandidateSecurity",
            ],
            lines.Where(l => l.StartsWith("security-link", StringComparison.Ordinal)));

        Assert.DoesNotContain(lines, l => l.StartsWith("security-link", StringComparison.Ordinal) && l.Contains("SHPW", StringComparison.Ordinal));

        var swapped = FilingFactDigestTests.ShpwEvidence(classes:
        [
            new RegisteredClassStatement("Common stock, par value $0.0001", "SHPWW", "The NASDAQ Stock Market LLC", "us-gaap:CommonStockMember"),
            new RegisteredClassStatement("Warrants to purchase Common Stock", "SHPW", "The NASDAQ Stock Market LLC", "us-gaap:WarrantMember"),
        ]);

        var swappedLines = BreachDocumentLinker.Compose(Knowable, swapped, company, SecurityLinks(swapped, company)).Seal.OutputCanonical.Split('\n');

        Assert.Equal(
            lines.Where(l => l.StartsWith("security-link", StringComparison.Ordinal)),
            swappedLines.Where(l => l.StartsWith("security-link", StringComparison.Ordinal)));
    }

    // ---------- observations ----------

    [Fact]
    public void Only_document_stated_facts_become_observations_and_index_metadata_stays_in_the_seal()
    {
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var set = Set(evidence, Unbound());

        Assert.All(set.Observations, o => Assert.StartsWith("filing-document.", o.Attribute, StringComparison.Ordinal));
        Assert.Equal(evidence.Facts.Count(f => f.Attribute.StartsWith("filing-document.", StringComparison.Ordinal)), set.Observations.Count);
        Assert.Contains(evidence.Facts, f => f.Attribute == "filing.accepted-at");
        Assert.Contains("filing.accepted-at", set.FactSetSeal.OutputCanonical, StringComparison.Ordinal);
        Assert.All(set.Observations, o =>
        {
            Assert.Equal("FilingDocument", o.Subject.Kind);
            Assert.Equal(evidence.Key.Identifier, o.Subject.Identifier);
            Assert.Equal(Accepted, o.Provenance.PublishedAtUtc);
            Assert.Equal(evidence.Key.AccessionNumber, o.Provenance.SourceRecordId);
        });
    }

    // ---------- idempotency, as a comparison with held rows ----------

    [Fact]
    public void Held_seals_with_equal_outputs_and_held_observations_leave_an_empty_plan()
    {
        var set = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);
        var held = set.Seals.Select(s => s.ToDetermination(DeterminationId.New(), Now)).ToList();

        var diff = FilingEvidenceLandingPlanner.Diff(set, [held[0]], held, set.Observations);

        Assert.True(diff.IsPlanned);
        Assert.True(diff.Plan!.IsEmpty);
        Assert.Equal(3, diff.Plan.SealsAlreadyHeld);
        Assert.Equal(set.Observations.Count, diff.Plan.ObservationsAlreadyHeld);
    }

    [Fact]
    public void A_held_seal_with_the_same_key_and_a_different_output_is_a_conflict_and_nothing_is_planned()
    {
        var set = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);
        var link = set.Links[0].Seal;
        var tampered = new SealSpecification(link.RuleId, link.RuleVersion, link.Inputs, link.OutputCanonical + "\nextra", link.AsOfUtc)
            .ToDetermination(DeterminationId.New(), Now);

        var diff = FilingEvidenceLandingPlanner.Diff(set, [], [tampered], []);

        Assert.False(diff.IsPlanned);
        Assert.Equal(FilingLandingRefusal.SealConflict, diff.Refusal);
    }

    [Fact]
    public void A_held_fact_set_for_the_same_document_identity_and_other_bytes_is_conflicting_bytes()
    {
        var heldEvidence = FilingFactDigestTests.ShpwEvidence(documentHash: ContentHash.Create(new string('c', 64)));
        var held = FilingFactSetSeal.Compose(heldEvidence)!.ToDetermination(DeterminationId.New(), Now);

        var set = Set(FilingFactDigestTests.ShpwEvidence(documentHash: ContentHash.Create(new string('d', 64))), Unbound(), Knowable);

        var diff = FilingEvidenceLandingPlanner.Diff(set, [held], [], []);

        Assert.False(diff.IsPlanned);
        Assert.Equal(FilingLandingRefusal.ConflictingBytes, diff.Refusal);
        Assert.Equal(ContentHash.Create(new string('c', 64)), diff.HeldDocumentHash);
    }

    [Fact]
    public void A_changed_fact_digest_is_a_new_link_beside_the_old_one_never_a_replacement()
    {
        var before = Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable);
        var held = before.Seals.Select(s => s.ToDetermination(DeterminationId.New(), Now)).ToList();

        var changed = FilingFactDigestTests.ShpwEvidence(registrantName: "SHAPEWAYS HOLDINGS INC");
        var after = Set(changed, Unbound(), Knowable);

        Assert.NotEqual(before.Links[0].Seal.InputsHash, after.Links[0].Seal.InputsHash);

        // The same document hash and parser version with a different fact set is the same fact-set key with a
        // different output: the parser was not deterministic, and that is refused, not overwritten.
        var sameKey = FilingEvidenceLandingPlanner.Diff(after, [held[0]], held, before.Observations);
        Assert.Equal(FilingLandingRefusal.SealConflict, sameKey.Refusal);

        // Under a new parser version the fact-set key differs, so the new seal and the new link are planned and the
        // breach seal is already held.
        var versioned = new FilingDocumentEvidence(changed.Filing, changed.DocumentHash, changed.Cover, changed.RegisteredClasses, changed.Items, "test-parser@2");
        var next = Set(versioned, Unbound(), Knowable);
        var diff = FilingEvidenceLandingPlanner.Diff(next, [], held, before.Observations);

        Assert.True(diff.IsPlanned);
        Assert.Equal(2, diff.Plan!.SealsToRecord.Count);
        Assert.Equal(1, diff.Plan.SealsAlreadyHeld);
        Assert.Contains(diff.Plan.SealsToRecord, s => s.RuleId == BreachDocumentLinker.RuleId);
        Assert.Contains(diff.Plan.ObservationsToRecord, o => o.Attribute == "filing-document.parser");
        Assert.Contains(diff.Plan.ObservationsToRecord, o => o.Attribute == "filing-document.cover.registrant-name");
    }

    [Fact]
    public void The_plan_digest_is_deterministic_and_names_exactly_what_is_written()
    {
        var first = FilingEvidenceLandingPlanner.Diff(Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable), [], [], []).Plan!;
        var second = FilingEvidenceLandingPlanner.Diff(Set(FilingFactDigestTests.ShpwEvidence(), Unbound(), Knowable), [], [], []).Plan!;
        var bound = FilingEvidenceLandingPlanner.Diff(Set(FilingFactDigestTests.ShpwEvidence(), Bound(), Knowable), [], [], []).Plan!;

        Assert.Equal(first.Digest, second.Digest);
        Assert.NotEqual(first.Digest, bound.Digest);
        Assert.True(("evidence.land-filing-document:" + first.Digest.Value).Length <= 200);
    }

    [Fact]
    public void Whole_lines_identify_a_document_so_a_longer_primary_document_name_is_not_the_same_document()
    {
        var held = new SealSpecification(
            "test-parser",
            "1",
            [ContentHash.Create(new string('c', 64))],
            "filing-fact-set@1\n" + FilingFact.OfText("filing-document.primary-document", "shpw-20240702.html").CanonicalLine
                + "\n" + FilingFact.OfText("filing-document.cik", EvidenceFixtures.Shpw).CanonicalLine
                + "\n" + FilingFact.OfText("filing-document.accession-number", "0001628280-24-030980").CanonicalLine,
            Accepted).ToDetermination(DeterminationId.New(), Now);

        Assert.False(FilingEvidenceLandingPlanner.StatesIdentity(held, FilingFactSetSeal.IdentityLines(FilingFactDigestTests.ShpwPointer().Key)));
    }

    private static FilingDocumentEvidence EvidenceOfFactSetLength(int length)
    {
        var padding = Enumerable.Range(0, 5)
            .Select(i => new StatementEvidence(StatementClassification.CessationOfOperations, "rule." + i + "." + new string('r', 1000), "excerpt"))
            .ToList();

        FilingDocumentEvidence Build(int nameLength) => FilingFactDigestTests.ShpwEvidence(
            registrantName: new string('N', nameLength),
            items: [new ItemEvidence("1.03", FilingItemCategory.BankruptcyOrReceivership, new DateOnly(2024, 7, 2), [new DateOnly(2024, 7, 2)], [], padding)]);

        var baseLength = FilingFactDigest.CanonicalText(Build(1).Facts).Length;
        var evidence = Build(1 + length - baseLength);

        return evidence;
    }
}
