using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research;

/// <summary>
/// The point-in-time rule, tested by deliberately handing it future knowledge.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These are the load-bearing tests of the research foundation.</strong> Every later feature,
/// signal, backtest and portfolio number inherits whatever this rule gets wrong, and it gets it wrong
/// invisibly: look-ahead bias does not throw, it just makes every strategy look profitable. So the
/// cases below are written as attacks rather than as demonstrations - each one hands the selector a
/// fact it must refuse and checks that it did.
/// </para>
/// <para>
/// The cases are hand-built rather than drawn from the database on purpose. Several of them describe
/// evidence no current ingestion path produces, which is exactly where a rule is least likely to have
/// been exercised and most likely to be wrong.
/// </para>
/// </remarks>
public sealed class PointInTimeSelectorTests
{
    private static readonly DateTime Cutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly EvidenceAdmissibility Admissible = EvidenceAdmissibility.Of(
    [
        new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.IndependentlyEstablished, "test"),
        new EvidenceFamilyRuling("sec-edgar", "company.", PublicationSemantics.CollapsedToRetrievalInstant, "test"),
    ]);

    private static KnowledgeCutoff At => KnowledgeCutoff.At(Cutoff);

    private static ResearchCandidate Candidate(
        string identity,
        DateTime published,
        DateTime? period = null,
        string subject = "CIK0000000001",
        string attribute = "financials.revenue",
        string source = "sec-edgar",
        string? logicalKey = null,
        string value = "100") =>
        new(identity,
            logicalKey ?? $"{subject}|{attribute}|2024Q1",
            subject,
            source,
            attribute,
            period ?? new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            published,
            value);

    private static IReadOnlyList<ResearchSelection> Select(
        params ResearchCandidate[] candidates) =>
        PointInTimeSelector.Select(At, Admissible, [], candidates);

    private static PointInTimeDecision DecisionFor(
        IReadOnlyList<ResearchSelection> selections, string identity) =>
        selections.Single(s => s.Candidate.SemanticIdentity == identity).Decision;

    // ---- A: the period ended before the cutoff, publication did not -------------------------

    /// <summary>
    /// A filing describing an earlier period but published after the cutoff must be excluded.
    /// </summary>
    /// <remarks>
    /// The canonical look-ahead case, and the one the whole design exists for. A Q1 figure whose
    /// period ended in March is <em>about</em> a time before the cutoff; it did not become knowable
    /// until it was filed. Filtering on the period would admit it and every backtest downstream would
    /// quietly be using information from the future.
    /// </remarks>
    [Fact]
    public void A_filing_published_after_the_cutoff_is_excluded_though_its_period_ended_before()
    {
        var selections = Select(
            Candidate("later", new DateTime(2024, 8, 15, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(PointInTimeDecision.ExcludedAfterCutoff, DecisionFor(selections, "later"));

        // And the refusal says why, naming the period so the reader sees the trap that was avoided.
        Assert.Contains("is not a reason to include it", selections[0].Detail, StringComparison.Ordinal);
    }

    /// <summary>The same fact published before the cutoff is included, so the rule is not vacuous.</summary>
    [Fact]
    public void The_same_fact_published_before_the_cutoff_is_included()
    {
        var selections = Select(
            Candidate("earlier", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "earlier"));
    }

    /// <summary>The boundary is inclusive, and both sides of it are asserted.</summary>
    /// <remarks>
    /// One second either way. An unstated boundary is the kind of thing two implementations disagree
    /// about for years, so the choice is stated in the type and pinned here from both directions.
    /// </remarks>
    [Fact]
    public void Publication_exactly_at_the_cutoff_is_knowable_and_one_tick_later_is_not()
    {
        var selections = Select(
            Candidate("exactly", Cutoff, logicalKey: "a"),
            Candidate("justafter", Cutoff.AddTicks(1), logicalKey: "b"),
            Candidate("justbefore", Cutoff.AddTicks(-1), logicalKey: "c"));

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "exactly"));
        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "justbefore"));
        Assert.Equal(PointInTimeDecision.ExcludedAfterCutoff, DecisionFor(selections, "justafter"));
    }

    // ---- B: revisions -----------------------------------------------------------------------

    /// <summary>
    /// A revision published after the cutoff cannot replace the version that was knowable.
    /// </summary>
    /// <remarks>
    /// The restatement case. A company files a figure, then revises it months later; a snapshot taken
    /// between the two must show the original, because that is what a reader then would have seen.
    /// Showing the revision is look-ahead wearing the clothes of accuracy - the later number is more
    /// correct and was not available.
    /// </remarks>
    [Fact]
    public void A_revision_published_after_the_cutoff_cannot_replace_what_was_knowable()
    {
        var selections = Select(
            Candidate("original", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), value: "100"),
            Candidate("revision", new DateTime(2024, 9, 1, 0, 0, 0, DateTimeKind.Utc), value: "115"));

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "original"));
        Assert.Equal(PointInTimeDecision.ExcludedAfterCutoff, DecisionFor(selections, "revision"));

        Assert.Equal(["original"], ResearchInputManifest.From(selections).Identities);
    }

    /// <summary>
    /// A revision published before the cutoff does replace the original, which is also correct.
    /// </summary>
    /// <remarks>
    /// The control for the test above. A reader at the cutoff had seen both and would have used the
    /// later one; the earlier is recorded as superseded rather than dropped, because a restatement
    /// having happened is itself evidence.
    /// </remarks>
    [Fact]
    public void A_revision_published_before_the_cutoff_supersedes_the_original_without_hiding_it()
    {
        var selections = Select(
            Candidate("original", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), value: "100"),
            Candidate("revision", new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc), value: "115"));

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "revision"));
        Assert.Equal(
            PointInTimeDecision.SupersededByEarlierKnowableRevision,
            DecisionFor(selections, "original"));

        // Superseded is reported, not dropped: the result accounts for every candidate.
        Assert.Equal(2, ResearchCoverageResult.From(selections).CandidatesConsidered);
    }

    /// <summary>Two disagreeing versions at one instant are refused rather than resolved.</summary>
    /// <remarks>
    /// Nothing in the evidence says which one a reader would have seen, so any choice would be the
    /// selector inventing an answer. Picking by row order or surrogate id would make the snapshot
    /// depend on something with no meaning - the precise failure DOM-6A found elsewhere.
    /// </remarks>
    [Fact]
    public void Two_disagreeing_versions_published_at_one_instant_are_refused()
    {
        var instant = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);

        var selections = Select(
            Candidate("a", instant, value: "100"),
            Candidate("b", instant, value: "115"));

        Assert.All(selections, s => Assert.Equal(PointInTimeDecision.ExcludedAmbiguous, s.Decision));
        Assert.Empty(ResearchInputManifest.From(selections).Identities);
    }

    /// <summary>The same value twice at one instant is a duplicate, not a conflict.</summary>
    [Fact]
    public void The_same_value_twice_at_one_instant_is_a_duplicate()
    {
        var instant = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);

        var selections = Select(
            Candidate("a", instant, value: "100"),
            Candidate("b", instant, value: "100"));

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "a"));
        Assert.Equal(PointInTimeDecision.DuplicateEquivalent, DecisionFor(selections, "b"));
        Assert.Single(ResearchInputManifest.From(selections).Identities);
    }

    // ---- E: unprovable availability ---------------------------------------------------------

    /// <summary>
    /// A fact from a family with no availability proof is refused however old it looks.
    /// </summary>
    /// <remarks>
    /// The company-profile case measured in production: period, publication and retrieval are one
    /// instant, so the record says when we looked rather than when the world could have known. Its
    /// publication timestamp is early enough to pass a naive cutoff test, which is exactly why the
    /// family ruling is consulted before the timestamp is trusted.
    /// </remarks>
    [Fact]
    public void A_family_without_an_availability_proof_is_refused_even_when_its_timestamp_looks_early()
    {
        var selections = Select(
            Candidate(
                "profile",
                new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                attribute: "company.sic",
                logicalKey: "profile"));

        Assert.Equal(
            PointInTimeDecision.ExcludedNoHistoricalAvailabilityProof,
            DecisionFor(selections, "profile"));

        Assert.Contains("CollapsedToRetrievalInstant", selections[0].Detail, StringComparison.Ordinal);
    }

    /// <summary>An unruled family is refused rather than assumed admissible.</summary>
    /// <remarks>
    /// Fail-closed. Adding a source must not quietly widen what history can be asked of, so silence
    /// in the declaration means no, not yes.
    /// </remarks>
    [Fact]
    public void An_unruled_family_is_refused()
    {
        var selections = Select(
            Candidate("unruled", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), source: "some-new-vendor"));

        Assert.Equal(
            PointInTimeDecision.ExcludedNoHistoricalAvailabilityProof,
            DecisionFor(selections, "unruled"));

        Assert.Contains("refused rather than assumed", selections[0].Detail, StringComparison.Ordinal);
    }

    // ---- D: universe membership --------------------------------------------------------------

    /// <summary>A subject that joined the universe after the cutoff cannot leak backward.</summary>
    /// <remarks>
    /// Survivorship's mirror image. A company that is a member today was not a member in 2022, and
    /// including its evidence in a 2022 snapshot because it is a member now is how a backtest quietly
    /// selects the winners.
    /// </remarks>
    [Fact]
    public void A_subject_joining_the_universe_after_the_cutoff_is_excluded()
    {
        var windows = new List<UniverseWindow>
        {
            new("CIK0000000001", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue),
            new("CIK0000000002", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue),
        };

        var selections = PointInTimeSelector.Select(At, Admissible, windows,
        [
            Candidate("member", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), subject: "CIK0000000001", logicalKey: "a"),
            Candidate("joinslater", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), subject: "CIK0000000002", logicalKey: "b"),
        ]);

        Assert.Equal(PointInTimeDecision.Included, DecisionFor(selections, "member"));
        Assert.Equal(PointInTimeDecision.ExcludedOutOfUniverseAtCutoff, DecisionFor(selections, "joinslater"));
    }

    /// <summary>A subject that left the universe before the cutoff is also excluded.</summary>
    [Fact]
    public void A_subject_that_left_the_universe_before_the_cutoff_is_excluded()
    {
        var windows = new List<UniverseWindow>
        {
            new("CIK0000000001", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
        };

        var selections = PointInTimeSelector.Select(At, Admissible, windows,
        [
            Candidate("departed", new DateTime(2022, 5, 1, 0, 0, 0, DateTimeKind.Utc)),
        ]);

        Assert.Equal(PointInTimeDecision.ExcludedOutOfUniverseAtCutoff, DecisionFor(selections, "departed"));
    }

    /// <summary>A subject with no window at all is outside a restricted universe.</summary>
    [Fact]
    public void A_subject_with_no_membership_window_is_outside_a_restricted_universe()
    {
        var windows = new List<UniverseWindow>
        {
            new("CIK0000000009", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue),
        };

        var selections = PointInTimeSelector.Select(At, Admissible, windows,
        [
            Candidate("stranger", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc)),
        ]);

        Assert.Equal(PointInTimeDecision.ExcludedOutOfUniverseAtCutoff, DecisionFor(selections, "stranger"));
    }

    // ---- H: ordering independence ------------------------------------------------------------

    /// <summary>
    /// The manifest and result digests do not depend on the order candidates arrive in.
    /// </summary>
    /// <remarks>
    /// A database returns rows in whatever order it likes, and a digest that changed with it would be
    /// reproducible only by accident. Tested by shuffling rather than by asserting the sort, because
    /// the property that matters is the output's stability, not the implementation's technique.
    /// </remarks>
    [Fact]
    public void The_digests_do_not_depend_on_candidate_ordering()
    {
        var candidates = Enumerable.Range(1, 40)
            .Select(i => Candidate(
                $"id-{i:D3}",
                new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i),
                subject: $"CIK{i:D10}",
                logicalKey: $"fact-{i:D3}"))
            .ToList();

        var forward = PointInTimeSelector.Select(At, Admissible, [], candidates);
        var reversed = PointInTimeSelector.Select(At, Admissible, [], Enumerable.Reverse(candidates));

        // A deterministic shuffle: interleave from both ends, so the order is neither of the above.
        var interleaved = new List<ResearchCandidate>();

        for (var i = 0; i < candidates.Count; i++)
        {
            interleaved.Add(i % 2 == 0 ? candidates[i / 2] : candidates[^(1 + (i / 2))]);
        }

        var shuffled = PointInTimeSelector.Select(At, Admissible, [], interleaved);

        Assert.Equal(
            ResearchInputManifest.From(forward).Digest(),
            ResearchInputManifest.From(reversed).Digest());

        Assert.Equal(
            ResearchInputManifest.From(forward).Digest(),
            ResearchInputManifest.From(shuffled).Digest());

        Assert.Equal(
            ResearchCoverageResult.From(forward).Digest(),
            ResearchCoverageResult.From(shuffled).Digest());
    }

    // ---- accounting ---------------------------------------------------------------------------

    /// <summary>Nothing is dropped silently: every candidate gets exactly one verdict.</summary>
    [Fact]
    public void Every_candidate_is_accounted_for_exactly_once()
    {
        var windows = new List<UniverseWindow>
        {
            new("CIK0000000001", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue),
        };

        var candidates = new[]
        {
            Candidate("included", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), logicalKey: "a"),
            Candidate("future", new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc), logicalKey: "b"),
            Candidate("unprovable", new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc), attribute: "company.sic", logicalKey: "c"),
            Candidate("outside", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), subject: "CIK0000000077", logicalKey: "d"),
        };

        var selections = PointInTimeSelector.Select(At, Admissible, windows, candidates);
        var result = ResearchCoverageResult.From(selections);

        Assert.Equal(candidates.Length, selections.Count);
        Assert.Equal(candidates.Length, result.CandidatesConsidered);
        Assert.Equal(candidates.Length, result.ByDecision.Values.Sum());

        Assert.Equal(
            candidates.Select(c => c.SemanticIdentity).OrderBy(i => i, StringComparer.Ordinal),
            selections.Select(s => s.Candidate.SemanticIdentity));

        // Every decision has a key, including the ones that did not occur.
        Assert.Equal(Enum.GetValues<PointInTimeDecision>().Length, result.ByDecision.Count);

        // And the selector never emits the default: an unjudged candidate would be one nobody
        // decided about, which is exactly what must not happen silently.
        Assert.Equal(0, result.ByDecision[PointInTimeDecision.Unjudged]);
        Assert.DoesNotContain(selections, s => s.Decision == PointInTimeDecision.Unjudged);
    }

    /// <summary>The latest knowable instant never exceeds the cutoff.</summary>
    [Fact]
    public void The_latest_knowable_instant_never_exceeds_the_cutoff()
    {
        var selections = Select(
            Candidate("a", new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), logicalKey: "a"),
            Candidate("b", new DateTime(2024, 12, 1, 0, 0, 0, DateTimeKind.Utc), logicalKey: "b"));

        var result = ResearchCoverageResult.From(selections);

        Assert.NotNull(result.LatestKnowableAtCutoffUtc);
        Assert.True(result.LatestKnowableAtCutoffUtc <= Cutoff);
    }

    // ---- the cutoff type -----------------------------------------------------------------------

    /// <summary>A non-UTC cutoff is refused rather than converted.</summary>
    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void A_non_utc_cutoff_is_refused(DateTimeKind kind)
    {
        Assert.Throws<DomainValidationException>(() =>
            KnowledgeCutoff.At(DateTime.SpecifyKind(Cutoff, kind)));
    }

    /// <summary>Contradictory admissibility rulings are refused at construction.</summary>
    [Fact]
    public void Two_rulings_for_one_family_are_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() => EvidenceAdmissibility.Of(
        [
            new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.IndependentlyEstablished, "a"),
            new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.CurrentStateSnapshot, "b"),
        ]));
    }

    /// <summary>A more specific ruling governs a less specific one.</summary>
    [Fact]
    public void The_most_specific_ruling_governs()
    {
        var admissibility = EvidenceAdmissibility.Of(
        [
            new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.IndependentlyEstablished, "a"),
            new EvidenceFamilyRuling("sec-edgar", "financials.restated.", PublicationSemantics.CurrentStateSnapshot, "b"),
        ]);

        Assert.True(admissibility.For("sec-edgar", "financials.revenue")!.IsAdmissible);
        Assert.False(admissibility.For("sec-edgar", "financials.restated.revenue")!.IsAdmissible);
    }
}
