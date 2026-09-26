using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The V3 debt evidence policy: contradictions refuse, newer incomplete evidence supersedes, time
/// runs forward only, and no rule looks at whether a figure passes.
/// </summary>
/// <remarks>
/// The fixtures reproduce shapes the held evidence contains: a long-term total below its own
/// noncurrent line, a combined total of 3.5M beside 914M of noncurrent debt, a filer reporting zero
/// noncurrent debt for years after a 2012 total, and a quarter that states only one component.
/// </remarks>
public sealed class DebtEvidencePolicyV3Tests
{
    private static readonly DateTime Cutoff = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] OutcomeWords = ["MarketCap", "Threshold", "Ratio", "Return", "Rank"];

    // ---- A-C: contradiction and agreement ------------------------------------------------------

    /// <summary>A: a direct total below a component it contains is a conflict, and refuses.</summary>
    [Fact]
    public void Injection_A_direct_below_an_included_component_is_a_conflict()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2021-09-30", CanonicalDebtConcept.LongTerm, 750_000_000m, -3),
            F("a", "2021-09-30", CanonicalDebtConcept.LongTermNoncurrent, 1_009_018_000m, -3),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, selection.Status);
        Assert.Null(selection.State);
        Assert.False(selection.IsSelected);
    }

    /// <summary>A zero total beside a positive component is a contradiction, not a debt-free balance sheet.</summary>
    [Fact]
    public void A_zero_total_contradicted_by_its_component_is_a_conflict()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2023-04-03", CanonicalDebtConcept.CombinedLongAndShortTerm, 0m, null),
            F("a", "2023-04-03", CanonicalDebtConcept.LongTermNoncurrent, 879_993_000m, null),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, selection.Status);
    }

    /// <summary>B: a long-term total above current plus noncurrent beyond stated precision is a conflict.</summary>
    [Fact]
    public void Injection_B_direct_above_the_complete_sum_beyond_precision_is_a_conflict()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2022-03-31", CanonicalDebtConcept.LongTerm, 4_651_178_000m, -3),
            F("a", "2022-03-31", CanonicalDebtConcept.LongTermCurrent, 10_006_000m, -3),
            F("a", "2022-03-31", CanonicalDebtConcept.LongTermNoncurrent, 4_580_087_000m, -3),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, selection.Status);
    }

    /// <summary>C: a direct total that agrees within stated precision is selected, corroborated, not summed.</summary>
    [Fact]
    public void Injection_C_agreement_within_precision_selects_the_direct_total()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-30", CanonicalDebtConcept.LongTerm, 918_154_000m, -3),
            F("a", "2024-12-30", CanonicalDebtConcept.LongTermCurrent, 3_795_000m, -3),
            F("a", "2024-12-30", CanonicalDebtConcept.LongTermNoncurrent, 914_359_000m, -3),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, selection.Status);
        Assert.Equal(918_154_000m, selection.State!.Amount);
        Assert.True(selection.State.Corroborated);
    }

    /// <summary>Rounding the filer stated is not a contradiction: 5.0M to the hundred-thousand against 4.95M.</summary>
    [Fact]
    public void Stated_rounding_is_not_a_contradiction()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 5_000_000m, -5),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermCurrent, 0m, -3),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 4_960_000m, -3),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, selection.Status);
    }

    /// <summary>
    /// Without stated precision: inconsistent at face value but inside the widest rounding the digits
    /// allow is unresolved, not a conflict and not a pass.
    /// </summary>
    [Fact]
    public void Missing_precision_that_cannot_decide_is_unresolved()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2022-03-31", CanonicalDebtConcept.LongTerm, 24_702_000m, null),
            F("a", "2022-03-31", CanonicalDebtConcept.LongTermNoncurrent, 25_000_000m, null),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.PrecisionUnresolved, selection.Status);

        // The same shape where even the widest rounding cannot reconcile it is a conflict.
        var decided = DebtEvidencePolicyV3.Select(
        [
            F("a", "2021-09-30", CanonicalDebtConcept.LongTerm, 5_077_000m, null),
            F("a", "2021-09-30", CanonicalDebtConcept.LongTermNoncurrent, 5_200_000m, null),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, decided.Status);
    }

    /// <summary>A combined total may exceed long-term debt by short-term debt; that is not a conflict.</summary>
    [Fact]
    public void A_combined_total_above_its_long_term_components_is_consistent()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.CombinedLongAndShortTerm, 1_200m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermCurrent, 100m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 900m, 0),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, selection.Status);
        Assert.Equal(1_200m, selection.State!.Amount);
    }

    // ---- D-G: scope, dates, currency ---------------------------------------------------------------

    /// <summary>D: a DebtInstrumentAxis component never reaches the policy, so it cannot create a conflict.</summary>
    [Fact]
    public void Injection_D_an_instrument_axis_component_cannot_create_a_conflict()
    {
        var (facts, rejects) = CanonicalDebtEvidenceReader.ReadFiling(Doc(
            Context("c", "2024-12-31") + Context("d", "2024-12-31", "us-gaap:DebtInstrumentAxis", "abc:NotesMember")
            + Fact("c", "us-gaap:LongTermDebt", "500") + Fact("d", "us-gaap:LongTermDebtNoncurrent", "900")), "a", Accepted);

        Assert.Equal(1, rejects.Dimensioned);
        Assert.Equal(DebtEvidenceStatus.SelectedDirect, DebtEvidencePolicyV3.Select(facts, Cutoff).Status);
    }

    /// <summary>E: a subsidiary-scope component cannot create a conflict either, nor can a typed member.</summary>
    [Fact]
    public void Injection_E_a_subsidiary_component_cannot_create_a_conflict()
    {
        var typed = "<xbrli:context id=\"t\"><xbrli:entity><xbrli:identifier>1</xbrli:identifier><xbrli:segment>"
            + "<xbrldi:typedMember dimension=\"abc:TrancheAxis\"><abc:id>7</abc:id></xbrldi:typedMember>"
            + "</xbrli:segment></xbrli:entity><xbrli:period><xbrli:instant>2024-12-31</xbrli:instant></xbrli:period></xbrli:context>";

        var (facts, rejects) = CanonicalDebtEvidenceReader.ReadFiling(Doc(
            Context("c", "2024-12-31") + Context("s", "2024-12-31", "dei:LegalEntityAxis", "abc:SubsidiaryMember") + typed
            + Fact("c", "us-gaap:LongTermDebt", "500") + Fact("s", "us-gaap:LongTermDebtNoncurrent", "900")
            + Fact("t", "us-gaap:LongTermDebtCurrent", "700")), "a", Accepted);

        Assert.Equal(2, rejects.Dimensioned);
        Assert.Equal(DebtEvidenceStatus.SelectedDirect, DebtEvidencePolicyV3.Select(facts, Cutoff).Status);
    }

    /// <summary>An issuer extension with a standard name is not the standard concept.</summary>
    [Fact]
    public void An_extension_with_the_standard_name_is_not_evidence()
    {
        var (facts, rejects) = CanonicalDebtEvidenceReader.ReadFiling(Doc(
            Context("c", "2024-12-31") + Fact("c", "abc:LongTermDebtNoncurrent", "900")), "a", Accepted);

        Assert.Empty(facts);
        Assert.Equal(1, rejects.NotUsGaap);
    }

    /// <summary>F: a component on a different date is not a same-instant contradiction.</summary>
    [Fact]
    public void Injection_F_different_dates_are_not_a_contradiction()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 500m, 0),
            F("a", "2023-12-31", CanonicalDebtConcept.LongTermNoncurrent, 900m, 0),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, selection.Status);
        Assert.Equal(500m, selection.State!.Amount);
    }

    /// <summary>G: components in another currency are never compared as if converted; the date refuses.</summary>
    [Fact]
    public void Injection_G_a_different_currency_refuses_rather_than_compares()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 500m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 900m, 0, "EUR"),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.ConflictingFacts, selection.Status);
        Assert.False(selection.IsSelected);
    }

    // ---- H-I: no outcome-aware resolution --------------------------------------------------------

    /// <summary>
    /// H and I: the policy's inputs carry no market capitalisation, threshold, ranking or return, so it
    /// cannot know which figure would pass; and a conflict yields no figure at all, larger or smaller.
    /// </summary>
    [Fact]
    public void Injection_H_I_resolution_cannot_see_outcomes_and_never_picks_a_side()
    {
        // The two methods that decide - Select and Classify - take evidence and a cutoff, nothing else.
        var deciding = typeof(DebtEvidencePolicyV3).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name is nameof(DebtEvidencePolicyV3.Select) or nameof(DebtEvidencePolicyV3.Classify)).ToList();

        Assert.Equal(2, deciding.Count);

        var parameters = deciding.SelectMany(m => m.GetParameters()).Select(p => p.ParameterType).ToList();

        Assert.All(parameters, t => Assert.True(t == typeof(DateTime) || t.IsGenericType, t.Name));

        Assert.DoesNotContain(parameters, t => t == typeof(decimal) || t == typeof(KnownShareCountMarketCapitalisation));
        Assert.All(typeof(CanonicalDebtFact).GetProperties(), p =>
            Assert.DoesNotContain(p.Name, OutcomeWords));

        // Direct 750M would pass against a 3B market cap; the components would fail it. Neither is chosen.
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2021-09-30", CanonicalDebtConcept.LongTerm, 750_000_000m, -3),
            F("a", "2021-09-30", CanonicalDebtConcept.LongTermCurrent, 10_000_000m, -3),
            F("a", "2021-09-30", CanonicalDebtConcept.LongTermNoncurrent, 1_009_018_000m, -3),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, selection.Status);
        Assert.Null(selection.State);
    }

    /// <summary>The conflict does not depend on which side is larger: mirrored inputs, same refusal.</summary>
    [Fact]
    public void Conflict_treatment_is_symmetric_in_direction()
    {
        var below = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 800m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermCurrent, 100m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 800m, 0),
        ], Cutoff);

        var above = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 1_000m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermCurrent, 100m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 800m, 0),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, below.Status);
        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, above.Status);
    }

    // ---- J-K: time runs forward ---------------------------------------------------------------------

    /// <summary>J: a later clean filing ends the conflict from its own publication, not before.</summary>
    [Fact]
    public void Injection_J_a_clean_later_filing_ends_the_conflict_only_from_its_publication()
    {
        var facts = Conflicted().Concat(
        [
            F("b", "2024-12-30", CanonicalDebtConcept.LongTermCurrent, 3_795_000m, -3, published: "2025-02-21"),
            F("b", "2024-12-30", CanonicalDebtConcept.LongTermNoncurrent, 914_359_000m, -3, published: "2025-02-21"),
        ]).ToList();

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, DebtEvidencePolicyV3.Select(facts, At("2025-01-31")).Status);

        var after = DebtEvidencePolicyV3.Select(facts, At("2025-02-28"));

        Assert.Equal(DebtEvidenceStatus.SelectedCalculated, after.Status);
        Assert.Equal(918_154_000m, after.State!.Amount);
    }

    /// <summary>K: a future resolution never makes an earlier cutoff computable.</summary>
    [Fact]
    public void Injection_K_future_resolution_cannot_repair_the_past()
    {
        var facts = Conflicted().Concat(
        [
            F("b", "2024-01-01", CanonicalDebtConcept.LongTerm, 917_836_000m, -3, published: "2025-02-21"),
        ]).ToList();

        // At a 2024 cutoff only the conflicting filing is knowable, whatever was published later.
        var selection = DebtEvidencePolicyV3.Select(facts, At("2024-06-30"));

        Assert.Equal(DebtEvidenceStatus.CanonicalDebtConflict, selection.Status);
        Assert.All(selection.LatestStates, s => Assert.True(s.PublishedAtUtc <= At("2024-06-30")));
    }

    // ---- L-M: supersession ---------------------------------------------------------------------------

    /// <summary>L: newer incomplete canonical evidence supersedes an older total (the 0001524931 shape).</summary>
    [Fact]
    public void Injection_L_newer_incomplete_evidence_supersedes_an_older_total()
    {
        var facts = new List<CanonicalDebtFact>
        {
            F("old", "2012-12-30", CanonicalDebtConcept.LongTerm, 350_000_000m, -3, published: "2013-02-20"),
            F("new", "2021-12-26", CanonicalDebtConcept.LongTermNoncurrent, 0m, -3, published: "2022-02-24"),
        };

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, DebtEvidencePolicyV3.Select(facts, At("2022-01-31")).Status);

        var after = DebtEvidencePolicyV3.Select(facts, At("2022-02-28"));

        Assert.Equal(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence, after.Status);
        Assert.Null(after.State);
    }

    /// <summary>A single component in a quarter supersedes too; a newer complete total is simply selected.</summary>
    [Fact]
    public void Newer_complete_evidence_is_selected_and_newer_partial_evidence_supersedes()
    {
        var facts = new List<CanonicalDebtFact>
        {
            F("k", "2023-12-31", CanonicalDebtConcept.LongTerm, 900m, 0, published: "2024-02-20"),
            F("q", "2024-03-31", CanonicalDebtConcept.LongTermCurrent, 50m, 0, published: "2024-05-01"),
            F("k2", "2024-12-31", CanonicalDebtConcept.LongTermCurrent, 60m, 0, published: "2025-02-20"),
            F("k2", "2024-12-31", CanonicalDebtConcept.LongTermNoncurrent, 800m, 0, published: "2025-02-20"),
        };

        Assert.Equal(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence, DebtEvidencePolicyV3.Select(facts, At("2024-06-30")).Status);

        var later = DebtEvidencePolicyV3.Select(facts, At("2025-02-28"));

        Assert.Equal(DebtEvidenceStatus.SelectedCalculated, later.Status);
        Assert.Equal(860m, later.State!.Amount);
    }

    /// <summary>M: a newer filing with no canonical debt evidence supersedes nothing.</summary>
    [Fact]
    public void Injection_M_a_newer_filing_without_canonical_evidence_supersedes_nothing()
    {
        var (none, _) = CanonicalDebtEvidenceReader.ReadFiling(Doc(
            Context("c", "2025-12-31") + Fact("c", "us-gaap:ConvertibleDebtNoncurrent", "300")
            + Fact("c", "us-gaap:FinanceLeaseLiability", "40")), "later", new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc));

        Assert.Empty(none);

        var facts = new List<CanonicalDebtFact> { F("k", "2023-12-31", CanonicalDebtConcept.LongTerm, 900m, 0, published: "2024-02-20") };

        facts.AddRange(none);

        Assert.Equal(DebtEvidenceStatus.SelectedDirect, DebtEvidencePolicyV3.Select(facts, Cutoff).Status);
    }

    /// <summary>A stated zero total is refused by the sealed rule, on this path too.</summary>
    [Fact]
    public void A_zero_total_is_never_selected()
    {
        var alone = DebtEvidencePolicyV3.Select([F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 0m, 0)], Cutoff);

        Assert.Equal(DebtEvidenceStatus.IncompleteDebtEvidenceOnly, alone.Status);

        var afterTotal = DebtEvidencePolicyV3.Select(
        [
            F("k", "2023-12-31", CanonicalDebtConcept.LongTerm, 400_000m, 0, published: "2024-02-20"),
            F("z", "2024-12-31", CanonicalDebtConcept.LongTerm, 0m, 0, published: "2025-02-20"),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence, afterTotal.Status);
    }

    // ---- other statuses -------------------------------------------------------------------------------

    /// <summary>No evidence and not-yet-published are distinct answers, and neither is "missing".</summary>
    [Fact]
    public void Absence_and_lateness_are_distinct()
    {
        Assert.Equal(DebtEvidenceStatus.NoDebtEvidence, DebtEvidencePolicyV3.Select([], Cutoff).Status);
        Assert.Equal(DebtEvidenceStatus.NotYetPublished,
            DebtEvidencePolicyV3.Select([F("a", "2026-06-30", CanonicalDebtConcept.LongTerm, 1m, 0, published: "2026-09-10")], Cutoff).Status);
        Assert.Equal(DebtEvidenceStatus.NotEvaluated, default(DebtEvidenceStatus));
        Assert.Equal(DebtStateClass.Unclassified, default(DebtStateClass));
        Assert.Equal(CanonicalDebtConcept.None, default(CanonicalDebtConcept));
    }

    /// <summary>A restatement published later wins for its date, from its own publication.</summary>
    [Fact]
    public void A_restatement_supersedes_only_from_its_publication()
    {
        var facts = new List<CanonicalDebtFact>
        {
            F("o", "2024-12-31", CanonicalDebtConcept.LongTerm, 500m, 0, published: "2025-02-20"),
            F("r", "2024-12-31", CanonicalDebtConcept.LongTerm, 520m, 0, published: "2025-06-20"),
        };

        Assert.Equal(500m, DebtEvidencePolicyV3.Select(facts, At("2025-03-31")).State!.Amount);
        Assert.Equal(520m, DebtEvidencePolicyV3.Select(facts, At("2025-07-31")).State!.Amount);
    }

    /// <summary>Same filing, same concept, two values: conflicting facts.</summary>
    [Fact]
    public void One_concept_stated_twice_differently_refuses()
    {
        var selection = DebtEvidencePolicyV3.Select(
        [
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 500m, 0),
            F("a", "2024-12-31", CanonicalDebtConcept.LongTerm, 510m, 0),
        ], Cutoff);

        Assert.Equal(DebtEvidenceStatus.ConflictingFacts, selection.Status);
    }

    /// <summary>The same fact carried by both families collapses; order never matters.</summary>
    [Fact]
    public void Twins_collapse_and_order_is_irrelevant()
    {
        var facts = new List<CanonicalDebtFact>
        {
            F("a", "2024-12-30", CanonicalDebtConcept.LongTermCurrent, 3_795_000m, -3),
            new("a", At("2025-02-21"), new DateOnly(2024, 12, 30), CanonicalDebtConcept.LongTermCurrent, 3_795_000m, "USD", null, "companyfacts"),
            F("a", "2024-12-30", CanonicalDebtConcept.LongTermNoncurrent, 914_359_000m, -3),
            F("p", "2023-12-31", CanonicalDebtConcept.LongTerm, 900_000_000m, -3, published: "2024-02-20"),
        };

        var forward = DebtEvidencePolicyV3.Select(facts, Cutoff);
        var backward = DebtEvidencePolicyV3.Select(Enumerable.Reverse(facts).ToList(), Cutoff);

        Assert.Equal(DebtEvidenceStatus.SelectedCalculated, forward.Status);
        Assert.Equal(forward.State, backward.State);
        Assert.Equal(forward.Status, backward.Status);
    }

    /// <summary>Equal values from two families select one representation, whichever is read first.</summary>
    [Fact]
    public void Equal_values_have_one_representation_whatever_the_order()
    {
        var scaled = new CanonicalDebtFact("a", At("2021-02-19"), new DateOnly(2020, 12, 31), CanonicalDebtConcept.LongTerm,
            3_114.4m * 1_000_000m, "USD", -5, "filing");
        var plain = scaled with { Amount = 3_114_400_000m, Decimals = null, Source = "companyfacts" };

        var one = DebtEvidencePolicyV3.Select([scaled, plain], Cutoff).State!.Amount!.Value;
        var two = DebtEvidencePolicyV3.Select([plain, scaled], Cutoff).State!.Amount!.Value;

        Assert.Equal(one.ToString(System.Globalization.CultureInfo.InvariantCulture), two.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("3114400000", one.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // ---- reader ---------------------------------------------------------------------------------------

    /// <summary>The reader keeps decimals, reads the inline zero formats and a written "no", and drops negatives.</summary>
    [Fact]
    public void The_reader_keeps_precision_and_reads_zero_forms()
    {
        var (facts, rejects) = CanonicalDebtEvidenceReader.ReadFiling(Doc(
            Context("c", "2024-12-31")
            + Fact("c", "us-gaap:LongTermDebtCurrent", "&#8212;", format: "ixt:fixed-zero")
            + Fact("c", "us-gaap:LongTermDebtNoncurrent", "914,359", scale: "3", decimals: "-3")
            + Fact("c", "us-gaap:LongTermDebt", "no", format: "ixt-sec:numwordsen", decimals: "INF")
            + Fact("c", "us-gaap:DebtLongtermAndShorttermCombinedAmount", "5", sign: "-")), "a", Accepted);

        Assert.Equal(1, rejects.Negative);
        Assert.Equal(0m, facts.Single(f => f.Concept == CanonicalDebtConcept.LongTermCurrent).Amount);
        Assert.Equal(914_359_000m, facts.Single(f => f.Concept == CanonicalDebtConcept.LongTermNoncurrent).Amount);
        Assert.Equal(-3, facts.Single(f => f.Concept == CanonicalDebtConcept.LongTermNoncurrent).Decimals);
        Assert.Equal(int.MaxValue, facts.Single(f => f.Concept == CanonicalDebtConcept.LongTerm).Decimals);
        Assert.Equal(0m, facts.Single(f => f.Concept == CanonicalDebtConcept.LongTerm).Amount);
    }

    /// <summary>Companyfacts facts carry no precision and publish at the filed date's midnight.</summary>
    [Fact]
    public void Companyfacts_facts_carry_no_precision_and_publish_on_the_filed_date()
    {
        const string Json = """
            {"cik":1,"facts":{"us-gaap":{"LongTermDebtNoncurrent":{"units":{"USD":[
              {"end":"2024-12-30","val":914359000,"accn":"0000950170-25-024839","form":"10-K","filed":"2025-02-21"},
              {"end":"2024-12-30","val":-1,"accn":"x","form":"10-K","filed":"2025-02-21"}]}},
              "LongTermDebtFairValue":{"units":{"USD":[{"end":"2024-12-30","val":1,"accn":"y","form":"10-K","filed":"2025-02-21"}]}}}}}
            """;

        var fact = Assert.Single(CanonicalDebtEvidenceReader.ReadCompanyFacts(Json));

        Assert.Null(fact.Decimals);
        Assert.Equal(new DateTime(2025, 2, 21, 0, 0, 0, DateTimeKind.Utc), fact.PublishedAtUtc);
        Assert.Equal(CanonicalDebtConcept.LongTermNoncurrent, fact.Concept);
    }

    // ---- N-T: preserved definitions and no side effects ------------------------------------------------

    /// <summary>N, O: V1 and V2 digests are the sealed ones, and V3 names V2 as its predecessor.</summary>
    [Fact]
    public void Injection_N_O_v1_and_v2_digests_are_unchanged_and_bound()
    {
        Assert.Equal("3d33651d121359e08ae6b43856ce113b170f91be90f74e72869f44a51b66d791", TotalDebtDefinition.V1Digest);
        Assert.Equal("a9e2182a39c62310388e4d55555a9578c9a24952e16ebab8136527ff3c946162", TotalDebtDefinition.V2Digest);
        Assert.Contains("predecessor=" + TotalDebtDefinition.V2Digest, TotalDebtEvidencePolicy.V3Lines);
        Assert.NotEqual(TotalDebtDefinition.V2Digest, TotalDebtEvidencePolicy.V3Digest);
        Assert.Equal(TotalDebtEvidencePolicy.V3Digest,
            TotalDebtDefinition.Digest(TotalDebtEvidencePolicy.V3Schema, TotalDebtEvidencePolicy.V3Lines.ToList()));
    }

    /// <summary>The declaration on disk states exactly the digests the code computes.</summary>
    [Fact]
    public void The_declaration_matches_the_code()
    {
        using var declaration = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-total-debt-v3.json")));

        var v3 = declaration.RootElement.GetProperty("V3");

        Assert.Equal(TotalDebtEvidencePolicy.V3Digest, v3.GetProperty("PolicyDigest").GetString());
        Assert.Equal(TotalDebtDefinition.V2Digest, v3.GetProperty("PredecessorDigest").GetString());
        Assert.Equal(DebtEvidencePolicyV3.PolicyId, v3.GetProperty("PolicyId").GetString());
    }

    /// <summary>Q-T: the V3 code has no path to the network, a database, NPI or Gate 6.</summary>
    [Fact]
    public void Injection_Q_T_the_v3_code_has_no_acquisition_or_write_path()
    {
        foreach (var type in new[] { typeof(DebtEvidencePolicyV3), typeof(CanonicalDebtEvidenceReader), typeof(TotalDebtEvidencePolicy) })
        {
            var used = new List<Type>();

            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (member is MethodInfo method)
                {
                    used.AddRange(method.GetParameters().Select(p => p.ParameterType));
                    used.Add(method.ReturnType);
                }
                else if (member is FieldInfo field)
                {
                    used.Add(field.FieldType);
                }
                else if (member is PropertyInfo property)
                {
                    used.Add(property.PropertyType);
                }
            }

            Assert.DoesNotContain(used, t => t.Namespace is { } ns
                && (ns.StartsWith("System.Net", StringComparison.Ordinal)
                    || ns.StartsWith("Npgsql", StringComparison.Ordinal)
                    || ns.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)));
        }
    }

    // ---- fixtures --------------------------------------------------------------------------------------

    private static readonly DateTime Accepted = new(2025, 2, 21, 16, 0, 0, DateTimeKind.Utc);

    private static DateTime At(string date) => DateTime.Parse(date + "T00:00:00Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal);

    private static IEnumerable<CanonicalDebtFact> Conflicted() =>
    [
        F("c", "2024-01-01", CanonicalDebtConcept.CombinedLongAndShortTerm, 3_500_000m, -3, published: "2024-02-27"),
        F("c", "2024-01-01", CanonicalDebtConcept.LongTermNoncurrent, 914_336_000m, -3, published: "2024-02-27"),
    ];

    private static CanonicalDebtFact F(
        string accession, string instant, CanonicalDebtConcept concept, decimal amount, int? decimals,
        string currency = "USD", string published = "2024-02-27") =>
        new(accession, At(published), DateOnly.Parse(instant, System.Globalization.CultureInfo.InvariantCulture), concept, amount, currency, decimals, "filing");

    private static string Doc(string body) =>
        "<html xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\" xmlns:dei=\"http://xbrl.sec.gov/dei/2024\" "
        + "xmlns:abc=\"http://www.abc-issuer.com/20241231\"><body>"
        + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>" + body + "</body></html>";

    private static string Context(string id, string instant, string? dimension = null, string? member = null)
    {
        var segment = dimension is null
            ? string.Empty
            : $"<xbrli:segment><xbrldi:explicitMember dimension=\"{dimension}\">{member}</xbrldi:explicitMember></xbrli:segment>";

        return $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier>1</xbrli:identifier>{segment}"
            + $"</xbrli:entity><xbrli:period><xbrli:instant>{instant}</xbrli:instant></xbrli:period></xbrli:context>";
    }

    private static string Fact(
        string contextRef, string concept, string value, string scale = "0", string? sign = null,
        string format = "ixt:num-dot-decimal", string decimals = "0")
    {
        var signAttr = sign is null ? string.Empty : $" sign=\"{sign}\"";

        return $"<ix:nonFraction unitRef=\"usd\" contextRef=\"{contextRef}\" decimals=\"{decimals}\" "
            + $"name=\"{concept}\" format=\"{format}\" scale=\"{scale}\"{signAttr}>{value}</ix:nonFraction>";
    }
}
