using System.Reflection;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Observations;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// Re-acquiring lost evidence adds history. It never rewrites it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Twenty-seven sealed members have financial figures whose authoritative bytes the DOM-3C
/// wipe destroyed.</strong> A CompanyFacts request today returns a document generated from
/// everything the filer has filed since - it is <em>new evidence after a loss</em>, not the
/// original, and the loss ledger requires exactly that distinction: bytes that differ in any way
/// are a new document and never close the old record.
/// </para>
/// <para>
/// The temptation, when the new document restates facts the platform already holds, is to tidy up:
/// relink the old observations to the new artifact, backdate a retrieval instant, or delete the
/// duplicates. Each of those turns a recoverable gap into a falsified history, and none of them
/// would be visible afterwards. These rules make all three unrepresentable rather than
/// discouraged.
/// </para>
/// </remarks>
public sealed class NewEvidenceAfterLossRuleTests
{
    /// <summary>
    /// A recorded observation exposes no way to change what it says or where it came from.
    /// </summary>
    /// <remarks>
    /// Checked on the compiled type. Provenance carries the three timestamps every historical
    /// answer is built from; a settable one is all it would take to backdate a fact acquired today
    /// so that it appeared to have been held all along.
    /// </remarks>
    [Fact]
    public void A_recorded_observation_cannot_be_rewritten()
    {
        foreach (var property in typeof(Observation).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.True(
                property.SetMethod is null || !property.SetMethod.IsPublic,
                $"Observation.{property.Name} is publicly settable. A recorded fact whose "
                + "provenance can be edited is a history that can be rewritten to match whatever "
                + "evidence arrived later.");
        }

        foreach (var property in typeof(Provenance).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.True(
                property.SetMethod is null || !property.SetMethod.IsPublic,
                $"Provenance.{property.Name} is publicly settable.");
        }
    }

    /// <summary>
    /// Nothing on the observation or provenance surface offers a mutation verb.
    /// </summary>
    /// <remarks>
    /// The property check above closes direct assignment; this closes the other shape the same
    /// mistake takes - an <c>Update</c>, <c>Rewrite</c> or <c>Relink</c> method that edits in place
    /// while looking like ordinary domain behaviour. <c>Copy</c> is permitted and is not a
    /// mutation: it returns an equal instance so the persistence layer cannot share one owned
    /// object between two owners.
    /// </remarks>
    [Fact]
    public void Neither_observation_nor_provenance_offers_a_mutation_verb()
    {
        var banned = new[] { "Update", "Rewrite", "Relink", "Replace", "Backdate", "Delete", "Set", "Amend" };

        foreach (var type in new[] { typeof(Observation), typeof(Provenance) })
        {
            var offenders = type
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(method => method.Name)
                .Where(name => banned.Any(verb => name.StartsWith(verb, StringComparison.Ordinal)))
                .ToList();

            Assert.True(
                offenders.Count == 0,
                $"{type.Name} exposes {string.Join(", ", offenders)}. New evidence after a loss is "
                + "appended; nothing edits what was already recorded.");
        }
    }

    /// <summary>
    /// The durability axis stays separate, so re-acquisition is planned rather than assumed away.
    /// </summary>
    /// <remarks>
    /// The planning half of the same rule. If holding figures implied holding evidence, the 27
    /// members whose bytes were lost would be classed complete and never re-acquired - and the
    /// history that cannot be re-derived would quietly stay that way.
    /// </remarks>
    [Fact]
    public void Coverage_and_durability_remain_independent_inputs_to_the_plan()
    {
        var satisfied = new SubjectEvidenceState(
            "0000320193", ObservationCoverageStatus.Sufficient, RawEvidenceDurabilityStatus.Absent);

        Assert.False(satisfied.IsFullySatisfied);
        Assert.Equal(EvidenceAcquisitionNeed.DurabilityBackfillRequired, satisfied.Need);

        // And a member whose bytes are held is never queued for a provider request, whatever its
        // coverage - the rule that keeps re-acquisition from becoming re-fetching.
        foreach (var coverage in Enum.GetValues<ObservationCoverageStatus>()
            .Where(status => status != ObservationCoverageStatus.Unjudged))
        {
            Assert.NotEqual(
                EvidenceAcquisitionNeed.ProviderAcquisitionRequired,
                new SubjectEvidenceState("0000320193", coverage, RawEvidenceDurabilityStatus.HeldAndVerified).Need);
        }
    }
}
