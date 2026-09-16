using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Securities;
using AI.Investment.Application.UnitTests.Fakes;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Application.UnitTests.Securities;

/// <summary>
/// The identity materialisation plan and its execution: exactly as far as the held evidence goes.
/// </summary>
/// <remarks>
/// The fixtures mirror the shape of the sealed declaration's classes. They are synthetic; the real
/// classification is computed from the declaration itself and reported separately.
/// </remarks>
public sealed class SecurityMasterMaterializationTests
{
    private const string Declaration = "security-identity-sample400-2021-2026-v2";
    private const string Digest = "86c610e2de640f8f759f3cc5cb78489027c9f5605ee404b0ed18e9a84eb9fd28";

    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);

    private static SymbolMaterialization Symbol(
        string vendorSymbol = "SEEL.US",
        string cik = "0001017491",
        IdentityEvidenceCategory category = IdentityEvidenceCategory.SufficientForSecurityAndIdentifier,
        DateOnly? first = null,
        DateOnly? last = null,
        int splits = 3) =>
        new(
            vendorSymbol,
            cik,
            category,
            "fixture",
            first ?? new DateOnly(2021, 9, 1),
            last ?? new DateOnly(2024, 11, 18),
            splits);

    // ---------------------------------------------------------------------------------------
    // What the plan proposes, and what it refuses
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_sufficient_symbol_proposes_a_company_a_security_and_one_identifier()
    {
        var plan = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [Symbol()]);

        var counts = plan.RowCounts();

        Assert.Equal(1, counts["Company"]);
        Assert.Equal(1, counts["Security"]);
        Assert.Equal(1, counts["SecurityIdentifier"]);
    }

    /// <summary>
    /// The declaration refuses CIK to security identity - one company may issue several securities -
    /// so an issuer-only member yields nothing at all, not a Security "for now".
    /// </summary>
    [Fact]
    public void An_issuer_only_symbol_proposes_nothing()
    {
        var plan = SecurityMasterMaterializationPlan.Build(
            Declaration, Digest, [Symbol(category: IdentityEvidenceCategory.InsufficientIssuerOnly)]);

        Assert.Empty(plan.Rows);
        Assert.Empty(plan.Materialisable);
    }

    [Theory]
    [InlineData(IdentityEvidenceCategory.InsufficientNoEvidence)]
    [InlineData(IdentityEvidenceCategory.Ambiguous)]
    public void An_unidentifiable_symbol_proposes_nothing(IdentityEvidenceCategory category)
    {
        var plan = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [Symbol(category: category)]);

        Assert.Empty(plan.Rows);
    }

    /// <summary>
    /// A security whose identity the issuer stated but whose vendor key has no series gets a
    /// Security and NO identifier: the interval that would bound the assertion does not exist, and
    /// inventing one is the failure this whole stage is built to avoid.
    /// </summary>
    [Fact]
    public void A_security_without_a_series_gets_no_identifier_assertion()
    {
        var plan = SecurityMasterMaterializationPlan.Build(
            Declaration,
            Digest,
            [Symbol("SHPW.US", category: IdentityEvidenceCategory.SecurityOnlyIntervalMissing)]);

        var counts = plan.RowCounts();

        Assert.Equal(1, counts["Security"]);
        Assert.False(counts.ContainsKey("SecurityIdentifier"));
    }

    /// <summary>No listing evidence is held, so the plan never proposes a listing or a venue.</summary>
    [Fact]
    public void The_plan_never_proposes_a_listing_or_a_venue()
    {
        var plan = SecurityMasterMaterializationPlan.Build(
            Declaration,
            Digest,
            [Symbol(), Symbol("STAF.US", "0001499717"), Symbol("MDP.US", "0000065011")]);

        Assert.DoesNotContain(plan.Rows, r => r.EntityType is "Listing" or "Venue" or "ListingEvent");
    }

    /// <summary>Ticker validity is not evidenced for any member, so no Ticker is ever proposed.</summary>
    [Fact]
    public void The_plan_never_proposes_a_ticker_assertion()
    {
        var plan = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [Symbol()]);

        Assert.All(
            plan.Rows.Where(r => r.EntityType == "SecurityIdentifier"),
            r => Assert.StartsWith("VendorSymbol:", r.ProposedIdentity, StringComparison.Ordinal));
    }

    /// <summary>
    /// The assertion's source is the end-of-day feed, never the splits feed. This is the historical
    /// bug the F1a correction fixed, pinned so it cannot come back.
    /// </summary>
    [Fact]
    public void The_identifier_assertion_is_sourced_to_the_end_of_day_feed()
    {
        var plan = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [Symbol()]);

        var identifier = plan.Rows.Single(r => r.EntityType == "SecurityIdentifier");

        Assert.Equal("eodhd-eod", identifier.Source);
        Assert.NotEqual("eodhd-splits", identifier.Source);
        Assert.NotEqual("eodhd", identifier.Source);
        Assert.Equal("eodhd-eod", SecurityMasterMaterializationPlan.VendorSymbolAssertionSource);
        Assert.Equal("eodhd-splits", SecurityMasterMaterializationPlan.CorporateActionProvenanceSource);
    }

    /// <summary>
    /// The interval is the member's own series extent. A plan that used the acquisition window would
    /// give every member the same end date, and this is the assertion that would catch it.
    /// </summary>
    [Fact]
    public void The_interval_is_the_members_own_series_extent_and_not_the_acquisition_window()
    {
        var plan = SecurityMasterMaterializationPlan.Build(
            Declaration,
            Digest,
            [
                Symbol("MDP.US", "0000065011", last: new DateOnly(2021, 12, 2)),
                Symbol("SEEL.US", "0001017491", last: new DateOnly(2024, 11, 18)),
            ]);

        var reasons = plan.Rows
            .Where(r => r.EntityType == "SecurityIdentifier")
            .Select(r => r.Reason)
            .ToList();

        Assert.Contains(reasons, r => r.Contains("2021-12-02", StringComparison.Ordinal));
        Assert.Contains(reasons, r => r.Contains("2024-11-18", StringComparison.Ordinal));

        // And the meaning is recorded with the dates, so a later reader cannot mistake the series
        // extent for a claim about what traded.
        Assert.All(reasons, r => Assert.Contains("not a claim that the instrument traded", r, StringComparison.Ordinal));

        // The acquisition window's end is never asserted for a series that stopped earlier.
        Assert.DoesNotContain(reasons, r => r.Contains("2021-12-02..2026-08-31", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // Determinism
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void The_plan_and_its_digest_do_not_depend_on_input_order()
    {
        var a = Symbol("AXDX.US", "0000727207");
        var b = Symbol("SEEL.US", "0001017491");
        var c = Symbol("STAF.US", "0001499717");

        var forward = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [a, b, c]);
        var reversed = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [c, b, a]);

        Assert.Equal(forward.Canonical(), reversed.Canonical());
        Assert.Equal(forward.Digest(), reversed.Digest());
    }

    [Fact]
    public void The_digest_binds_the_declaration_it_came_from()
    {
        var one = SecurityMasterMaterializationPlan.Build(Declaration, Digest, [Symbol()]);
        var other = SecurityMasterMaterializationPlan.Build(Declaration, new string('0', 64), [Symbol()]);

        Assert.NotEqual(one.Digest(), other.Digest());
    }

    // ---------------------------------------------------------------------------------------
    // Execution
    // ---------------------------------------------------------------------------------------
    private sealed class FakeCompanyRepository : ICompanyRepository
    {
        public List<Company> Companies { get; } = [];

        public Task<Company?> GetByIdAsync(CompanyId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Companies.FirstOrDefault(c => c.Id == id));

        public Task<Company?> FindByCikAsync(Cik cik, CancellationToken cancellationToken = default) =>
            Task.FromResult(Companies.FirstOrDefault(c => c.Cik == cik));

        public Task<IReadOnlyList<Company>> SearchAsync(
            string? query, int skip, int take, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Company>>(Companies);

        public Task<int> CountAsync(string? query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Companies.Count);

        public void Add(Company company) => Companies.Add(company);
    }

    private sealed class FakeSecurityStore : ISecurityRepository
    {
        public List<Security> Securities { get; } = [];

        public Task<IReadOnlyList<SecurityId>> FindByIdentifierAsAtAsync(
            SecurityIdentifierKind kind, string value, SourceId source, DateOnly asOf,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SecurityId>>(Securities
                .Where(s => s.Identifiers.Any(i =>
                    i.Kind == kind && i.Value == value && i.SourceId == source && i.CoversDate(asOf)))
                .Select(s => s.Id)
                .ToList());

        public Task<Security?> FindByIdentifierAsync(
            SecurityIdentifierKind kind, string value, CancellationToken cancellationToken = default) =>
            Task.FromResult<Security?>(null);

        public Task<Security?> GetByIdAsync(SecurityId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Securities.FirstOrDefault(s => s.Id == id));

        public Task<(int OfKind, int OfKindAndValue)> CountIdentifierAssertionsAsync(
            SecurityIdentifierKind kind, string value, CancellationToken cancellationToken = default) =>
            Task.FromResult((0, 0));

        public Task<bool> AnyIdentifierFromSourceAsync(
            SecurityIdentifierKind kind, string value, SourceId source,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public void Add(Security security) => Securities.Add(security);
    }

    private static (SecurityMasterMaterializer Materializer, FakeCompanyRepository Companies, FakeSecurityStore Securities)
        BuildMaterializer(ActionOutcomeStatus status = ActionOutcomeStatus.Executed)
    {
        var companies = new FakeCompanyRepository();
        var securities = new FakeSecurityStore();

        var materializer = new SecurityMasterMaterializer(
            companies,
            securities,
            new CountingUnitOfWork(),
            new StubActionGateway(status),
            new FixedCorrelationContext(),
            new FixedClock(Now));

        return (materializer, companies, securities);
    }

    [Fact]
    public async Task A_sufficient_symbol_materialises_a_company_a_security_and_its_identifier()
    {
        var (materializer, companies, securities) = BuildMaterializer();

        var result = await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");

        Assert.Equal(MaterializationOutcome.Created, result.Outcome);
        Assert.Single(companies.Companies);
        Assert.Single(securities.Securities);

        var identifier = Assert.Single(securities.Securities[0].Identifiers);

        Assert.Equal(SecurityIdentifierKind.VendorSymbol, identifier.Kind);
        Assert.Equal("SEEL.US", identifier.Value);
        Assert.Equal("eodhd-eod", identifier.SourceId.Value);
        Assert.Equal(new DateOnly(2021, 9, 1), identifier.ValidFrom);
        Assert.Equal(new DateOnly(2024, 11, 18), identifier.ValidTo);
    }

    /// <summary>Running the plan twice creates one logical identity, not two.</summary>
    [Fact]
    public async Task A_second_run_creates_nothing_further()
    {
        var (materializer, companies, securities) = BuildMaterializer();

        var first = await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");
        var second = await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");

        Assert.Equal(MaterializationOutcome.Created, first.Outcome);
        Assert.Equal(MaterializationOutcome.AlreadyPresent, second.Outcome);

        Assert.Single(companies.Companies);
        Assert.Single(securities.Securities);
    }

    [Fact]
    public async Task An_unmaterialisable_symbol_writes_nothing()
    {
        var (materializer, companies, securities) = BuildMaterializer();

        var result = await materializer.MaterializeAsync(
            Symbol(category: IdentityEvidenceCategory.InsufficientIssuerOnly), "ISSUER");

        Assert.Equal(MaterializationOutcome.NotMaterialisable, result.Outcome);
        Assert.Empty(companies.Companies);
        Assert.Empty(securities.Securities);
    }

    [Fact]
    public async Task A_symbol_without_a_series_materialises_a_security_and_no_identifier()
    {
        var (materializer, _, securities) = BuildMaterializer();

        var result = await materializer.MaterializeAsync(
            Symbol("SHPW.US", "0001784851", IdentityEvidenceCategory.SecurityOnlyIntervalMissing),
            "SHAPEWAYS HOLDINGS, INC.");

        Assert.Equal(MaterializationOutcome.Created, result.Outcome);
        Assert.Empty(securities.Securities[0].Identifiers);
    }

    /// <summary>Two securities already asserting the symbol is a conflict, never a third row.</summary>
    [Fact]
    public async Task Conflicting_existing_identity_is_refused_rather_than_overwritten()
    {
        var (materializer, _, securities) = BuildMaterializer();

        for (var i = 0; i < 2; i++)
        {
            var security = Security.Create(SecurityId.New(), CompanyId.New(), Now);

            security.AssertIdentifier(SecurityIdentifier.Assert(
                SecurityIdentifierKind.VendorSymbol,
                "SEEL.US",
                new DateOnly(2021, 9, 1),
                new DateOnly(2024, 11, 18),
                SourceId.Create("eodhd-eod")));

            securities.Add(security);
        }

        var result = await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");

        Assert.Equal(MaterializationOutcome.ConflictingIdentity, result.Outcome);
        Assert.Equal(2, securities.Securities.Count);
    }

    [Fact]
    public async Task A_policy_denial_writes_nothing()
    {
        var (materializer, companies, securities) = BuildMaterializer(ActionOutcomeStatus.Denied);

        var result = await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");

        Assert.Equal(MaterializationOutcome.Denied, result.Outcome);
        Assert.Empty(securities.Securities);
        Assert.Empty(companies.Companies);
    }

    /// <summary>
    /// Resolution behaviour after materialisation: one match resolves, an absent symbol does not.
    /// </summary>
    [Fact]
    public async Task After_materialisation_the_symbol_resolves_point_in_time()
    {
        var (materializer, _, securities) = BuildMaterializer();

        await materializer.MaterializeAsync(Symbol(), "SEELOS THERAPEUTICS, INC.");

        var resolver = new SecurityResolver(securities);
        var eod = SourceId.Create("eodhd-eod");

        var inside = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", eod,
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(inside.IsResolved);

        // Outside the evidenced series extent: not resolved, because the assertion does not cover it.
        var after = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", eod,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(after.IsResolved);

        // The splits feed is a different source and resolves nothing, which is the rule that keeps
        // the two registered datasets from being treated as one.
        var wrongSource = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", SourceId.Create("eodhd-splits"),
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(wrongSource.IsResolved);
    }

    /// <summary>Materialising identity never writes a corporate action. DOM-3A is identity only.</summary>
    [Fact]
    public void The_materializer_cannot_reach_corporate_actions()
    {
        var referenced = typeof(SecurityMasterMaterializer)
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType.Name)
            .ToList();

        Assert.DoesNotContain(referenced, n => n.Contains("CorporateAction", StringComparison.Ordinal));
    }
}
