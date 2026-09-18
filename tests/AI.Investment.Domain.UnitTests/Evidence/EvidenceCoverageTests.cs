using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Exceptions;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Evidence;

/// <summary>
/// The two evidence axes, and the collapse between them that INT-1C′ paid for.
/// </summary>
/// <remarks>
/// INT-1C′ found 37 sealed members with financial observations and only 10 with the authoritative
/// bytes behind them. A single "covered" flag calls all 37 finished and carries a 27-member
/// durability debt forward invisibly. These tests exist so that collapse cannot be reintroduced by
/// anyone who finds two statuses inconvenient.
/// </remarks>
public sealed class EvidenceCoverageTests
{
    private const string Subject = "0000320193";

    private static SubjectEvidenceState State(
        ObservationCoverageStatus coverage,
        RawEvidenceDurabilityStatus durability,
        bool targetable = true) => new(Subject, coverage, durability, targetable);

    // ---- the collapse this type exists to prevent ------------------------------------------

    /// <summary>
    /// Sufficient observation coverage never on its own makes a subject satisfied.
    /// </summary>
    /// <remarks>
    /// Asserted across every durability status rather than the one interesting case, so a future
    /// member added to that enum has to be considered here rather than defaulting into "finished".
    /// </remarks>
    [Fact]
    public void Observation_coverage_alone_never_makes_a_subject_satisfied()
    {
        foreach (var durability in Enum.GetValues<RawEvidenceDurabilityStatus>())
        {
            var state = State(ObservationCoverageStatus.Sufficient, durability);

            if (durability == RawEvidenceDurabilityStatus.HeldAndVerified)
            {
                Assert.True(state.IsFullySatisfied);
                continue;
            }

            Assert.False(
                state.IsFullySatisfied,
                $"Sufficient coverage with {durability} durability must not read as satisfied: that "
                + "is the 27-member debt INT-1C' found being carried forward as coverage.");
        }
    }

    /// <summary>Verified durability alone does not make a subject satisfied either.</summary>
    [Fact]
    public void Durable_bytes_alone_never_make_a_subject_satisfied()
    {
        foreach (var coverage in Enum.GetValues<ObservationCoverageStatus>())
        {
            var state = State(coverage, RawEvidenceDurabilityStatus.HeldAndVerified);

            Assert.Equal(coverage == ObservationCoverageStatus.Sufficient, state.IsFullySatisfied);
        }
    }

    /// <summary>A declared-but-unverified object is not durability.</summary>
    /// <remarks>
    /// A manifest entry claiming an object exists is not the object. Treating the claim as the
    /// proof is how a cleaned directory becomes a silent loss.
    /// </remarks>
    [Fact]
    public void Held_but_unverified_is_not_durability()
    {
        Assert.False(
            State(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.HeldUnverified)
                .IsFullySatisfied);
    }

    // ---- what the planner should do ------------------------------------------------------------

    [Theory]
    [InlineData(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.HeldAndVerified,
        EvidenceAcquisitionNeed.None)]
    [InlineData(ObservationCoverageStatus.None, RawEvidenceDurabilityStatus.HeldAndVerified,
        EvidenceAcquisitionNeed.DerivableFromHeldEvidence)]
    [InlineData(ObservationCoverageStatus.Partial, RawEvidenceDurabilityStatus.HeldAndVerified,
        EvidenceAcquisitionNeed.DerivableFromHeldEvidence)]
    [InlineData(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.Absent,
        EvidenceAcquisitionNeed.DurabilityBackfillRequired)]
    [InlineData(ObservationCoverageStatus.Partial, RawEvidenceDurabilityStatus.Absent,
        EvidenceAcquisitionNeed.DurabilityBackfillRequired)]
    [InlineData(ObservationCoverageStatus.None, RawEvidenceDurabilityStatus.Absent,
        EvidenceAcquisitionNeed.ProviderAcquisitionRequired)]
    [InlineData(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.HeldUnverified,
        EvidenceAcquisitionNeed.DurabilityBackfillRequired)]
    public void The_planner_orders_work_by_both_axes(
        ObservationCoverageStatus coverage,
        RawEvidenceDurabilityStatus durability,
        EvidenceAcquisitionNeed expected) =>
        Assert.Equal(expected, State(coverage, durability).Need);

    /// <summary>
    /// Held and verified bytes never produce a provider request, whatever the coverage.
    /// </summary>
    /// <remarks>
    /// The rule that makes the 24 preserved canary documents free to re-use. A planner that asked
    /// the provider for something already on disk would spend a request to obtain bytes it holds.
    /// </remarks>
    [Fact]
    public void Held_and_verified_bytes_never_produce_a_provider_request()
    {
        foreach (var coverage in Enum.GetValues<ObservationCoverageStatus>()
            .Where(status => status != ObservationCoverageStatus.Unjudged))
        {
            Assert.NotEqual(
                EvidenceAcquisitionNeed.ProviderAcquisitionRequired,
                State(coverage, RawEvidenceDurabilityStatus.HeldAndVerified).Need);
        }
    }

    /// <summary>An untargetable subject with nothing held is named, not queued.</summary>
    [Fact]
    public void An_untargetable_subject_with_nothing_held_is_not_targetable()
    {
        Assert.Equal(
            EvidenceAcquisitionNeed.NotTargetable,
            State(ObservationCoverageStatus.None, RawEvidenceDurabilityStatus.Absent, targetable: false).Need);
    }

    // ---- nothing may be decided from an unassessed axis ---------------------------------------

    [Fact]
    public void An_unassessed_axis_refuses_rather_than_defaulting()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            State(ObservationCoverageStatus.Unjudged, RawEvidenceDurabilityStatus.HeldAndVerified).Need);

        Assert.Throws<DomainRuleViolationException>(() =>
            State(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.Unjudged).Need);
    }

    /// <summary>The canonical line carries both axes and the conclusion.</summary>
    [Fact]
    public void The_canonical_line_carries_both_axes()
    {
        Assert.Equal(
            "0000320193|Sufficient|Absent|DurabilityBackfillRequired",
            State(ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.Absent).Canonical());
    }
}
