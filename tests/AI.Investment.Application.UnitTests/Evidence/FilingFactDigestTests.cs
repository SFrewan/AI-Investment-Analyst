using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// The fact-set digest: same statements, same digest; different statements, different digest; and never
/// the document hash.
/// </summary>
public sealed class FilingFactDigestTests
{
    internal static FilingPointer ShpwPointer() =>
        FilingPointer.Parse(
            EvidenceFixtures.Shpw,
            "0001628280-24-030980",
            "shpw-20240702.htm",
            "8-K",
            "2024-07-03",
            "2024-07-02",
            "2024-07-02T21:45:28.000Z",
            "1.03,2.04,5.02").Filing!;

    internal static FilingDocumentEvidence ShpwEvidence(
        ContentHash? documentHash = null,
        string registrantName = "SHAPEWAYS HOLDINGS, INC.",
        IReadOnlyList<RegisteredClassStatement>? classes = null,
        IReadOnlyList<ItemEvidence>? items = null,
        string excerpt = "On July 2, 2024, the Company ceased operations.") =>
        new(
            ShpwPointer(),
            documentHash ?? ContentHash.Create(new string('e', 64)),
            new CoverStatement(registrantName, EvidenceFixtures.Shpw, "8-K", new DateOnly(2024, 7, 2), "001-39092", "DE", "87-2876494"),
            classes ??
            [
                new RegisteredClassStatement("Common stock, par value $0.0001", "SHPW", "The NASDAQ Stock Market LLC", "us-gaap:CommonStockMember"),
                new RegisteredClassStatement("Warrants to purchase Common Stock", "SHPWW", "The NASDAQ Stock Market LLC", "us-gaap:WarrantMember"),
            ],
            items ??
            [
                new ItemEvidence(
                    "1.03",
                    FilingItemCategory.BankruptcyOrReceivership,
                    new DateOnly(2024, 7, 2),
                    [new DateOnly(2024, 7, 2)],
                    [],
                    [
                        new StatementEvidence(StatementClassification.CessationOfOperations, "phrase.ceased-operations@1", excerpt),
                        new StatementEvidence(StatementClassification.BankruptcyPetition, "phrase.voluntary-petition@1", excerpt),
                    ]),
            ],
            "test-parser@1");

    [Fact]
    public void The_same_evidence_gives_the_same_digest_every_time()
    {
        Assert.Equal(ShpwEvidence().FactSetDigest, ShpwEvidence().FactSetDigest);
        Assert.Equal(64, ShpwEvidence().FactSetDigest.Value.Length);
    }

    [Fact]
    public void The_order_facts_arrive_in_does_not_move_the_digest()
    {
        var facts = ShpwEvidence().Facts;

        Assert.Equal(FilingFactDigest.Compute(facts), FilingFactDigest.Compute(facts.Reverse()));
        Assert.Equal(FilingFactDigest.Compute(facts), FilingFactDigest.Compute(facts.Concat(facts)));
    }

    [Fact]
    public void Registered_class_order_does_not_move_the_digest()
    {
        var evidence = ShpwEvidence();
        var swapped = ShpwEvidence(classes: evidence.RegisteredClasses.Reverse().ToList());

        Assert.Equal(evidence.FactSetDigest, swapped.FactSetDigest);
    }

    [Fact]
    public void Irrelevant_whitespace_and_non_breaking_spaces_do_not_move_the_digest()
    {
        var spaced = ShpwEvidence(registrantName: "  SHAPEWAYS  HOLDINGS,\tINC.\n");

        Assert.Equal(ShpwEvidence().FactSetDigest, spaced.FactSetDigest);
    }

    [Fact]
    public void A_different_statement_moves_the_digest()
    {
        var renamed = ShpwEvidence(registrantName: "SHAPEWAYS HOLDINGS INC");

        Assert.NotEqual(ShpwEvidence().FactSetDigest, renamed.FactSetDigest);
    }

    [Fact]
    public void Excerpt_wording_is_audit_text_and_does_not_move_the_digest()
    {
        var reworded = ShpwEvidence(excerpt: "the Company ceased operations and filed a voluntary petition");

        Assert.Equal(ShpwEvidence().FactSetDigest, reworded.FactSetDigest);
    }

    [Fact]
    public void The_document_hash_is_distinct_from_and_outside_the_fact_digest()
    {
        var one = ShpwEvidence(documentHash: ContentHash.Create(new string('1', 64)));
        var other = ShpwEvidence(documentHash: ContentHash.Create(new string('2', 64)));

        Assert.NotEqual(one.DocumentHash, other.DocumentHash);
        Assert.Equal(one.FactSetDigest, other.FactSetDigest);
        Assert.NotEqual(one.DocumentHash, one.FactSetDigest);
        Assert.DoesNotContain(one.Facts, f => f.Value.Contains(one.DocumentHash.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void Dates_are_canonical_iso_and_instants_are_utc_round_trip()
    {
        var facts = ShpwEvidence().Facts;

        Assert.Contains(facts, f => f.Attribute == "filing.report-date" && f.Kind == FilingFactKind.Date && f.Value == "2024-07-02");
        Assert.Contains(facts, f => f.Attribute == "filing.date" && f.Value == "2024-07-03");
        Assert.Contains(facts, f => f.Attribute == "filing.accepted-at" && f.Kind == FilingFactKind.Instant && f.Value == "2024-07-02T21:45:28.0000000Z");
        Assert.Contains(facts, f => f.Attribute == "filing-document.item.1.03.event-date" && f.Value == "2024-07-02");
    }

    [Fact]
    public void The_canonical_text_has_a_versioned_header_and_one_line_per_distinct_fact()
    {
        var evidence = ShpwEvidence();
        var text = FilingFactDigest.CanonicalText(evidence.Facts);
        var lines = text.Split('\n');

        Assert.Equal("filing-fact-set@1", lines[0]);
        Assert.Equal(evidence.Facts.Count, lines.Length - 1);
        Assert.All(lines.Skip(1), l => Assert.Equal(3, l.Split('\t').Length));
        Assert.Equal(ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes(text)), evidence.FactSetDigest);
    }

    [Fact]
    public void A_fact_refuses_a_blank_value_an_unknown_kind_and_a_malformed_attribute()
    {
        Assert.Throws<ArgumentException>(() => FilingFact.Create("filing.form", FilingFactKind.Text, " \t "));
        Assert.Throws<ArgumentException>(() => FilingFact.Create("filing.form", FilingFactKind.Unknown, "8-K"));
        Assert.Throws<ArgumentException>(() => FilingFact.Create("Filing Form", FilingFactKind.Text, "8-K"));
        Assert.Throws<ArgumentException>(() => FilingFact.OfInstant("filing.accepted-at", new DateTime(2024, 7, 2, 0, 0, 0, DateTimeKind.Local)));
    }

    [Fact]
    public void Facts_land_as_unrecorded_fact_observations_in_the_existing_evidence_model()
    {
        var evidence = ShpwEvidence();
        var retrieved = new DateTime(2026, 9, 12, 20, 54, 10, DateTimeKind.Utc);

        var observations = FilingEvidenceFacts.ToObservations(evidence, retrieved);

        Assert.Equal(evidence.Facts.Count, observations.Count);
        Assert.All(observations, o =>
        {
            Assert.Equal(ClaimKind.Fact, o.Kind);
            Assert.Equal("FilingDocument", o.Subject.Kind);
            Assert.Equal("0001784851|0001628280-24-030980|shpw-20240702.htm", o.Subject.Identifier);
            Assert.Equal("sec-edgar", o.Provenance.SourceId.Value);
            Assert.Equal("0001628280-24-030980", o.Provenance.SourceRecordId);
            Assert.Equal(new DateTime(2024, 7, 2, 21, 45, 28, DateTimeKind.Utc), o.Provenance.PublishedAtUtc);
            Assert.Equal(new DateTime(2024, 7, 2, 0, 0, 0, DateTimeKind.Utc), o.Provenance.AsOfUtc);
            Assert.Null(o.Confidence);
        });
    }

    [Fact]
    public void Without_an_acceptance_instant_no_observation_is_produced_rather_than_a_guessed_publication()
    {
        var unaccepted = FilingPointer.Parse(
            EvidenceFixtures.Shpw, "0001628280-24-030980", "shpw-20240702.htm", "8-K", "2024-07-03", "2024-07-02", null, "1.03").Filing!;

        var evidence = new FilingDocumentEvidence(
            unaccepted,
            ContentHash.Create(new string('e', 64)),
            new CoverStatement(null, null, null, null, null, null, null),
            [],
            [],
            "test-parser@1");

        Assert.Empty(FilingEvidenceFacts.ToObservations(evidence, new DateTime(2026, 9, 12, 0, 0, 0, DateTimeKind.Utc)));
    }
}
