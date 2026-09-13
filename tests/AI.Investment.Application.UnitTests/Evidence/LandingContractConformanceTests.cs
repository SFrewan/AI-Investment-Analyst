using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// F8: the same input in any order gives the same answer, and conflicting repetitions are refused rather than won by
/// whichever came first. Also the corrected security binding: unresolved, never a refusal of the document.
/// </summary>
public sealed class LandingContractConformanceTests
{
    private static readonly DateTime Retrieved = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ContentHash Series = ContentHash.Create(new string('a', 64));

    private static readonly BreachReference Breach = new(EvidenceFixtures.Shpw, "SHPW.US", Series, new DateOnly(2024, 7, 1), new DateOnly(2024, 7, 3));

    private static readonly KnowableBreach Early = new(Breach, new DateTime(2024, 7, 4, 0, 0, 0, DateTimeKind.Utc));
    private static readonly KnowableBreach Late = new(Breach, new DateTime(2024, 7, 9, 0, 0, 0, DateTimeKind.Utc));

    private static CompanyLinkResult Unbound() => CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, []);

    private static FilingEvidenceComposition Compose(params KnowableBreach[] breaches) =>
        FilingEvidenceLandingPlanner.Compose(FilingFactDigestTests.ShpwEvidence(), Retrieved, breaches, Unbound(), []);

    private static KnowableBreach Other(int day) => new(
        new BreachReference(EvidenceFixtures.Shpw, "SHPW.US", Series, new DateOnly(2024, 5, day), new DateOnly(2024, 5, day + 1)),
        new DateTime(2024, 5, day + 2, 0, 0, 0, DateTimeKind.Utc));

    /// <summary>A plan's full identity: every seal key and output, and the digest of what it writes.</summary>
    private static string Fingerprint(FilingEvidenceComposition composition)
    {
        Assert.True(composition.IsComposed, composition.Detail);

        var plan = FilingEvidenceLandingPlanner.Diff(composition.Set!, [], [], []).Plan!;

        return string.Join(
            "\n",
            composition.Set!.Seals.Select(s => $"{s.RuleId}|{s.RuleVersion}|{s.AsOfUtc:O}|{s.InputsHash.Value}|{s.OutputContentHash.Value}")
                .Append("plan=" + plan.Digest.Value));
    }

    private static IEnumerable<IReadOnlyList<T>> Permutations<T>(IReadOnlyList<T> items)
    {
        if (items.Count <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, j) => j != i).ToList();

            foreach (var tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }

    // ---------- S1 ----------

    [Fact]
    public void Early_then_late_and_late_then_early_are_the_same_refusal_and_land_nothing()
    {
        var earlyLate = Compose(Early, Late);
        var lateEarly = Compose(Late, Early);

        Assert.False(earlyLate.IsComposed);
        Assert.False(lateEarly.IsComposed);
        Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, earlyLate.Refusal);
        Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, lateEarly.Refusal);
        Assert.Equal(earlyLate.Detail, lateEarly.Detail);
        Assert.Contains(Breach.Id.Value, earlyLate.Detail, StringComparison.Ordinal);
        Assert.Contains("2024-07-04T00:00:00.0000000Z, 2024-07-09T00:00:00.0000000Z", earlyLate.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_identical_duplicate_collapses_to_the_single_breach_result()
    {
        Assert.Equal(Fingerprint(Compose(Early)), Fingerprint(Compose(Early, Early)));
        Assert.Single(Compose(Early, Early).Set!.Links);
    }

    [Fact]
    public void A_duplicate_differing_only_in_the_vendor_series_key_is_the_same_breach_in_either_order()
    {
        var renamed = new KnowableBreach(new BreachReference(EvidenceFixtures.Shpw, "SHPW.XNAS", Series, Breach.Interval.From, Breach.Interval.To), Early.KnowableAtUtc);

        Assert.Equal(Breach.Id, renamed.Breach.Id);
        Assert.Equal(Fingerprint(Compose(Early)), Fingerprint(Compose(Early, renamed)));
        Assert.Equal(Fingerprint(Compose(Early, renamed)), Fingerprint(Compose(renamed, Early)));
    }

    [Fact]
    public void Three_duplicates_with_two_conflicting_values_are_refused_identically_in_every_order()
    {
        var details = Permutations<KnowableBreach>([Early, Early, Late])
            .Select(order => Compose([.. order]))
            .Select(c =>
            {
                Assert.False(c.IsComposed);
                Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, c.Refusal);
                return c.Detail;
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.Single(details);
    }

    [Fact]
    public void Every_permutation_of_valid_input_with_an_identical_duplicate_composes_the_same_seals_and_plan()
    {
        IReadOnlyList<KnowableBreach> input = [Early, Other(1), Other(8), Other(15), Early];

        var fingerprints = Permutations(input)
            .Select(order => Fingerprint(Compose([.. order])))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.Single(fingerprints);
        Assert.Equal(4, Compose([.. input]).Set!.Links.Count);
    }

    [Fact]
    public void Every_permutation_of_input_containing_a_conflict_is_the_same_refusal()
    {
        IReadOnlyList<KnowableBreach> input = [Early, Other(1), Late, Other(8)];

        var outcomes = Permutations(input)
            .Select(order => Compose([.. order]))
            .Select(c => (c.IsComposed, c.Refusal, c.Detail))
            .Distinct()
            .ToList();

        var only = Assert.Single(outcomes);
        Assert.False(only.IsComposed);
        Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, only.Refusal);
    }

    // ---------- Security binding correction ----------

    [Fact]
    public void Held_securities_of_the_issuer_leave_both_classes_unresolved_with_a_deterministic_reason_and_the_document_composes()
    {
        var company = Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", Now, cik: Cik.Create(EvidenceFixtures.Shpw));
        var bound = CompanyCikLinkage.Link(EvidenceFixtures.Shpw, null, [company]);
        var evidence = FilingFactDigestTests.ShpwEvidence();

        var candidates = new[]
            {
                SecurityId.Create(Guid.Parse("00000000-0000-0000-0000-000000000002")),
                SecurityId.Create(Guid.Parse("00000000-0000-0000-0000-000000000001")),
            }
            .Select(id => new SecurityBindingCandidate(id, company.Id, RecordedClassTitle: null, IdentifierAssertionResolvedAtStatementDate: false))
            .ToList();

        var links = evidence.RegisteredClasses.Select(c => new SecurityLink(c, SecurityBindingRule.Bind(bound, c, candidates))).ToList();
        var composition = FilingEvidenceLandingPlanner.Compose(evidence, Retrieved, [Early], bound, links);

        Assert.True(composition.IsComposed);

        var lines = composition.Set!.Links.Single().Seal.OutputCanonical.Split('\n');

        Assert.Equal(
            [
                "security-link[class=Common stock, par value $0.0001]=unresolved|security=|reason=NoResolvedIdentifierAssertion",
                "security-link[class=Warrants to purchase Common Stock]=unresolved|security=|reason=NoResolvedIdentifierAssertion",
            ],
            lines.Where(l => l.StartsWith("security-link", StringComparison.Ordinal)));

        Assert.All(links, l => Assert.Null(l.Binding.SecurityId));
        Assert.Equal("state=TemporallyLinked", lines[^1]);

        // The same candidates in the other order give the same seal.
        candidates.Reverse();
        var reversed = evidence.RegisteredClasses.Select(c => new SecurityLink(c, SecurityBindingRule.Bind(bound, c, candidates))).ToList();

        Assert.Equal(
            composition.Set.Links.Single().Seal.OutputContentHash,
            FilingEvidenceLandingPlanner.Compose(evidence, Retrieved, [Early], bound, reversed).Set!.Links.Single().Seal.OutputContentHash);
    }

    // ---------- Rule C duplicate pointers (silent-conflict audit) ----------

    [Fact]
    public void Rule_c_collapses_identical_duplicate_pointers_and_refuses_conflicting_ones_in_any_order()
    {
        var pointers = EvidenceFixtures.EligiblePointers();
        var breaches = EvidenceFixtures.BreachEntries.Select(b => b.Breach).ToList();

        var baseline = EventDateIntersectionSelection.Select(pointers, breaches);
        var withIdentical = EventDateIntersectionSelection.Select(pointers.Concat(pointers.Take(40)).Reverse(), breaches);

        Assert.Equal(baseline.TargetListDigest, withIdentical.TargetListDigest);
        Assert.Equal(baseline.BreachListDigest, withIdentical.BreachListDigest);

        var target = baseline.Targets[0];
        var original = pointers.Single(p => p.Key.Identifier == target.Key.Identifier);
        var moved = FilingPointer.Parse(
            original.Key.Cik,
            original.Key.AccessionNumber,
            original.Key.PrimaryDocument,
            original.Form,
            original.FilingDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            original.ReportDate!.Value.AddDays(-30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            original.AcceptedAtUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            string.Join(',', original.Items)).Filing!;

        var forward = Assert.Throws<ArgumentException>(() => EventDateIntersectionSelection.Select(pointers.Append(moved), breaches));
        var backward = Assert.Throws<ArgumentException>(() => EventDateIntersectionSelection.Select(new[] { moved }.Concat(pointers), breaches));

        Assert.Equal(forward.Message, backward.Message);
        Assert.Contains(target.Key.Identifier, forward.Message, StringComparison.Ordinal);
    }
}
