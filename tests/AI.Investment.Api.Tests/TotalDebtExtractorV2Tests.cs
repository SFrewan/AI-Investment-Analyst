using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The V2 total-debt definition: V1 preserved exactly, one calculated rule admitted, and every
/// construction that merely looks like total debt refused.
/// </summary>
/// <remarks>
/// The fixtures reproduce shapes the held corpus contains: a filer whose sealed tag appears only on a
/// debt-instrument axis, a filer that reports current and noncurrent maturities and no total, and a
/// filer whose lease-inclusive noncurrent line sits beside a current-maturities line.
/// </remarks>
public sealed class TotalDebtExtractorV2Tests
{
    private const string Current = "us-gaap:LongTermDebtCurrent";

    private const string Noncurrent = "us-gaap:LongTermDebtNoncurrent";

    private const string LongTerm = "us-gaap:LongTermDebt";

    private static readonly string[] SealedV1Tags = ["DebtLongtermAndShorttermCombinedAmount", "LongTermDebt"];

    // ---- V1 preserved --------------------------------------------------------------------------

    /// <summary>K: the V1 definition digest is the one SHAR-DATA-1C sealed.</summary>
    [Fact]
    public void The_v1_definition_digest_is_unchanged()
    {
        Assert.Equal(TotalDebtDefinition.V1SealedDigest, TotalDebtDefinition.V1Digest);
        Assert.Equal("3d33651d121359e08ae6b43856ce113b170f91be90f74e72869f44a51b66d791", TotalDebtDefinition.V1Digest);
    }

    /// <summary>J: V1 is not overwritten - its identity, tags and order stand exactly as sealed.</summary>
    [Fact]
    public void V1_is_not_overwritten()
    {
        Assert.Equal("TotalDebtExtractor@1", TotalDebtExtractor.ExtractorId);
        Assert.Equal(SealedV1Tags, TotalDebtExtractor.Concepts);
        Assert.Equal("research.shariah.latest-knowable-debt@1", LatestKnowableDebt.SelectorId);

        // V1 still refuses the components, because V1 never named them.
        Assert.Equal(TotalDebtOutcome.NoFact, TotalDebtExtractor.Read(ComponentsOnly("100", "900")).Outcome);
    }

    /// <summary>V2 binds V1 as its predecessor and declares itself as version 2.</summary>
    [Fact]
    public void V2_binds_its_predecessor_and_its_authority()
    {
        Assert.Contains("version=2", TotalDebtDefinition.V2Lines);
        Assert.Contains("predecessor=" + TotalDebtDefinition.V1SealedDigest, TotalDebtDefinition.V2Lines);
        Assert.Contains("direct-equivalent-aliases=none", TotalDebtDefinition.V2Lines);
        Assert.Contains("authority=sec-companyfacts-concept-descriptions:" + TotalDebtDefinition.AuthorityDigest,
            TotalDebtDefinition.V2Lines);
        Assert.NotEqual(TotalDebtDefinition.V1Digest, TotalDebtDefinition.V2Digest);
        Assert.Equal("TotalDebtExtractor@2", TotalDebtExtractorV2.ExtractorId);
    }

    /// <summary>The declaration on disk states exactly the digests the code computes.</summary>
    [Fact]
    public void The_declaration_matches_the_code()
    {
        using var declaration = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-total-debt-v2.json")));

        var root = declaration.RootElement;

        Assert.Equal(TotalDebtDefinition.V1Digest, root.GetProperty("V1Preserved").GetProperty("DefinitionDigest").GetString());
        Assert.Equal(TotalDebtDefinition.V2Digest, root.GetProperty("V2").GetProperty("DefinitionDigest").GetString());
        Assert.Equal(TotalDebtDefinition.V1SealedDigest, root.GetProperty("V2").GetProperty("PredecessorDigest").GetString());
        Assert.Equal(TotalDebtDefinition.AuthorityDigest, root.GetProperty("Authority").GetProperty("AuthorityDigest").GetString());
        Assert.Equal(TotalDebtExtractorV2.ExtractorId, root.GetProperty("V2").GetProperty("ExtractorId").GetString());
        Assert.Empty(root.GetProperty("V2").GetProperty("DirectEquivalentAliasesAccepted").EnumerateArray());
    }

    /// <summary>The V2 digest is a pure function of its lines, stable across calls and processes.</summary>
    [Fact]
    public void The_v2_digest_is_stable()
    {
        Assert.Equal(TotalDebtDefinition.V2Digest, TotalDebtDefinition.V2Digest);
        Assert.Equal(64, TotalDebtDefinition.V2Digest.Length);
        Assert.Equal(TotalDebtDefinition.V2Digest,
            TotalDebtDefinition.Digest(TotalDebtDefinition.V2Schema, TotalDebtDefinition.V2Lines.ToList()));
    }

    /// <summary>The authority rests on three concepts sharing one basis and one lease exclusion.</summary>
    [Fact]
    public void The_authority_states_one_basis_and_one_lease_exclusion()
    {
        var descriptions = TotalDebtDefinition.AuthorityLines
            .Where(l => l.StartsWith("us-gaap:LongTermDebt", StringComparison.Ordinal))
            .Select(l => l.Split('|', 3)[2])
            .ToList();

        Assert.Equal(3, descriptions.Count);
        Assert.All(descriptions, d => Assert.Contains("unamortized (discount) premium and debt issuance costs", d));
        Assert.All(descriptions, d => Assert.EndsWith("Excludes capital lease obligations.", d));
    }

    // ---- direct V1 figures pass through untouched ----------------------------------------------

    /// <summary>A sealed tag present is the answer, and a component beside it changes nothing.</summary>
    [Fact]
    public void A_direct_v1_figure_wins_and_components_are_not_consulted()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31")
            + Fact("c1", LongTerm, "500")
            + Fact("c1", Current, "100")
            + Fact("c1", Noncurrent, "900")));

        Assert.Equal(TotalDebtProvenance.DirectReportedTotalDebt, reading.Provenance);
        Assert.Equal(500m, reading.Value!.Amount);
        Assert.Same(reading.V1.Consolidated, reading.Value);
        Assert.Empty(reading.Components);
    }

    /// <summary>A V1 conflict stays a refusal; the calculated rule cannot route around it.</summary>
    [Fact]
    public void A_v1_conflict_is_not_bypassed_by_calculation()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Context("c2", "2024-12-31")
            + Fact("c1", LongTerm, "500") + Fact("c2", LongTerm, "600")
            + Fact("c1", Current, "100") + Fact("c1", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.ConflictingDebtFacts, reading.Refusal);
        Assert.Null(reading.Value);
    }

    // ---- the calculated rule -------------------------------------------------------------------

    /// <summary>Current plus noncurrent, same undimensioned instant, is admitted and labelled calculated.</summary>
    [Fact]
    public void Current_and_noncurrent_on_one_instant_are_calculated_and_say_so()
    {
        var reading = TotalDebtExtractorV2.Read(ComponentsOnly("3,795", "914,359", scale: "3"));

        Assert.Equal(TotalDebtProvenance.CalculatedTotalDebtFromComponents, reading.Provenance);
        Assert.Equal(918_154_000m, reading.Value!.Amount);
        Assert.Equal("LongTermDebtCurrent+LongTermDebtNoncurrent", reading.Value.Concept);
        Assert.Equal(new DateOnly(2024, 12, 30), reading.Value.AsOfDate);
        Assert.Equal("USD", reading.Value.Currency);
        Assert.Equal(2, reading.Components.Count);
        Assert.NotEqual(TotalDebtProvenance.DirectReportedTotalDebt, reading.Provenance);
    }

    /// <summary>A current line written as a dash is zero, and the noncurrent balance is the total.</summary>
    [Fact]
    public void A_zero_dash_component_is_zero_not_missing()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2021-12-31")
            + Fact("c1", Current, "&#8212;", format: "ixt:fixed-zero")
            + Fact("c1", Noncurrent, "24,626", scale: "3")));

        Assert.Equal(TotalDebtProvenance.CalculatedTotalDebtFromComponents, reading.Provenance);
        Assert.Equal(24_626_000m, reading.Value!.Amount);
    }

    /// <summary>Both components zero is refused: a calculated zero would manufacture a pass.</summary>
    [Fact]
    public void Both_components_zero_is_refused()
    {
        var reading = TotalDebtExtractorV2.Read(ComponentsOnly("0", "0"));

        Assert.Equal(TotalDebtRefusal.OtherExplicitReason, reading.Refusal);
        Assert.Null(reading.Value);
    }

    /// <summary>The latest instant carrying both components is used; the comparative is not.</summary>
    [Fact]
    public void The_latest_complete_instant_wins_over_the_comparative()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("p", "2023-12-31") + Context("c", "2024-12-31")
            + Fact("p", Current, "10") + Fact("p", Noncurrent, "90")
            + Fact("c", Current, "20") + Fact("c", Noncurrent, "80")));

        Assert.Equal(100m, reading.Value!.Amount);
        Assert.Equal(new DateOnly(2024, 12, 31), reading.Value.AsOfDate);
        Assert.All(reading.Components, c => Assert.Equal(new DateOnly(2024, 12, 31), c.AsOfDate));
    }

    // ---- failure injections --------------------------------------------------------------------

    /// <summary>A: LongTermDebtNoncurrent alone is one component, never the total.</summary>
    [Fact]
    public void Injection_A_noncurrent_alone_is_not_total_debt()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(Context("c1", "2024-12-31") + Fact("c1", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.ComponentSetIncomplete, reading.Refusal);
        Assert.Null(reading.Value);
        Assert.DoesNotContain(TotalDebtDefinition.V2Lines, l => l.StartsWith("direct-concepts=", StringComparison.Ordinal)
            && l.Contains("Noncurrent", StringComparison.Ordinal));
    }

    /// <summary>B: a figure on DebtInstrumentAxis is a note or facility, never the issuer total.</summary>
    [Fact]
    public void Injection_B_debt_instrument_axis_is_not_total_debt()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("d", "2024-12-31", "us-gaap:DebtInstrumentAxis", "abc:ConvertibleNotesMember")
            + Fact("d", LongTerm, "188,786", scale: "3")
            + Fact("d", Current, "10") + Fact("d", Noncurrent, "90")));

        Assert.Equal(TotalDebtRefusal.DebtInstrumentDimensionOnly, reading.Refusal);
        Assert.Null(reading.Value);
    }

    /// <summary>C: LongTermDebt and ShortTermBorrowings are never summed without a sealed formula.</summary>
    [Fact]
    public void Injection_C_long_and_short_term_are_not_summed()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Fact("c1", LongTerm, "700") + Fact("c1", "us-gaap:ShortTermBorrowings", "300")));

        Assert.Equal(TotalDebtProvenance.DirectReportedTotalDebt, reading.Provenance);
        Assert.Equal(700m, reading.Value!.Amount);

        var shortOnly = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Fact("c1", "us-gaap:ShortTermBorrowings", "300") + Fact("c1", Noncurrent, "700")));

        Assert.Equal(TotalDebtRefusal.ComponentSetIncomplete, shortOnly.Refusal);
    }

    /// <summary>D: a component stated twice with different amounts refuses rather than choose.</summary>
    [Fact]
    public void Injection_D_overlapping_component_statements_refuse()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("a", "2024-12-31") + Context("b", "2024-12-31")
            + Fact("a", Current, "100") + Fact("b", Current, "150") + Fact("a", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.ConflictingDebtFacts, reading.Refusal);

        // A lease-inclusive current line is a different concept and is never a third addend.
        var lease = TotalDebtExtractorV2.Read(Doc(
            Context("a", "2024-12-31")
            + Fact("a", Current, "100") + Fact("a", Noncurrent, "900")
            + Fact("a", "us-gaap:LongTermDebtAndCapitalLeaseObligationsCurrent", "130")));

        Assert.Equal(1_000m, lease.Value!.Amount);
    }

    /// <summary>E: current and noncurrent on different dates are never combined.</summary>
    [Fact]
    public void Injection_E_components_on_different_dates_refuse()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("q1", "2024-03-31") + Context("q2", "2024-06-30")
            + Fact("q1", Current, "100") + Fact("q2", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.ContextMismatch, reading.Refusal);
        Assert.Null(reading.Value);
    }

    /// <summary>F: an issuer extension with the standard name or a friendly label is not the concept.</summary>
    [Fact]
    public void Injection_F_extension_concepts_are_not_matched_by_name_or_label()
    {
        var sameName = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31")
            + Fact("c1", "abc:LongTermDebtCurrent", "100") + Fact("c1", "abc:LongTermDebtNoncurrent", "900")));

        Assert.Equal(TotalDebtRefusal.IssuerExtensionUnmapped, sameName.Refusal);
        Assert.Null(sameName.Value);

        var friendly = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Fact("c1", "abc:LongtermDebtfromContinuingOperationsGross", "1,528")));

        Assert.Equal(TotalDebtRefusal.NoCanonicalDebtConcept, friendly.Refusal);
    }

    /// <summary>
    /// A filer reporting only one instrument class is refused for a semantic reason, not as absent:
    /// convertible notes are debt, and they are not total debt.
    /// </summary>
    [Fact]
    public void A_single_instrument_class_is_refused_as_not_equivalent()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Fact("c1", "us-gaap:ConvertibleDebtNoncurrent", "283,628", scale: "3")));

        Assert.Equal(TotalDebtRefusal.NoSemanticallyEquivalentConcept, reading.Refusal);
        Assert.Contains("ConvertibleDebtNoncurrent", reading.Reason, StringComparison.Ordinal);
        Assert.Null(reading.Value);

        // The same concept on an instrument axis is not a reported balance of the issuer at all.
        var dimensioned = TotalDebtExtractorV2.Read(Doc(
            Context("d", "2024-12-31", "us-gaap:DebtInstrumentAxis", "abc:NotesMember")
            + Fact("d", "us-gaap:ConvertibleDebtNoncurrent", "283,628", scale: "3")));

        Assert.Equal(TotalDebtRefusal.NoCanonicalDebtConcept, dimensioned.Refusal);
    }

    /// <summary>The rejected set names every observed near-equivalent, each with a semantic reason.</summary>
    [Theory]
    [InlineData("LongTermDebtNoncurrent")]
    [InlineData("DebtInstrumentCarryingAmount")]
    [InlineData("LongTermDebtAndCapitalLeaseObligationsIncludingCurrentMaturities")]
    [InlineData("DebtCurrent")]
    [InlineData("FinanceLeaseLiability")]
    public void Rejected_concepts_are_declared_with_a_reason(string concept)
    {
        var line = Assert.Single(TotalDebtDefinition.RejectedConcepts, l => l.StartsWith(concept + "|", StringComparison.Ordinal));

        Assert.Contains(":", line[(concept.Length + 1)..], StringComparison.Ordinal);
        Assert.DoesNotContain(concept, TotalDebtExtractor.Concepts);
    }

    /// <summary>G: a subsidiary's balance is not the issuer's.</summary>
    [Fact]
    public void Injection_G_subsidiary_dimension_refuses()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("s", "2024-12-31", "dei:LegalEntityAxis", "abc:OperatingSubsidiaryMember")
            + Fact("s", Current, "100") + Fact("s", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.WrongEntityScope, reading.Refusal);
        Assert.Null(reading.Value);
    }

    /// <summary>A typed dimension is a dimension too.</summary>
    [Fact]
    public void A_typed_dimension_refuses()
    {
        var typed = "<xbrli:context id=\"t\"><xbrli:entity><xbrli:identifier>1</xbrli:identifier><xbrli:segment>"
            + "<xbrldi:typedMember dimension=\"abc:TrancheAxis\"><abc:id>7</abc:id></xbrldi:typedMember>"
            + "</xbrli:segment></xbrli:entity><xbrli:period><xbrli:instant>2024-12-31</xbrli:instant></xbrli:period></xbrli:context>";

        var reading = TotalDebtExtractorV2.Read(Doc(typed + Fact("t", Current, "100") + Fact("t", Noncurrent, "900")));

        Assert.Null(reading.Value);
        Assert.Equal(TotalDebtRefusal.WrongEntityScope, reading.Refusal);
    }

    /// <summary>
    /// H: finance leases are neither silently included nor silently excluded - V2 follows V1's
    /// LongTermDebt, which SEC defines as excluding them, and says so in its definition.
    /// </summary>
    [Fact]
    public void Injection_H_finance_lease_treatment_is_declared_and_enforced()
    {
        Assert.Contains("calculated-finance-leases=excluded-as-in-v1-LongTermDebt", TotalDebtDefinition.V2Lines);

        var withLease = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31")
            + Fact("c1", Current, "100") + Fact("c1", Noncurrent, "900")
            + Fact("c1", "us-gaap:FinanceLeaseLiability", "49")));

        Assert.Equal(1_000m, withLease.Value!.Amount);

        // A lease-inclusive noncurrent line cannot stand in for the noncurrent component.
        var leaseInclusive = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31")
            + Fact("c1", Current, "22") + Fact("c1", "us-gaap:LongTermDebtAndCapitalLeaseObligations", "665")));

        Assert.Equal(TotalDebtRefusal.ComponentSetIncomplete, leaseInclusive.Refusal);
    }

    /// <summary>I: a calculated figure is knowable only from its filing's acceptance, never earlier.</summary>
    [Fact]
    public void Injection_I_a_later_filing_is_not_visible_at_an_earlier_cutoff()
    {
        var accepted = new DateTime(2025, 2, 21, 16, 0, 0, DateTimeKind.Utc);
        var point = new KnowableDebtPoint(new DateOnly(2024, 12, 30), accepted, 918_154_000m, "USD", "RawCalculated", "a");

        Assert.Equal(DebtSelectionStatus.NotYetKnowable,
            LatestKnowableDebt.Select([point], new DateTime(2025, 1, 31, 0, 0, 0, DateTimeKind.Utc)).Status);
        Assert.Equal(DebtSelectionStatus.Selected,
            LatestKnowableDebt.Select([point], new DateTime(2025, 2, 28, 0, 0, 0, DateTimeKind.Utc)).Status);
    }

    /// <summary>A negative component is refused and never made positive.</summary>
    [Fact]
    public void A_negative_component_is_refused()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Context("c1", "2024-12-31") + Fact("c1", Current, "100", sign: "-") + Fact("c1", Noncurrent, "900")));

        Assert.Null(reading.Value);
        Assert.Equal(TotalDebtRefusal.ComponentSetIncomplete, reading.Refusal);
    }

    /// <summary>Components in two currencies are never summed and never converted.</summary>
    [Fact]
    public void Components_in_two_currencies_refuse()
    {
        var reading = TotalDebtExtractorV2.Read(Doc(
            Units("eur", "EUR") + Context("c1", "2024-12-31")
            + Fact("c1", Current, "100", unit: "eur") + Fact("c1", Noncurrent, "900")));

        Assert.Equal(TotalDebtRefusal.CurrencyMismatch, reading.Refusal);
    }

    /// <summary>The reading does not depend on the order facts and contexts appear in.</summary>
    [Fact]
    public void The_reading_is_order_invariant()
    {
        var parts = new[]
        {
            Context("p", "2023-12-31"), Context("c", "2024-12-31"),
            Fact("p", Current, "10"), Fact("p", Noncurrent, "90"),
            Fact("c", Current, "20"), Fact("c", Noncurrent, "80"),
        };

        var forward = TotalDebtExtractorV2.Read(Doc(string.Concat(parts)));
        var backward = TotalDebtExtractorV2.Read(Doc(string.Concat(parts.Reverse())));

        Assert.Equal(forward.Value, backward.Value);
        Assert.Equal(forward.Components, backward.Components);
    }

    /// <summary>The zero values are unusable, and an empty document refuses.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(TotalDebtProvenance.None, default);
        Assert.Equal(TotalDebtRefusal.None, default);
        Assert.Equal(TotalDebtRefusal.NoCanonicalDebtConcept, TotalDebtExtractorV2.Read(null).Refusal);
        Assert.Equal(TotalDebtRefusal.NoCanonicalDebtConcept, TotalDebtExtractorV2.Read("  ").Refusal);

        // DirectEquivalentAlias exists as a category and is carried by nothing in V2.
        Assert.True(Enum.IsDefined(TotalDebtProvenance.DirectEquivalentAlias));
    }

    /// <summary>
    /// N-Q: this stage's code has no path to the network, the database, NPI or Gate 6.
    /// </summary>
    [Fact]
    public void The_v2_code_has_no_acquisition_or_write_path()
    {
        foreach (var type in new[] { typeof(TotalDebtExtractorV2), typeof(TotalDebtDefinition) })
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

    // ---- fixtures -------------------------------------------------------------------------------

    private static string ComponentsOnly(string current, string noncurrent, string scale = "0") =>
        Doc(Context("c1", "2024-12-30") + Fact("c1", Current, current, scale) + Fact("c1", Noncurrent, noncurrent, scale));

    private static string Doc(string body) =>
        "<html xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\" xmlns:dei=\"http://xbrl.sec.gov/dei/2024\" "
        + "xmlns:abc=\"http://www.abc-issuer.com/20241231\"><body>" + Units() + body + "</body></html>";

    private static string Units(string id = "usd", string code = "USD") =>
        $"<xbrli:unit id=\"{id}\"><xbrli:measure>iso4217:{code}</xbrli:measure></xbrli:unit>";

    private static string Context(string id, string instant, string? dimension = null, string? member = null)
    {
        var segment = dimension is null
            ? string.Empty
            : $"<xbrli:segment><xbrldi:explicitMember dimension=\"{dimension}\">{member}</xbrldi:explicitMember></xbrli:segment>";

        return $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier>0001116942</xbrli:identifier>{segment}"
            + $"</xbrli:entity><xbrli:period><xbrli:instant>{instant}</xbrli:instant></xbrli:period></xbrli:context>";
    }

    private static string Fact(
        string contextRef, string concept, string value,
        string scale = "0", string? sign = null, string unit = "usd", string format = "ixt:num-dot-decimal")
    {
        var signAttr = sign is null ? string.Empty : $" sign=\"{sign}\"";

        return $"<ix:nonFraction unitRef=\"{unit}\" contextRef=\"{contextRef}\" decimals=\"-3\" "
            + $"name=\"{concept}\" format=\"{format}\" scale=\"{scale}\"{signAttr}>{value}</ix:nonFraction>";
    }
}
