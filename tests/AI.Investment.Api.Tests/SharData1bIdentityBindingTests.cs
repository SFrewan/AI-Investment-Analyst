using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-DATA-1B-I: the Company-to-price-series identity binding, and the far larger set of members
/// it honestly refuses to bind.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The binding object is the join authority. A ticker never is.</strong> Every test here
/// exists to keep that true: a refusal cannot carry a series, a bound decision cannot exist without
/// evidence, and retrospective identity cannot be used at a point-in-time cutoff.
/// </para>
/// <para>
/// Nothing in this file acquires anything. Everything is read from the tracked declaration, which
/// was produced from evidence the repository already held.
/// </para>
/// </remarks>
public sealed class SharData1bIdentityBindingTests
{
    private const string DefinitionDigest = "2ac907d8603e26f3d358959e2222a100078004471cb29963be1b5ece6536c66f";

    private const string ResultDigest = "1b28975bfc751e3390bbf359f664b0f347dfdafd65e94839cf5bb2852898b6db";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] OneEvidence = { "security_identifiers:VendorSymbol:eodhd-eod:X.US" };

    private readonly ITestOutputHelper _output;

    public SharData1bIdentityBindingTests(ITestOutputHelper output) => _output = output;

    // ---- the sealed binding set ---------------------------------------------------------------

    /// <summary>The declaration parses, covers the population, and digests to what it claims.</summary>
    [Fact]
    public void The_binding_set_is_sealed_and_covers_the_research_population()
    {
        var set = BindingSet();
        var root = Declaration();

        Assert.Equal(114, set.Bindings.Count);
        Assert.Equal(114, root.GetProperty("ResearchPopulationMembers").GetInt32());
        Assert.Equal(4580, root.GetProperty("ResearchPointInTimePairs").GetInt32());
        Assert.Equal(139, root.GetProperty("LookAheadPairsExcluded").GetInt32());

        _output.WriteLine(FormattableString.Invariant(
            $"ResearchPriceIdentityBindingDefinitionDigest  {ResearchPriceIdentityBindingSet.DefinitionDigest()}"));
        _output.WriteLine(FormattableString.Invariant(
            $"ResearchPriceIdentityBindingResultDigest      {set.ResultDigest()}"));
        _output.WriteLine("");

        Assert.Equal(DefinitionDigest, ResearchPriceIdentityBindingSet.DefinitionDigest());
        Assert.Equal(ResultDigest, set.ResultDigest());
        Assert.Equal(
            DefinitionDigest,
            root.GetProperty("ResearchPriceIdentityBindingDefinitionDigest").GetString());
        Assert.Equal(ResultDigest, root.GetProperty("ResearchPriceIdentityBindingResultDigest").GetString());

        foreach (var (status, count) in set.Census())
        {
            _output.WriteLine(FormattableString.Invariant($"  {status,-28} {count,3}"));
        }
    }

    /// <summary>
    /// The population partitions exactly, and 17 of 114 is the honest answer.
    /// </summary>
    [Fact]
    public void The_population_partitions_into_seventeen_bound_and_ninety_seven_refused()
    {
        var set = BindingSet();

        var census = set.Census().ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Equal(17, census[ResearchPriceIdentityStatus.Bound]);
        Assert.Equal(87, census[ResearchPriceIdentityStatus.VendorMappingUnproven]);
        Assert.Equal(3, census[ResearchPriceIdentityStatus.MissingPriceSeries]);
        Assert.Equal(7, census[ResearchPriceIdentityStatus.MissingIssuerIdentifier]);
        Assert.Equal(114, census.Values.Sum());

        Assert.Equal(17, set.Bound.Count);

        // Every bound member names a security and a series; every refusal names neither.
        Assert.All(set.Bound, binding =>
        {
            Assert.NotNull(binding.SecurityReference);
            Assert.NotNull(binding.VendorSymbol);
            Assert.NotEmpty(binding.Evidence);
        });

        Assert.All(set.Bindings.Where(b => !b.IsBound), binding => Assert.Null(binding.VendorSymbol));

        // Every decision, bound or not, states a reason.
        Assert.All(set.Bindings, binding => Assert.False(string.IsNullOrWhiteSpace(binding.Reason)));
    }

    /// <summary>No CIK appears twice, and no series is claimed by two issuers.</summary>
    [Fact]
    public void No_member_and_no_series_is_claimed_twice()
    {
        var set = BindingSet();

        Assert.Equal(
            set.Bindings.Count,
            set.Bindings.Select(b => b.CompanyReference).Distinct(StringComparer.Ordinal).Count());

        var symbols = set.Bound.Select(b => b.VendorSymbol!).ToList();

        Assert.Equal(symbols.Count, symbols.Distinct(StringComparer.Ordinal).Count());
    }

    // ---- §31 failure injections ----------------------------------------------------------------

    /// <summary>A and B: ticker equality, or a name match, is never enough to bind.</summary>
    /// <remarks>
    /// Expressed structurally: a bound decision without a security or without a series is refused
    /// at construction, so "the tickers are equal" cannot produce one - there is nothing to supply
    /// for the fields a binding requires.
    /// </remarks>
    [Fact]
    public void Ticker_equality_or_a_name_match_cannot_produce_a_binding()
    {
        Assert.Equal(
            "ResearchPriceIdentity.BoundWithoutSecurity",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBinding.Create(
                "0000000001", securityReference: null, vendorSymbol: "ACME.US",
                issuerStatedTicker: "ACME", exchange: null, classTitle: null,
                validFrom: null, validTo: null,
                ResearchPriceIdentityStatus.Bound,
                ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable,
                OneEvidence, "the tickers match")).Rule);

        Assert.Equal(
            "ResearchPriceIdentity.BoundWithoutVendorSeries",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBinding.Create(
                "0000000001", "sec-1", vendorSymbol: null, issuerStatedTicker: "ACME",
                exchange: null, classTitle: null, validFrom: null, validTo: null,
                ResearchPriceIdentityStatus.Bound,
                ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable,
                OneEvidence, "the names match")).Rule);

        Assert.Equal(
            "ResearchPriceIdentity.BoundWithoutEvidence",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBinding.Create(
                "0000000001", "sec-1", "ACME.US", "ACME", null, null, null, null,
                ResearchPriceIdentityStatus.Bound,
                ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable,
                Array.Empty<string>(), "no evidence cited")).Rule);
    }

    /// <summary>A refusal can never smuggle a series through.</summary>
    [Theory]
    [InlineData(ResearchPriceIdentityStatus.VendorMappingUnproven)]
    [InlineData(ResearchPriceIdentityStatus.MissingPriceSeries)]
    [InlineData(ResearchPriceIdentityStatus.MissingIssuerIdentifier)]
    [InlineData(ResearchPriceIdentityStatus.ConflictingEvidence)]
    [InlineData(ResearchPriceIdentityStatus.CandidateUnbound)]
    public void A_refused_binding_cannot_carry_a_vendor_series(ResearchPriceIdentityStatus status)
    {
        Assert.Equal(
            "ResearchPriceIdentity.UnboundNamesVendorSeries",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBinding.Create(
                "0000000001", null, "ACME.US", "ACME", null, null, null, null,
                status, ResearchIdentityTemporalClass.HistoricalValidityUnproven,
                OneEvidence, "refused")).Rule);
    }

    /// <summary>C and D: the same ticker at different times belongs to different securities.</summary>
    /// <remarks>
    /// The binding is security-and-interval specific, so two issuers that used one symbol in
    /// different periods produce two distinct bindings with distinct digests. Nothing is keyed by
    /// the symbol, so there is no collision to resolve.
    /// </remarks>
    [Fact]
    public void A_recycled_ticker_produces_two_distinct_bindings()
    {
        var earlier = Bound("0000000001", "sec-A", "RCYC.US", new DateOnly(2021, 9, 1), new DateOnly(2023, 1, 31));
        var later = Bound("0000000002", "sec-B", "RCYC.US", new DateOnly(2023, 2, 1), new DateOnly(2026, 8, 31));

        Assert.NotEqual(earlier.Digest(), later.Digest());
        Assert.NotEqual(earlier.CompanyReference, later.CompanyReference);

        Assert.True(earlier.UsableAt(new DateOnly(2022, 6, 30)));
        Assert.False(later.UsableAt(new DateOnly(2022, 6, 30)));

        Assert.False(earlier.UsableAt(new DateOnly(2024, 6, 30)));
        Assert.True(later.UsableAt(new DateOnly(2024, 6, 30)));
    }

    /// <summary>K: identity known only in hindsight is refused at a point-in-time cutoff.</summary>
    [Fact]
    public void Retrospective_identity_is_not_usable_at_a_cutoff()
    {
        var retrospective = ResearchPriceIdentityBinding.Create(
            "0000000001", "sec-A", "ACME.US", "ACME", null, null,
            new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31),
            ResearchPriceIdentityStatus.Bound,
            ResearchIdentityTemporalClass.HistoricallyValidRetrospectiveOnly,
            OneEvidence, "established by a 2026 filing");

        Assert.True(retrospective.IsBound);
        Assert.False(retrospective.UsableAt(new DateOnly(2022, 6, 30)));

        var unproven = ResearchPriceIdentityBinding.Create(
            "0000000001", "sec-A", "ACME.US", "ACME", null, null, null, null,
            ResearchPriceIdentityStatus.Bound,
            ResearchIdentityTemporalClass.HistoricalValidityUnproven,
            OneEvidence, "no temporal evidence");

        Assert.False(unproven.UsableAt(new DateOnly(2022, 6, 30)));
    }

    /// <summary>A temporally limited binding must state the interval limiting it.</summary>
    [Fact]
    public void A_temporally_limited_binding_states_its_interval()
    {
        Assert.Equal(
            "ResearchPriceIdentity.TemporalLimitWithoutInterval",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBinding.Create(
                "0000000001", "sec-A", "ACME.US", "ACME", null, null, null, null,
                ResearchPriceIdentityStatus.BoundWithTemporalLimit,
                ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable,
                OneEvidence, "limited but unstated")).Rule);

        Assert.Throws<DomainValidationException>(() => Bound(
            "0000000001", "sec-A", "ACME.US", new DateOnly(2024, 1, 1), new DateOnly(2023, 1, 1)));
    }

    /// <summary>The default status refuses, and the default temporal class is unproven.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(ResearchPriceIdentityStatus.CandidateUnbound, default);
        Assert.Equal(ResearchIdentityTemporalClass.HistoricalValidityUnproven, default);

        var unbound = ResearchPriceIdentityBinding.Refuse(
            "0000000001", default, "nobody evaluated this member");

        Assert.False(unbound.IsBound);
        Assert.False(unbound.UsableAt(new DateOnly(2023, 1, 31)));
    }

    /// <summary>G and H: one company with two classes is two securities, never one binding.</summary>
    [Fact]
    public void Two_classes_are_two_securities_and_are_not_collapsed()
    {
        var classA = Bound("0000000001", "sec-A", "ACMEA.US", new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31));
        var classB = Bound("0000000001", "sec-B", "ACMEB.US", new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31));

        var set = ResearchPriceIdentityBindingSet.Create(new[] { classA, classB });

        Assert.Equal(2, set.Bound.Count);
        Assert.NotEqual(classA.Digest(), classB.Digest());
        Assert.Equal(2, set.Bound.Select(b => b.SecurityReference).Distinct(StringComparer.Ordinal).Count());

        // Two bound decisions for one CIK on the same series is a duplicate and is refused.
        Assert.Equal(
            "ResearchPriceIdentity.DuplicateBinding",
            Assert.Throws<DomainRuleViolationException>(() => ResearchPriceIdentityBindingSet.Create(
                new[] { classA, Bound("0000000001", "sec-A", "ACMEA.US", new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31)) })).Rule);
    }

    /// <summary>The definition digest changes only when the rules change meaning.</summary>
    [Fact]
    public void The_definition_digest_is_stable_and_states_the_rules()
    {
        Assert.Equal(
            ResearchPriceIdentityBindingSet.DefinitionDigest(),
            ResearchPriceIdentityBindingSet.DefinitionDigest());

        Assert.Equal("research-price-identity@1", ResearchPriceIdentityBinding.BindingMethod);
    }

    /// <summary>Reordering the input does not change the set.</summary>
    [Fact]
    public void The_binding_set_is_order_invariant()
    {
        var forward = BindingSet();
        var reversed = ResearchPriceIdentityBindingSet.Create(
            BindingSet().Bindings.Reverse().ToList());

        Assert.Equal(forward.ResultDigest(), reversed.ResultDigest());
        Assert.Equal(
            forward.Bindings.Select(b => b.CompanyReference),
            reversed.Bindings.Select(b => b.CompanyReference));
    }

    /// <summary>The declaration asserts, in its own text, what this stage did not do.</summary>
    [Fact]
    public void The_declaration_asserts_no_network_no_fuzzy_and_no_production_write()
    {
        var root = Declaration();

        Assert.Contains("ActualNetworkDispatches = 0",
            root.GetProperty("NoNetworkAssertion").GetString()!, StringComparison.Ordinal);
        Assert.Contains("never the join key",
            root.GetProperty("NoFuzzyAssertion").GetString()!, StringComparison.Ordinal);
        Assert.Contains("No row was written",
            root.GetProperty("NoProductionWriteAssertion").GetString()!, StringComparison.Ordinal);
    }

    // ---- §26 pair-level readiness --------------------------------------------------------------

    /// <summary>
    /// How many of the 4,580 point-in-time pairs now have a usable identity.
    /// </summary>
    /// <remarks>
    /// This is the number that caps any resumed market-cap work. It is computed with the same
    /// membership spans and monthly cutoffs the sealed population used, so it is a subset of the
    /// same 4,580 rather than a differently-derived figure.
    /// </remarks>
    [Fact]
    public async Task Pair_level_identity_readiness_is_measured_over_the_sealed_population()
    {
        var set = BindingSet();
        var bound = set.Bound.ToDictionary(b => b.CompanyReference, b => b, StringComparer.Ordinal);
        var population = ResearchPopulation();
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);
        var cutoffs = MonthlyCutoffs();

        var spans = new Dictionary<string, (DateTime From, DateTime To)>(StringComparer.Ordinal);

        foreach (var member in members)
        {
            spans[member.Cik] = (
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        }

        var knowable = OperationalKnowableInstants();

        var memberLevel = 0;
        var pointInTime = 0;
        var ready = 0;
        var missing = 0;

        foreach (var cik in population)
        {
            if (!spans.TryGetValue(cik, out var span))
            {
                continue;
            }

            foreach (var cutoff in cutoffs.Where(c => c >= span.From && c <= span.To))
            {
                memberLevel++;

                // The authoritative frame: the pair must be point-in-time business-ready, which is
                // what makes it one of the 4,580 rather than one of the 4,719.
                var pitReady = knowable.TryGetValue(cik, out var instants)
                    && instants.Any(instant => instant <= cutoff);

                if (!pitReady)
                {
                    continue;
                }

                pointInTime++;

                if (bound.TryGetValue(cik, out var binding)
                    && binding.UsableAt(DateOnly.FromDateTime(cutoff)))
                {
                    ready++;
                }
                else
                {
                    missing++;
                }
            }
        }

        Assert.Equal(pointInTime, ready + missing);
        Assert.Equal(4719, memberLevel);
        Assert.Equal(4580, pointInTime);
        Assert.True(ready > 0);
        Assert.True(ready < pointInTime, "identity is not complete, and the test must not pretend it is");

        _output.WriteLine(FormattableString.Invariant($"member-level frame               {memberLevel}"));
        _output.WriteLine(FormattableString.Invariant($"point-in-time frame (authoritative) {pointInTime}"));
        _output.WriteLine(FormattableString.Invariant($"  IdentityReadyPairs             {ready}"));
        _output.WriteLine(FormattableString.Invariant($"  IdentityMissingPairs           {missing}"));
        _output.WriteLine(FormattableString.Invariant(
            $"  bound members                  {bound.Count} of {population.Count}"));
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static ResearchPriceIdentityBinding Bound(
        string cik, string security, string symbol, DateOnly from, DateOnly to)
        => ResearchPriceIdentityBinding.Create(
            cik, security, symbol, symbol.Replace(".US", string.Empty, StringComparison.Ordinal),
            exchange: null, classTitle: null, from, to,
            ResearchPriceIdentityStatus.Bound,
            ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable,
            OneEvidence, "a vendor identifier assertion attaches this series to this security");

    private static JsonElement Declaration() => JsonDocument
        .Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shariah-research-price-identity-bindings.json")))
        .RootElement.Clone();

    private static ResearchPriceIdentityBindingSet BindingSet()
    {
        var bindings = Declaration().GetProperty("Bindings").EnumerateArray()
            .Select(row => ResearchPriceIdentityBinding.Create(
                row.GetProperty("Cik").GetString()!,
                Text(row, "SecurityReference"),
                Text(row, "VendorSymbol"),
                Text(row, "IssuerStatedTicker"),
                Text(row, "Exchange"),
                Text(row, "ClassTitle"),
                Day(row, "ValidFrom"),
                Day(row, "ValidTo"),
                Enum.Parse<ResearchPriceIdentityStatus>(row.GetProperty("Status").GetString()!),
                Enum.Parse<ResearchIdentityTemporalClass>(row.GetProperty("TemporalClass").GetString()!),
                row.GetProperty("Evidence").EnumerateArray().Select(e => e.GetString()!).ToList(),
                row.GetProperty("Reason").GetString()!))
            .ToList();

        return ResearchPriceIdentityBindingSet.Create(bindings);
    }

    private static List<string> ResearchPopulation() => Declaration()
        .GetProperty("Bindings").EnumerateArray()
        .Select(row => row.GetProperty("Cik").GetString()!)
        .ToList();

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateOnly? Day(JsonElement row, string name) =>
        Text(row, name) is { } text && !string.IsNullOrWhiteSpace(text)
            ? DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    /// <summary>When each member's annual reports first became knowable.</summary>
    private static Dictionary<string, List<DateTime>> OperationalKnowableInstants()
    {
        var map = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);

        var documents = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shar-data-1a-business-evidence-acquisition.json")));

        foreach (var parts in documents.RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(parts => parts.Length == 6))
        {
            var instant = DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!map.TryGetValue(parts[0], out var list))
            {
                map[parts[0]] = list = new List<DateTime>();
            }

            list.Add(instant);
        }

        return map;
    }

    private static List<DateTime> MonthlyCutoffs()
    {
        var cutoffs = new List<DateTime>();
        var cursor = new DateTime(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var last = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);

        while (true)
        {
            var end = new DateTime(
                cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month),
                0, 0, 0, DateTimeKind.Utc);

            if (end > last)
            {
                break;
            }

            cutoffs.Add(end);
            cursor = cursor.AddMonths(1);
        }

        return cutoffs;
    }
}
