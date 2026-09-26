using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-DATA-1B-S: stable security identifiers, the non-circular provider lookup they enable, and
/// the measurement showing the held SEC corpus does not contain them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The finding this stage exists to record is negative.</strong> Of 114 research members,
/// two have a filing that mentions a CUSIP and neither yields a usable one. The machinery below is
/// still built and tested, because the measurement is only trustworthy if the thing that would
/// have consumed the evidence actually works.
/// </para>
/// </remarks>
public sealed class SharData1bStableIdentifierTests
{
    /// <summary>A real, checksum-valid CUSIP and its ISIN, from the acquired provider corpus.</summary>
    private const string PowellCusip = "739128106";

    private const string PowellIsin = "US7391281067";

    private readonly ITestOutputHelper _output;

    public SharData1bStableIdentifierTests(ITestOutputHelper output) => _output = output;

    // ---- validation ---------------------------------------------------------------------------

    /// <summary>Valid identifiers validate, and separators are presentation only.</summary>
    [Theory]
    [InlineData("739128106")]
    [InlineData("739128-10-6")]
    [InlineData("739128 10 6")]
    [InlineData("47733C207")]
    public void A_checksum_valid_cusip_is_accepted(string candidate)
    {
        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, candidate, out var identifier));

        Assert.NotNull(identifier);
        Assert.DoesNotContain('-', identifier!.Value);
        Assert.Equal(9, identifier.Value.Length);
    }

    /// <summary>B: a bad check digit, a short value or a masked value is refused, never repaired.</summary>
    [Theory]
    [InlineData("739128105")]
    [InlineData("73912810")]
    [InlineData("7391281067")]
    [InlineData("739128XXX")]
    [InlineData("")]
    [InlineData(null)]
    public void A_malformed_cusip_is_refused(string? candidate)
    {
        Assert.False(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, candidate, out var identifier));

        Assert.Null(identifier);
    }

    [Theory]
    [InlineData("US7391281067", true)]
    [InlineData("US0200027706", true)]
    [InlineData("US7391281066", false)]
    [InlineData("US739128106", false)]
    [InlineData("7391281067US", false)]
    [InlineData("U57391281067", false)]
    public void Isin_validation_is_arithmetic_not_shape(string candidate, bool expected)
    {
        Assert.Equal(expected, StableSecurityIdentifier.IsValidIsin(candidate));
    }

    /// <summary>The US CUSIP-to-ISIN bridge, computed and verified in both directions.</summary>
    [Fact]
    public void A_us_cusip_derives_its_isin_and_back_again()
    {
        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, PowellCusip, out var cusip));

        var isin = cusip!.ToUnitedStatesIsin();

        Assert.NotNull(isin);
        Assert.Equal(PowellIsin, isin!.Value);
        Assert.True(StableSecurityIdentifier.IsValidIsin(isin.Value));

        var back = isin.ToCusip();

        Assert.NotNull(back);
        Assert.Equal(PowellCusip, back!.Value);

        // An ISIN is not a CUSIP and does not derive one from itself.
        Assert.Null(isin.ToUnitedStatesIsin());
        Assert.Null(cusip.ToCusip());
    }

    /// <summary>A non-US ISIN yields no CUSIP.</summary>
    [Fact]
    public void A_non_us_isin_yields_no_cusip()
    {
        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Isin, "CA38071H1064", out var canadian));

        Assert.Null(canadian!.ToCusip());
    }

    // ---- the non-circular lookup ----------------------------------------------------------------

    /// <summary>D and E: the lookup finds a row by identifier, and the ticker plays no part.</summary>
    /// <remarks>
    /// The second half is the load-bearing one. The row's <c>Code</c> is changed to something
    /// unrelated and the same identifier still finds it, which is what "the code is an output"
    /// means operationally.
    /// </remarks>
    [Fact]
    public void A_stable_identifier_finds_a_row_without_the_ticker_taking_part()
    {
        var index = ProviderInstrumentIndex.Build(new[]
        {
            Row("POWL", PowellIsin, "Common Stock"),
            Row("OTHER", "US0200027706", "Common Stock"),
        });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, PowellCusip, out var cusip));

        Assert.Equal(StableIdentifierMatchOutcome.SingleRow, index.Find(cusip!, out var rows));
        Assert.Equal("POWL", rows.Single().Code);

        // E: rename the row. The identifier still finds it, so the code was never the key.
        var renamed = ProviderInstrumentIndex.Build(new[]
        {
            Row("ZZZZ-NOT-THE-TICKER", PowellIsin, "Common Stock"),
            Row("OTHER", "US0200027706", "Common Stock"),
        });

        Assert.Equal(StableIdentifierMatchOutcome.SingleRow, renamed.Find(cusip!, out var renamedRows));
        Assert.Equal("ZZZZ-NOT-THE-TICKER", renamedRows.Single().Code);
    }

    /// <summary>An identifier no row carries finds nothing, and says so.</summary>
    [Fact]
    public void An_identifier_no_row_carries_finds_nothing()
    {
        var index = ProviderInstrumentIndex.Build(new[] { Row("POWL", PowellIsin, "Common Stock") });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Isin, "US0200027706", out var absent));

        Assert.Equal(StableIdentifierMatchOutcome.NoRow, index.Find(absent!, out var rows));
        Assert.Empty(rows);
    }

    /// <summary>G: one identifier on several rows never resolves to the first one.</summary>
    /// <remarks>
    /// Taken from the real corpus, where a warrant and its common share an identifier. Returning
    /// either would be a silent instrument substitution.
    /// </remarks>
    [Fact]
    public void One_identifier_on_several_rows_is_reported_not_resolved()
    {
        var index = ProviderInstrumentIndex.Build(new[]
        {
            Row("GROY", "CA38071H1064", "Common Stock"),
            Row("GROY-WT", "CA38071H1064", "Common Stock"),
        });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Isin, "CA38071H1064", out var shared));

        Assert.Equal(StableIdentifierMatchOutcome.MultipleRows, index.Find(shared!, out var rows));
        Assert.Equal(2, rows.Count);
    }

    /// <summary>H: the caller can see the instrument type, which is how an ETF is refused.</summary>
    [Fact]
    public void A_matched_row_carries_its_type_so_a_fund_can_be_refused()
    {
        var index = ProviderInstrumentIndex.Build(new[] { Row("XYZ", PowellIsin, "ETF") });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, PowellCusip, out var cusip));

        Assert.Equal(StableIdentifierMatchOutcome.SingleRow, index.Find(cusip!, out var rows));
        Assert.Equal("ETF", rows.Single().Type);
        Assert.NotEqual("Common Stock", rows.Single().Type);
    }

    /// <summary>K: the index does not depend on the order rows arrive in.</summary>
    [Fact]
    public void The_index_is_order_invariant()
    {
        var rows = new[]
        {
            Row("AAA", PowellIsin, "Common Stock"),
            Row("BBB", "US0200027706", "Common Stock"),
            Row("CCC", "CA38071H1064", "Common Stock"),
        };

        var forward = ProviderInstrumentIndex.Build(rows);
        var reversed = ProviderInstrumentIndex.Build(rows.Reverse().ToArray());

        Assert.Equal(forward.Digest(), reversed.Digest());
        Assert.Equal(forward.UniqueIsins, reversed.UniqueIsins);
    }

    /// <summary>Rows with no ISIN, or a malformed one, simply do not enter the index.</summary>
    [Fact]
    public void Rows_without_a_valid_identifier_are_not_indexed()
    {
        var index = ProviderInstrumentIndex.Build(new[]
        {
            Row("GOOD", PowellIsin, "Common Stock"),
            Row("NOISIN", null, "Common Stock"),
            Row("BADISIN", "US7391281066", "Common Stock"),
        });

        Assert.Equal(3, index.Rows);
        Assert.Equal(1, index.RowsWithValidIsin);
        Assert.Equal(1, index.UniqueIsins);
        Assert.Equal(0, index.DuplicateIsins);
    }

    // ---- active and delisted corpora ---------------------------------------------------------

    /// <summary>
    /// F: the same identifier in both corpora is reported, never silently resolved to one.
    /// </summary>
    /// <remarks>
    /// A relisting, a provider duplicate and a security transition all look like this, and choosing
    /// the active row by default would quietly pick one reading of three.
    /// </remarks>
    [Fact]
    public void An_identifier_in_both_corpora_is_reported_not_resolved()
    {
        var index = ProviderInstrumentIndex.Build(new[]
        {
            Row("POWL", PowellIsin, "Common Stock"),
            Row("POWL-OLD", PowellIsin, "Common Stock") with { Source = ProviderCorpusSource.Delisted },
        });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, PowellCusip, out var cusip));

        Assert.Equal(StableIdentifierMatchOutcome.MultipleRows, index.Find(cusip!, out var rows));
        Assert.Equal(2, rows.Count);

        // Both sources survive the lookup, so a caller can tell them apart.
        Assert.Contains(rows, r => r.Source == ProviderCorpusSource.Active);
        Assert.Contains(rows, r => r.Source == ProviderCorpusSource.Delisted);
    }

    /// <summary>A delisted row is findable by identifier exactly as an active one is.</summary>
    [Fact]
    public void A_delisted_row_binds_on_the_same_terms()
    {
        var index = ProviderInstrumentIndex.Build(new[]
        {
            Row("GONE", PowellIsin, "Common Stock") with { Source = ProviderCorpusSource.Delisted },
        });

        Assert.True(StableSecurityIdentifier.TryCreate(
            StableIdentifierScheme.Cusip, PowellCusip, out var cusip));

        Assert.Equal(StableIdentifierMatchOutcome.SingleRow, index.Find(cusip!, out var rows));
        Assert.Equal(ProviderCorpusSource.Delisted, rows.Single().Source);
    }

    /// <summary>The corpus a row came from defaults to active and is never inferred.</summary>
    [Fact]
    public void The_default_corpus_source_is_active()
    {
        Assert.Equal(ProviderCorpusSource.Active, default);
        Assert.Equal(ProviderCorpusSource.Active, Row("X", PowellIsin, "Common Stock").Source);
    }

    // ---- evidence scope -------------------------------------------------------------------------

    /// <summary>A and C: a refused occurrence never carries a value through.</summary>
    [Theory]
    [InlineData(StableIdentifierEvidenceStatus.WrongInstrumentType)]
    [InlineData(StableIdentifierEvidenceStatus.IssuerScopeOnly)]
    [InlineData(StableIdentifierEvidenceStatus.ClassAmbiguous)]
    [InlineData(StableIdentifierEvidenceStatus.ValueNotStated)]
    [InlineData(StableIdentifierEvidenceStatus.MalformedIdentifier)]
    [InlineData(StableIdentifierEvidenceStatus.InsufficientContext)]
    public void Refused_evidence_cannot_carry_an_identifier(StableIdentifierEvidenceStatus status)
    {
        StableSecurityIdentifier.TryCreate(StableIdentifierScheme.Cusip, PowellCusip, out var cusip);

        Assert.Equal(
            "StableIdentifier.RefusedEvidenceCarriesValue",
            Assert.Throws<DomainRuleViolationException>(() => SecurityStableIdentifierEvidence.Create(
                "0000000001", cusip, status, "Series A Preferred Stock",
                new string('a', 64), "refused")).Rule);

        // And the refusing form is constructible, with no value.
        var refused = SecurityStableIdentifierEvidence.Create(
            "0000000001", null, status, "Series A Preferred Stock", new string('a', 64), "refused");

        Assert.False(refused.IsUsable);
        Assert.Null(refused.Identifier);
    }

    /// <summary>Validated evidence must actually carry the value it claims.</summary>
    [Fact]
    public void Validated_evidence_must_carry_its_identifier()
    {
        Assert.Equal(
            "StableIdentifier.ValidatedWithoutValue",
            Assert.Throws<DomainRuleViolationException>(() => SecurityStableIdentifierEvidence.Create(
                "0000000001", null, StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier,
                "common stock", new string('a', 64), "validated")).Rule);
    }

    /// <summary>The default status refuses.</summary>
    [Fact]
    public void The_default_evidence_status_is_insufficient_context()
    {
        Assert.Equal(StableIdentifierEvidenceStatus.InsufficientContext, default);
        Assert.Equal(StableIdentifierScheme.Unstated, default);
        Assert.Equal(StableIdentifierMatchOutcome.NotAttempted, default);

        Assert.False(StableSecurityIdentifier.TryCreate(default, PowellCusip, out _));
    }

    // ---- the sealed measurement -------------------------------------------------------------------

    /// <summary>
    /// The corpus measurement, as recorded, and the reason the approach does not scale here.
    /// </summary>
    [Fact]
    public void The_sealed_measurement_records_a_negative_result()
    {
        var root = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "sec-security-stable-identifiers.json"))).RootElement;

        var sec = root.GetProperty("SecCorpusMeasurement");

        Assert.Equal(6231, sec.GetProperty("DurableObjectsScanned").GetInt32());
        Assert.Equal(102, sec.GetProperty("ObjectsContainingCusipToken").GetInt32());
        Assert.Equal(5, sec.GetProperty("ObjectsContainingIsinFormattedValue").GetInt32());
        Assert.Equal(2, sec.GetProperty("ResearchMembersWithAnyCusipBearingDocument").GetInt32());
        Assert.Equal(0, sec.GetProperty("ResearchMembersWithUsableEquityCusip").GetInt32());
        Assert.Equal(0, sec.GetProperty("ResearchMembersWithUsableEquityIsin").GetInt32());

        var provider = root.GetProperty("ProviderIsinCorpus");

        Assert.Equal(51077, provider.GetProperty("Rows").GetInt32());
        Assert.Equal(35978, provider.GetProperty("RowsWithIsin").GetInt32());
        Assert.Equal(35933, provider.GetProperty("UniqueIsins").GetInt32());
        Assert.Equal(32, provider.GetProperty("DuplicateIsins").GetInt32());
        Assert.Equal(0, provider.GetProperty("MalformedIsins").GetInt32());

        // Identity did not move, and the declaration says so.
        var identity = root.GetProperty("IdentityUnchanged");

        Assert.Equal(17, identity.GetProperty("IdentityReadyMembersAfter").GetInt32());
        Assert.Equal(821, identity.GetProperty("IdentityReadyPairsAfter").GetInt32());
        Assert.True(identity.GetProperty("DefinitionDigestUnchanged").GetBoolean());
        Assert.Equal(0, root.GetProperty("NetworkDispatches").GetInt32());
        Assert.False(root.GetProperty("CandidateTickerUsedForLookup").GetBoolean());
        Assert.False(root.GetProperty("NameMatchUsed").GetBoolean());

        _output.WriteLine("SEC corpus: 6,231 objects, 102 mention CUSIP, 5 carry an ISIN-formatted value.");
        _output.WriteLine("Of the 114 research members, 2 have a CUSIP-bearing document and 0 yield a usable one.");
    }

    /// <summary>
    /// The two near-misses, modelled exactly as the filings support.
    /// </summary>
    /// <remarks>
    /// Both are correct refusals and neither is an extraction defect. Recording them as evidence
    /// objects rather than as prose is what stops a later stage from re-mining the same two
    /// filings and reaching a different conclusion.
    /// </remarks>
    [Fact]
    public void The_two_near_misses_refuse_for_scope_not_for_format()
    {
        var preferred = SecurityStableIdentifierEvidence.Create(
            "0001650696", null, StableIdentifierEvidenceStatus.WrongInstrumentType,
            "Series A Preferred Stock", new string('b', 64),
            "The filing names a CUSIP in the context of Series A Preferred Stock and book-entry "
            + "settlement. It is not the common equity the price series represents.");

        var unstated = SecurityStableIdentifierEvidence.Create(
            "0001043000", null, StableIdentifierEvidenceStatus.ValueNotStated,
            "common stock", new string('c', 64),
            "The filing states that the CUSIP for the common stock remained unchanged across the "
            + "symbol change from CSU to SNDA, and never states the value.");

        Assert.False(preferred.IsUsable);
        Assert.False(unstated.IsUsable);
        Assert.NotEqual(preferred.Status, unstated.Status);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static ProviderInstrumentRow Row(string code, string? isin, string type) =>
        new(code, code + " Inc", "NASDAQ", "USD", type, isin);
}
