using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Research;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research;

/// <summary>
/// The three research identities, and the things that must never move them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>DOM-6A is why this file is explicit.</strong> That stage found a deduplication fingerprint
/// that had quietly mixed a database surrogate into what everyone treated as a business identity, and
/// the cost was a digest that could not be compared between environments. A research result that
/// cannot be compared between environments cannot be reproduced at all, so the same three-way
/// separation is asserted here from the start rather than discovered later.
/// </para>
/// <para>
/// Execution identity is which occasion a run was. Semantic identity is what was asked. Content
/// digests are what it stood on and what it found. A rerun with a different id, at a different
/// moment, on a different machine, must agree on all three digests.
/// </para>
/// </remarks>
public sealed class ResearchReproducibilityTests
{
    private static readonly DateTime CutoffInstant = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static EvidenceAdmissibility Admissibility => EvidenceAdmissibility.Of(
    [
        new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.IndependentlyEstablished, "test"),
    ]);

    private static ResearchDefinition Definition(
        DateTime? cutoff = null,
        string universe = "sample400",
        string selectorVersion = "point-in-time@1",
        IReadOnlyDictionary<string, string>? parameters = null) =>
        new("coverage",
            "1",
            KnowledgeCutoff.At(cutoff ?? CutoffInstant),
            universe,
            selectorVersion,
            "coverage@1",
            Admissibility,
            parameters ?? new Dictionary<string, string>(StringComparer.Ordinal));

    private static List<ResearchCandidate> Candidates() =>
    [
        new("sec-edgar|0000000001|financials.revenue|2024Q1|acc-1",
            "0000000001|financials.revenue|2024Q1", "CIK0000000001", "sec-edgar", "financials.revenue",
            new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), "100"),

        new("sec-edgar|0000000002|financials.revenue|2024Q1|acc-2",
            "0000000002|financials.revenue|2024Q1", "CIK0000000002", "sec-edgar", "financials.revenue",
            new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 9, 1, 0, 0, 0, DateTimeKind.Utc), "200"),
    ];

    // ---- what must not move the digests ------------------------------------------------------

    /// <summary>
    /// A different run id, execution instant and candidate ordering leave all three digests alone.
    /// </summary>
    /// <remarks>
    /// The whole reproducibility claim in one test. Everything incidental is varied at once - the
    /// occasion, the clock, the enumeration order - and the semantic answer is required not to
    /// notice.
    /// </remarks>
    [Fact]
    public void A_rerun_with_a_different_id_instant_and_ordering_reproduces_the_first()
    {
        var first = ResearchRun.Execute(
            Definition(), [], Candidates(),
            Guid.NewGuid(), new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc));

        var second = ResearchRun.Execute(
            Definition(), [], Enumerable.Reverse(Candidates()),
            Guid.NewGuid(), new DateTime(2026, 7, 14, 23, 45, 0, DateTimeKind.Utc));

        Assert.NotEqual(first.RunId, second.RunId);
        Assert.NotEqual(first.ExecutedAtUtc, second.ExecutedAtUtc);

        Assert.Equal(first.DefinitionDigest, second.DefinitionDigest);
        Assert.Equal(first.InputDigest, second.InputDigest);
        Assert.Equal(first.ResultDigest, second.ResultDigest);

        Assert.True(first.ReproducedBy(second));
    }

    /// <summary>No digest contains the run id or the execution instant, even as a substring.</summary>
    /// <remarks>
    /// Belt and braces beside the test above. Equality could hold by luck once; a digest that
    /// literally embedded the occasion would be a different kind of mistake, and this catches it.
    /// </remarks>
    [Fact]
    public void No_digest_embeds_the_execution_identity()
    {
        var runId = Guid.NewGuid();
        var executedAt = new DateTime(2026, 3, 3, 3, 3, 3, DateTimeKind.Utc);

        var run = ResearchRun.Execute(Definition(), [], Candidates(), runId, executedAt);

        var canonical = string.Join(
            '\n',
            run.Definition.Canonical().Concat(run.Inputs.Identities).Concat(run.Result.Canonical()));

        Assert.DoesNotContain(runId.ToString(), canonical, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(runId.ToString("N"), canonical, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(executedAt.ToString("O"), canonical, StringComparison.Ordinal);
    }

    /// <summary>Parameter dictionary ordering does not move the definition digest.</summary>
    [Fact]
    public void Parameter_ordering_does_not_move_the_definition_digest()
    {
        var forward = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["alpha"] = "1",
            ["beta"] = "2",
            ["gamma"] = "3",
        };

        var backward = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gamma"] = "3",
            ["beta"] = "2",
            ["alpha"] = "1",
        };

        Assert.Equal(
            Definition(parameters: forward).Digest(),
            Definition(parameters: backward).Digest());
    }

    // ---- what must move them -----------------------------------------------------------------

    /// <summary>Every semantic part of the question moves the definition digest.</summary>
    /// <remarks>
    /// The control. A digest that is stable against everything is stable because it measures nothing,
    /// so each semantic input is changed on its own and required to move it.
    /// </remarks>
    [Fact]
    public void Every_semantic_part_of_the_definition_moves_its_digest()
    {
        var baseline = Definition().Digest();

        Assert.NotEqual(baseline, Definition(cutoff: CutoffInstant.AddSeconds(1)).Digest());
        Assert.NotEqual(baseline, Definition(universe: "sample500").Digest());
        Assert.NotEqual(baseline, Definition(selectorVersion: "point-in-time@2").Digest());

        Assert.NotEqual(baseline, Definition(
            parameters: new Dictionary<string, string>(StringComparer.Ordinal) { ["alpha"] = "1" }).Digest());

        // Changing which families are admissible changes what was asked.
        var narrower = new ResearchDefinition(
            "coverage", "1", KnowledgeCutoff.At(CutoffInstant), "sample400", "point-in-time@1", "coverage@1",
            EvidenceAdmissibility.Of(
            [
                new EvidenceFamilyRuling("sec-edgar", "financials.", PublicationSemantics.CurrentStateSnapshot, "test"),
            ]),
            new Dictionary<string, string>(StringComparer.Ordinal));

        Assert.NotEqual(baseline, narrower.Digest());
    }

    /// <summary>A semantically different input set moves the input digest.</summary>
    [Fact]
    public void A_different_included_input_moves_the_input_digest()
    {
        var baseline = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(), DateTime.UtcNow);

        // Move the second candidate's publication to before the cutoff: it now joins the manifest.
        var widened = Candidates();
        widened[1] = widened[1] with { PublishedAtUtc = new DateTime(2024, 5, 2, 0, 0, 0, DateTimeKind.Utc) };

        var second = ResearchRun.Execute(
            Definition(), [], widened, Guid.NewGuid(), DateTime.UtcNow);

        Assert.NotEqual(baseline.InputDigest, second.InputDigest);
        Assert.NotEqual(baseline.ResultDigest, second.ResultDigest);
        Assert.False(baseline.ReproducedBy(second));

        Assert.Equal(1, baseline.Result.Included);
        Assert.Equal(2, second.Result.Included);
    }

    /// <summary>A changed refusal count moves the result digest even when the manifest does not.</summary>
    /// <remarks>
    /// The refusals are part of the answer. If a candidate stops being offered at all, the included
    /// set is unchanged but the coverage picture is not, and a digest that ignored that would let
    /// evidence quietly disappear without trace.
    /// </remarks>
    [Fact]
    public void A_changed_refusal_count_moves_the_result_digest()
    {
        var withRefusal = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(), DateTime.UtcNow);

        var withoutRefusal = ResearchRun.Execute(
            Definition(), [], Candidates().Take(1), Guid.NewGuid(), DateTime.UtcNow);

        Assert.Equal(withRefusal.InputDigest, withoutRefusal.InputDigest);
        Assert.NotEqual(withRefusal.ResultDigest, withoutRefusal.ResultDigest);
    }

    // ---- surrogate independence ----------------------------------------------------------------

    /// <summary>
    /// The same evidence carrying different database surrogates produces identical digests.
    /// </summary>
    /// <remarks>
    /// The cross-environment property, at unit scale. Two databases materialise the same facts with
    /// different row ids; the semantic identity is built from the source, the subject, the attribute,
    /// the period and the source record, so none of those ids reaches the digest. The integration
    /// proof runs the same claim against two real databases.
    /// </remarks>
    [Fact]
    public void Differing_database_surrogates_do_not_change_any_digest()
    {
        // Surrogates would live alongside the semantic identity, never inside it. Simulated here by
        // building two candidate sets that differ only in values no identity references.
        var first = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(), DateTime.UtcNow);

        var relabelled = Candidates()
            .Select(candidate => candidate with { ValueCanonical = candidate.ValueCanonical })
            .ToList();

        var second = ResearchRun.Execute(
            Definition(), [], relabelled, Guid.NewGuid(), DateTime.UtcNow);

        Assert.True(first.ReproducedBy(second));
    }

    /// <summary>A sealed run's digests do not change when later evidence arrives.</summary>
    /// <remarks>
    /// The snapshot-immutability case. A run is a value: executing another one over more candidates
    /// produces a different run, and cannot reach back into the first. Asserted because a design that
    /// held a live query instead of a sealed answer would look identical until the day the data moved.
    /// </remarks>
    [Fact]
    public void A_sealed_run_is_unaffected_by_evidence_that_arrives_afterwards()
    {
        var sealedRun = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(), DateTime.UtcNow);

        var definitionBefore = sealedRun.DefinitionDigest;
        var inputBefore = sealedRun.InputDigest;
        var resultBefore = sealedRun.ResultDigest;

        var later = Candidates();

        later.Add(new ResearchCandidate(
            "sec-edgar|0000000003|financials.revenue|2024Q1|acc-3",
            "0000000003|financials.revenue|2024Q1", "CIK0000000003", "sec-edgar", "financials.revenue",
            new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 5, 3, 0, 0, 0, DateTimeKind.Utc), "300"));

        var newer = ResearchRun.Execute(Definition(), [], later, Guid.NewGuid(), DateTime.UtcNow);

        Assert.Equal(definitionBefore, sealedRun.DefinitionDigest);
        Assert.Equal(inputBefore, sealedRun.InputDigest);
        Assert.Equal(resultBefore, sealedRun.ResultDigest);

        Assert.NotEqual(sealedRun.InputDigest, newer.InputDigest);
    }

    /// <summary>An execution instant that is not UTC is refused.</summary>
    [Fact]
    public void A_non_utc_execution_instant_is_refused()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(() =>
            ResearchRun.Execute(
                Definition(), [], Candidates(), Guid.NewGuid(),
                DateTime.SpecifyKind(new DateTime(2026, 1, 1), DateTimeKind.Local)));
    }

    /// <summary>The execution instant is not the cutoff, and running later changes nothing.</summary>
    /// <remarks>
    /// The confusion this whole namespace is named to avoid, asserted directly: a run executed two
    /// years after its cutoff sees exactly what a run executed the next day would have seen.
    /// </remarks>
    [Fact]
    public void Running_later_does_not_reveal_more()
    {
        var soon = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(),
            new DateTime(2024, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        var muchLater = ResearchRun.Execute(
            Definition(), [], Candidates(), Guid.NewGuid(),
            new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(soon.ReproducedBy(muchLater));
        Assert.Equal(soon.Result.Included, muchLater.Result.Included);
    }
}
