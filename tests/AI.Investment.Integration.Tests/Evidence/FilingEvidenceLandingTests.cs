using System.Reflection;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// F7 filing evidence landing against the dedicated <c>_tests</c> database, on synthetic documents in a temporary
/// archive: the seam, idempotency, changed bytes, the append-only guard, atomicity and company linkage.
/// </summary>
/// <remarks>
/// No network and no provider: documents are stored into a temporary archive by the test and parsed by the real
/// parser. The ten acquired documents are replayed separately, behind a gate.
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class FilingEvidenceLandingTests : IAsyncLifetime
{
    private const string Cik = "0001784851";

    private static readonly FilingPointer Filing =
        FilingPointer.Parse(Cik, "0001628280-24-030980", "shpw-20240702.htm", "8-K", "2024-07-03", "2024-07-02", "2024-07-02T21:45:28.000Z", "1.03,9.01").Filing!;

    private static readonly KnowableBreach Breach = new(
        new BreachReference(Cik, "SHPW.US", ContentHash.Create(new string('a', 64)), new DateOnly(2024, 7, 1), new DateOnly(2024, 7, 3)),
        new DateTime(2024, 7, 4, 0, 0, 0, DateTimeKind.Utc));

    private const string Cover =
        """
        <html><body>
        <ix:header><ix:resources>
        <xbrli:context id="c-1"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier></xbrli:entity></xbrli:context>
        <xbrli:context id="c-2"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:CommonStockMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        <xbrli:context id="c-3"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:WarrantMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        </ix:resources></ix:header>
        <p>Date of Report (Date Earliest Event Reported): <ix:nonNumeric contextRef="c-1" name="dei:DocumentPeriodEndDate" format="ixt:date-monthname-day-year-en">July 2, 2024</ix:nonNumeric></p>
        <p><ix:nonNumeric contextRef="c-1" name="dei:EntityRegistrantName">SHAPEWAYS HOLDINGS, INC.</ix:nonNumeric></p>
        <p><ix:nonNumeric contextRef="c-1" name="dei:EntityCentralIndexKey">0001784851</ix:nonNumeric>
        <ix:nonNumeric contextRef="c-1" name="dei:DocumentType">8-K</ix:nonNumeric></p>
        <table>
        <tr><td><ix:nonNumeric contextRef="c-2" name="dei:Security12bTitle">Common stock, par value $0.0001</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-2" name="dei:TradingSymbol">SHPW</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-2" name="dei:SecurityExchangeName">The NASDAQ Stock Market LLC</ix:nonNumeric></td></tr>
        <tr><td><ix:nonNumeric contextRef="c-3" name="dei:Security12bTitle">Warrants to purchase Common Stock</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-3" name="dei:TradingSymbol">SHPWW</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-3" name="dei:SecurityExchangeName">The NASDAQ Stock Market LLC</ix:nonNumeric></td></tr>
        </table>
        <p>Item 1.03 Bankruptcy or Receivership.</p><p>On July 2, 2024, the Company ceased operations.</p>
        <p>Item 9.01 Financial Statements and Exhibits.</p><p>On July 2, 2024, Exhibit 99.1 press release.</p>
        """;

    private static readonly string Document = Cover + "</body></html>";

    private static readonly string ChangedDocument = Cover + "<p>A later revision of the same document.</p></body></html>";

    private readonly PostgresFixture _fixture;

    public FilingEvidenceLandingTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- 1: capability / policy seam ----------

    [SkippableFact]
    public async Task Landing_runs_under_data_ingestion_through_the_real_policy_engine_and_is_audited()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);

        var outcome = await harness.LandAsync(Filing, hash, Breach);

        Assert.Equal(FilingLandingStatus.Landed, outcome.Status);
        Assert.Equal(3, outcome.SealsRecorded);

        await using var read = NewReadContext();

        var claim = Assert.Single(await read.ProcessedActions.AsNoTracking().ToListAsync());
        Assert.StartsWith(FilingDocumentLanding.IdempotencyKeyPrefix, claim.IdempotencyKey, StringComparison.Ordinal);
        Assert.NotEmpty(await read.AuditRecords.AsNoTracking().ToListAsync());
        Assert.Equal(3, await read.Determinations.CountAsync());
        Assert.Equal(outcome.ObservationsRecorded, await read.Observations.CountAsync());
    }

    [SkippableTheory]
    [InlineData(false, KillSwitchState.Disengaged)]
    [InlineData(true, KillSwitchState.Engaged)]
    public async Task A_disabled_capability_or_an_engaged_kill_switch_denies_and_writes_no_evidence(bool enabled, KillSwitchState killSwitch)
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture, FilingLandingHarness.DevelopmentPolicy(enabled, killSwitch));
        var hash = await harness.StoreAsync(Document);

        var outcome = await harness.LandAsync(Filing, hash, Breach);

        Assert.Equal(FilingLandingStatus.Denied, outcome.Status);

        await using var read = NewReadContext();
        Assert.Equal(0, await read.Determinations.CountAsync());
        Assert.Equal(0, await read.Observations.CountAsync());
        Assert.Equal(0, await read.ProcessedActions.CountAsync());
    }

    // ---------- 15, A/D/E: same document, same parser, same fact set ----------

    [SkippableFact]
    public async Task Replaying_the_same_document_writes_nothing_and_dispatches_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);

        var first = await harness.LandAsync(Filing, hash, Breach);
        var before = await CensusAsync();

        var second = await harness.LandAsync(Filing, hash, Breach);
        var after = await CensusAsync();

        Assert.Equal(FilingLandingStatus.Landed, first.Status);
        Assert.Equal(FilingLandingStatus.AlreadyLanded, second.Status);
        Assert.Equal(3, second.Plan!.SealsAlreadyHeld);
        Assert.Equal(first.ObservationsRecorded, second.Plan.ObservationsAlreadyHeld);
        Assert.Equal(before, after);
    }

    // ---------- B: the same bytes archived again ----------

    [SkippableFact]
    public async Task The_same_bytes_archived_again_are_the_same_document_and_already_landed()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, hash, Breach);

        var again = await harness.StoreAsync(Document);
        var outcome = await harness.LandAsync(Filing, again, Breach);

        Assert.Equal(hash, again);
        Assert.Equal(FilingLandingStatus.AlreadyLanded, outcome.Status);
    }

    // ---------- 6, C: same accession, changed bytes ----------

    [SkippableFact]
    public async Task Changed_bytes_for_a_sealed_document_are_quarantined_and_the_held_evidence_is_untouched()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var original = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, original, Breach);

        var heldBefore = await SealsAsync();
        var observationsBefore = await ObservationKeysAsync();

        var changed = await harness.StoreAsync(ChangedDocument);
        var outcome = await harness.LandAsync(Filing, changed, Breach);

        Assert.NotEqual(original, changed);
        Assert.Equal(FilingLandingStatus.Quarantined, outcome.Status);
        Assert.Equal(FilingLandingRefusal.ConflictingBytes, outcome.Refusal);
        Assert.Equal(FilingDocumentLanding.ConflictingBytesRule, outcome.RuleId);

        Assert.Equal(heldBefore, await SealsAsync());
        Assert.Equal(observationsBefore, await ObservationKeysAsync());

        await using var read = NewReadContext();
        var quarantined = Assert.Single(await read.QuarantinedPayloads.AsNoTracking().ToListAsync());
        Assert.Equal(changed, quarantined.Id);
        Assert.Equal(FilingDocumentLanding.ConflictingBytesRule, quarantined.RuleId);
        Assert.Contains(original.Value, quarantined.Reason, StringComparison.Ordinal);
        Assert.Equal(DataCategory.RegulatoryFilingDocuments, quarantined.Category);

        // Landing the changed bytes again records nothing further.
        Assert.Equal(FilingLandingStatus.Quarantined, (await harness.LandAsync(Filing, changed, Breach)).Status);
        Assert.Single(await read.QuarantinedPayloads.AsNoTracking().ToListAsync());
    }

    // ---------- D (new version), G: a changed fact digest is a new link beside the old ----------

    [SkippableFact]
    public async Task A_new_parser_version_adds_a_fact_set_seal_and_a_link_beside_the_held_ones()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using (var first = FilingLandingHarness.Create(_fixture))
        {
            var hash = await first.StoreAsync(Document);
            Assert.Equal(FilingLandingStatus.Landed, (await first.LandAsync(Filing, hash, Breach)).Status);
        }

        var held = await SealsAsync();
        var root = Path.Combine(Path.GetTempPath(), "aiinv-f7-archive-" + Guid.NewGuid().ToString("N"));

        try
        {
            await using var v2 = FilingLandingHarness.Create(_fixture, archiveRoot: root, decorateReader: r => new VersionedReader(r, "sec-8k-document-evidence@2"));
            var hash = await v2.StoreAsync(Document);

            var outcome = await v2.LandAsync(Filing, hash, Breach);

            Assert.Equal(FilingLandingStatus.Landed, outcome.Status);
            Assert.Equal(2, outcome.SealsRecorded);
            Assert.Equal(1, outcome.Plan!.SealsAlreadyHeld);

            var after = await SealsAsync();

            Assert.All(held, h => Assert.Contains(h, after));
            Assert.Equal(5, after.Count);
            Assert.Equal(2, after.Count(s => s.RuleId == "sec-8k-document-evidence"));
            Assert.Equal(2, after.Count(s => s.RuleId == BreachDocumentLinker.RuleId));
            Assert.Single(after, s => s.RuleId == BreachSeal.RuleId);

            await using var read = NewReadContext();
            var links = await read.Determinations.AsNoTracking().Where(d => d.RuleId == BreachDocumentLinker.RuleId).ToListAsync();
            Assert.Equal(2, links.Select(l => l.Inputs[3]).Distinct().Count());
            Assert.All(links, l => Assert.Contains("breach=" + Breach.Breach.Id.Value, l.OutputCanonical, StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---------- F: a duplicate breach × document link ----------

    [SkippableFact]
    public async Task The_same_breach_document_link_cannot_be_recorded_twice()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, hash, Breach, Breach);

        var before = await CensusAsync();
        Assert.Equal(1, before.Links);

        await using var read = NewReadContext();
        var link = await read.Determinations.AsNoTracking().SingleAsync(d => d.RuleId == BreachDocumentLinker.RuleId);
        var duplicate = new SealSpecification(link.RuleId, link.RuleVersion, link.Inputs, link.OutputCanonical, link.AsOfUtc)
            .ToDetermination(DeterminationId.New(), FilingLandingHarness.Now);

        using (harness.Authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
        {
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => harness.Store.RecordAsync([duplicate], []));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(exception.InnerException).SqlState);
        }

        Assert.DoesNotContain(harness.Context.ChangeTracker.Entries(), e => e.State == EntityState.Added);
        Assert.Equal(before, await CensusAsync());
    }

    // ---------- 18: atomicity ----------

    [SkippableFact]
    public async Task A_failing_commit_leaves_no_seal_no_observation_and_nothing_for_the_failure_bookkeeping_to_flush()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture, decorateStore: s => new ConflictInjectingStore(s, _fixture));
        var hash = await harness.StoreAsync(Document);

        await Assert.ThrowsAsync<DbUpdateException>(() => harness.LandAsync(Filing, hash, Breach));

        await using var read = NewReadContext();

        // Only the row the injector wrote beforehand exists; none of the landing's three seals or its observations.
        var determinations = await read.Determinations.AsNoTracking().ToListAsync();
        Assert.Single(determinations);
        Assert.Contains(ConflictInjectingStore.Marker, determinations[0].OutputCanonical, StringComparison.Ordinal);
        Assert.Equal(0, await read.Observations.CountAsync());

        var execution = Assert.Single(await read.ActionExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(ActionExecutionStatus.Failed, execution.Status);
    }

    // ---------- 8: company linkage by exact CIK only ----------

    [SkippableFact]
    public async Task An_exact_cik_company_binds_and_the_link_reaches_s4_while_a_name_only_company_never_binds()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var company = Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", FilingLandingHarness.Now, cik: Domain.Companies.Cik.Create(Cik));
        await SeedAsync(harness, company);

        var hash = await harness.StoreAsync(Document);
        Assert.Equal(FilingLandingStatus.Landed, (await harness.LandAsync(Filing, hash, Breach)).Status);

        var lines = (await LinkAsync()).OutputCanonical.Split('\n');

        Assert.Contains($"company-link=resolved|cik={Cik}|cover-cik={Cik}|company={company.Id}|reason=None", lines);
        Assert.Contains("item=9.01|scope=Disclosure|purpose=BreachCorrespondence|relation=NotEvaluated|dates=|admissibility=inadmissible-f6y-d2", lines);
        Assert.Contains("item=1.03|scope=IssuerEvent|purpose=BreachCorrespondence|relation=InsideInterval|dates=EventDate:2024-07-02|admissibility=admissible", lines);
        Assert.Equal("state=TemporallyLinked", lines[^1]);

        await using var read = NewReadContext();
        Assert.Single(await read.Companies.AsNoTracking().ToListAsync());
    }

    [SkippableFact]
    public async Task A_company_with_the_same_name_and_no_cik_leaves_the_link_unbound()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        await SeedAsync(harness, Company.Create(CompanyId.New(), "SHAPEWAYS HOLDINGS, INC.", FilingLandingHarness.Now));

        var hash = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, hash, Breach);

        var lines = (await LinkAsync()).OutputCanonical.Split('\n');

        Assert.Contains($"company-link=unresolved|cik={Cik}|cover-cik={Cik}|company=|reason=NoCompany", lines);
        Assert.Equal("state=EvidencedEvent", lines[^1]);
    }

    [SkippableFact]
    public async Task A_company_held_only_after_landing_is_a_refused_conflict_and_the_unbound_link_is_not_overwritten()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, hash, Breach);

        var held = await SealsAsync();
        await SeedAsync(harness, Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", FilingLandingHarness.Now, cik: Domain.Companies.Cik.Create(Cik)));

        var outcome = await harness.LandAsync(Filing, hash, Breach);

        // A link is keyed on [series, breach, document, fact set] at a fixed instant; a company binding that changed
        // afterwards is the same key with a different output, which the landing refuses rather than overwrites.
        Assert.Equal(FilingLandingStatus.Refused, outcome.Status);
        Assert.Equal(FilingLandingRefusal.SealConflict, outcome.Refusal);
        Assert.Equal(held, await SealsAsync());
        Assert.EndsWith("\nstate=EvidencedEvent", (await LinkAsync()).OutputCanonical, StringComparison.Ordinal);
    }

    // ---------- 9, 10: unresolved security linkage; SHPW / SHPWW ----------

    [SkippableFact]
    public async Task Both_registered_classes_land_as_two_unresolved_security_lines_and_no_security_is_created()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);
        await harness.LandAsync(Filing, hash, Breach);

        var securityLines = (await LinkAsync()).OutputCanonical.Split('\n').Where(l => l.StartsWith("security-link", StringComparison.Ordinal)).ToList();

        Assert.Equal(
            [
                "security-link[class=Common stock, par value $0.0001]=unresolved|security=|reason=CompanyUnresolved",
                "security-link[class=Warrants to purchase Common Stock]=unresolved|security=|reason=CompanyUnresolved",
            ],
            securityLines);

        await using var read = NewReadContext();
        Assert.Equal(0, await read.Securities.CountAsync());
        Assert.Equal(0, await read.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM security_identifiers").SingleAsync());
        Assert.Equal(0, await read.ListingEvents.CountAsync());
        Assert.Equal(2, await read.Observations.CountAsync(o => o.Attribute == "filing-document.cover.registered-class"));
    }

    [SkippableFact]
    public async Task A_bound_company_holding_securities_still_lands_with_both_classes_unresolved_and_no_security_created()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // F8: the store reports two held securities for the issuer without any being created.
        await using var harness = FilingLandingHarness.Create(_fixture, decorateStore: s => new FilingLandingHarness.SecuritiesHeldStore(s));
        var company = Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", FilingLandingHarness.Now, cik: Domain.Companies.Cik.Create(Cik));
        await SeedAsync(harness, company);

        var hash = await harness.StoreAsync(Document);
        var outcome = await harness.LandAsync(Filing, hash, Breach);

        Assert.Equal(FilingLandingStatus.Landed, outcome.Status);
        Assert.Equal(FilingLandingRefusal.None, outcome.Refusal);
        Assert.Equal(3, outcome.SealsRecorded);

        var lines = (await LinkAsync()).OutputCanonical.Split('\n');

        Assert.Equal(
            [
                "security-link[class=Common stock, par value $0.0001]=unresolved|security=|reason=NoResolvedIdentifierAssertion",
                "security-link[class=Warrants to purchase Common Stock]=unresolved|security=|reason=NoResolvedIdentifierAssertion",
            ],
            lines.Where(l => l.StartsWith("security-link", StringComparison.Ordinal)));
        Assert.Contains($"company-link=resolved|cik={Cik}|cover-cik={Cik}|company={company.Id}|reason=None", lines);
        Assert.Equal("state=TemporallyLinked", lines[^1]);

        await using var read = NewReadContext();
        Assert.Equal(0, await read.Securities.CountAsync());
        Assert.Equal(0, await read.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM security_identifiers").SingleAsync());
        Assert.True(await read.Observations.AnyAsync());
    }

    // ---------- F8 S2: conflicting document statements ----------

    [SkippableFact]
    public async Task A_document_stating_two_different_ciks_is_quarantined_and_nothing_is_sealed_or_observed()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var conflicting = Cover.Replace(
            "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:DocumentType\">8-K</ix:nonNumeric>",
            "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:DocumentType\">8-K</ix:nonNumeric><ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityCentralIndexKey\">0009999999</ix:nonNumeric>",
            StringComparison.Ordinal) + "</body></html>";

        Assert.NotEqual(Document, conflicting);

        var hash = await harness.StoreAsync(conflicting);
        var outcome = await harness.LandAsync(Filing, hash, Breach);

        Assert.Equal(FilingLandingStatus.Quarantined, outcome.Status);
        Assert.Equal(FilingLandingRefusal.ConflictingDocumentStatements, outcome.Refusal);
        Assert.Equal(FilingDocumentLanding.ConflictingStatementsRule, outcome.RuleId);
        Assert.Contains("dei:EntityCentralIndexKey", outcome.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("0009999999", outcome.Detail, StringComparison.Ordinal);

        Assert.Equal((0, 0, 0, 0), await CensusAsync());

        await using var read = NewReadContext();
        var quarantined = Assert.Single(await read.QuarantinedPayloads.AsNoTracking().ToListAsync());
        Assert.Equal(hash, quarantined.Id);
        Assert.Equal(FilingDocumentLanding.ConflictingStatementsRule, quarantined.RuleId);
        Assert.Equal(0, await read.ProcessedActions.CountAsync());
    }

    // ---------- F8 S1: conflicting duplicate breaches ----------

    [SkippableFact]
    public async Task The_same_breach_with_two_knowable_instants_is_refused_identically_in_either_order_and_writes_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var harness = FilingLandingHarness.Create(_fixture);
        var hash = await harness.StoreAsync(Document);
        var later = new KnowableBreach(Breach.Breach, Breach.KnowableAtUtc.AddDays(5));

        var forward = await harness.LandAsync(Filing, hash, Breach, later);
        var backward = await harness.LandAsync(Filing, hash, later, Breach);

        Assert.Equal(FilingLandingStatus.Refused, forward.Status);
        Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, forward.Refusal);
        Assert.Equal((forward.Status, forward.Refusal, forward.Detail), (backward.Status, backward.Refusal, backward.Detail));
        Assert.Equal((0, 0, 0, 0), await CensusAsync());

        await using var read = NewReadContext();
        Assert.Equal(0, await read.ProcessedActions.CountAsync());
        Assert.Equal(0, await read.QuarantinedPayloads.CountAsync());

        // The same document then lands normally, and a reordered, duplicated breach list is already landed.
        Assert.Equal(FilingLandingStatus.Landed, (await harness.LandAsync(Filing, hash, Breach)).Status);
        Assert.Equal(FilingLandingStatus.AlreadyLanded, (await harness.LandAsync(Filing, hash, Breach, Breach)).Status);
    }

    // ---------- 7: append-only filing observations; other observations unchanged ----------

    [SkippableFact]
    public async Task A_filing_document_observation_can_be_inserted_and_cannot_be_modified_or_deleted_even_inside_a_window()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using (var harness = FilingLandingHarness.Create(_fixture))
        {
            var hash = await harness.StoreAsync(Document);
            Assert.Equal(FilingLandingStatus.Landed, (await harness.LandAsync(Filing, hash, Breach)).Status);
        }

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            var fact = await context.Observations.FirstAsync(o => o.Subject.Kind == FilingEvidenceFacts.SubjectKind);
            context.Entry(fact).Property(o => o.Attribute).CurrentValue = "filing-document.rewritten";

            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
            {
                var exception = await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());
                Assert.Contains("Filing-document observations are append-only", exception.Message, StringComparison.Ordinal);
            }
        }

        await using (var context = _fixture.CreateContext(authorization))
        {
            var fact = await context.Observations.FirstAsync(o => o.Subject.Kind == FilingEvidenceFacts.SubjectKind);
            context.Entry(fact).Reference(o => o.Value).TargetEntry!.Property(nameof(ObservationValue.Canonical)).CurrentValue = "rewritten";

            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
            {
                await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());
            }
        }

        await using (var context = _fixture.CreateContext(authorization))
        {
            var fact = await context.Observations.FirstAsync(o => o.Subject.Kind == FilingEvidenceFacts.SubjectKind);
            context.Entry(fact).Reference(o => o.Subject).TargetEntry!.Property(nameof(IngestionSubject.Kind)).CurrentValue = "Security";

            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
            {
                await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());
            }
        }

        var countBefore = 0;

        await using (var context = _fixture.CreateContext(authorization))
        {
            countBefore = await context.Observations.CountAsync();
            context.Observations.Remove(await context.Observations.FirstAsync(o => o.Subject.Kind == FilingEvidenceFacts.SubjectKind));

            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
            {
                await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());
            }
        }

        await using var read = NewReadContext();
        Assert.Equal(countBefore, await read.Observations.CountAsync());
        Assert.Equal(0, await read.Observations.CountAsync(o => o.Attribute == "filing-document.rewritten" || o.Value.Canonical == "rewritten"));
    }

    [SkippableFact]
    public async Task An_observation_of_any_other_subject_keeps_its_existing_behaviour()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();
        var window = SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now);

        await using (var context = _fixture.CreateContext(authorization))
        {
            context.Observations.Add(Observation.RecordFact(
                IngestionSubject.Create("Security", "F7GUARD.US"),
                "security.close",
                ObservationValue.Number(10m),
                Provenance.Create(SourceId.Create("eodhd-eod"), FilingLandingHarness.Now.AddDays(-2), FilingLandingHarness.Now.AddDays(-2), FilingLandingHarness.Now.AddDays(-1))));

            using (authorization.Authorize(window))
            {
                await context.SaveChangesAsync();
            }
        }

        await using (var context = _fixture.CreateContext(authorization))
        {
            var price = await context.Observations.SingleAsync();
            context.Entry(price).Property(o => o.Attribute).CurrentValue = "security.close-restated";

            // Outside a window: refused by the general rule, exactly as before.
            await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());

            // Inside a window: permitted, exactly as before. F7 does not widen the guard to other subjects.
            using (authorization.Authorize(window))
            {
                await context.SaveChangesAsync();
            }
        }

        await using (var context = _fixture.CreateContext(authorization))
        {
            context.Observations.Remove(await context.Observations.SingleAsync());

            using (authorization.Authorize(window))
            {
                await context.SaveChangesAsync();
            }
        }

        await using var read = NewReadContext();
        Assert.Equal(0, await read.Observations.CountAsync());
    }

    // ---------- 22: production protection ----------

    [Fact]
    public void The_test_database_interlock_refuses_the_production_database_name()
    {
        var interlock = typeof(PostgresFixture).GetMethod("EnsureDedicatedTestDatabase", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(interlock);

        var refused = Assert.Throws<TargetInvocationException>(() => interlock.Invoke(null, ["Host=localhost;Database=ai_investment;Username=x;Password=y"]));
        Assert.IsType<InvalidOperationException>(refused.InnerException);

        interlock.Invoke(null, ["Host=localhost;Database=ai_investment_tests;Username=x;Password=y"]);

        Assert.Equal("_tests", PostgresFixture.RequiredDatabaseSuffix);
        Assert.NotNull(typeof(FilingEvidenceLandingTests).GetCustomAttribute<CollectionAttribute>());
        Assert.NotNull(typeof(FilingEvidenceTenDocumentLandingReplayTests).GetCustomAttribute<CollectionAttribute>());
    }

    [SkippableFact]
    public void The_landing_tests_run_only_against_a_database_named_for_tests()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var database = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString).Database;

        Assert.NotNull(database);
        Assert.EndsWith(PostgresFixture.RequiredDatabaseSuffix, database, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual("ai_investment", database, StringComparer.OrdinalIgnoreCase);
    }

    // ---------- helpers ----------

    private Infrastructure.Persistence.AppDbContext NewReadContext() => _fixture.CreateContext(new ScopedWriteAuthorization());

    private static async Task SeedAsync(FilingLandingHarness harness, Company company)
    {
        harness.Context.Companies.Add(company);

        using (harness.Authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
        {
            await harness.Context.SaveChangesAsync();
        }

        harness.Context.ChangeTracker.Clear();
    }

    private async Task<(int FactSets, int Breaches, int Links, int Observations)> CensusAsync()
    {
        await using var read = NewReadContext();

        return (
            await read.Determinations.CountAsync(d => d.RuleId == "sec-8k-document-evidence"),
            await read.Determinations.CountAsync(d => d.RuleId == BreachSeal.RuleId),
            await read.Determinations.CountAsync(d => d.RuleId == BreachDocumentLinker.RuleId),
            await read.Observations.CountAsync());
    }

    private async Task<List<(Guid Id, string RuleId, string OutputHash)>> SealsAsync()
    {
        await using var read = NewReadContext();

        return (await read.Determinations.AsNoTracking().ToListAsync())
            .Select(d => (Id: d.Id.Value, d.RuleId, OutputHash: d.OutputContentHash.Value))
            .OrderBy(d => d.Id)
            .ToList();
    }

    private async Task<List<string>> ObservationKeysAsync()
    {
        await using var read = NewReadContext();

        return (await read.Observations.AsNoTracking().ToListAsync())
            .Select(o => o.Id + "|" + FilingEvidenceLandingPlanner.ObservationKey(o))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<Determination> LinkAsync()
    {
        await using var read = NewReadContext();

        return await read.Determinations.AsNoTracking().SingleAsync(d => d.RuleId == BreachDocumentLinker.RuleId);
    }

    /// <summary>Reads with the real parser and relabels the parser version, as a new parser release would.</summary>
    private sealed class VersionedReader(IFilingDocumentEvidenceReader inner, string parserId) : IFilingDocumentEvidenceReader
    {
        public string ParserId => parserId;

        public FilingDocumentReading Read(FilingPointer filing, ContentHash expectedHash, byte[] payload)
        {
            var reading = inner.Read(filing, expectedHash, payload);
            var e = reading.Evidence!;

            return new FilingDocumentReading(new FilingDocumentEvidence(e.Filing, e.DocumentHash, e.Cover, e.RegisteredClasses, e.Items, parserId), null);
        }
    }

    /// <summary>
    /// Between planning and committing, records a different determination under the last seal's reproducibility key
    /// on a separate connection - the race the unique index exists for - so the landing's single commit fails.
    /// </summary>
    private sealed class ConflictInjectingStore(IFilingEvidenceLandingStore inner, PostgresFixture fixture) : IFilingEvidenceLandingStore
    {
        internal const string Marker = "f7-conflict-injected";

        public Task<IReadOnlyList<Determination>> SealsStatingAsync(string ruleId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default) =>
            inner.SealsStatingAsync(ruleId, lines, cancellationToken);

        public Task<IReadOnlyList<Determination>> WithInputsHashesAsync(IReadOnlyCollection<string> inputsHashes, CancellationToken cancellationToken = default) =>
            inner.WithInputsHashesAsync(inputsHashes, cancellationToken);

        public Task<IReadOnlyList<Observation>> ObservationsOfAsync(IngestionSubject subject, CancellationToken cancellationToken = default) =>
            inner.ObservationsOfAsync(subject, cancellationToken);

        public Task<IReadOnlyList<AI.Investment.Domain.Securities.SecurityId>> SecuritiesOfAsync(CompanyId companyId, CancellationToken cancellationToken = default) =>
            inner.SecuritiesOfAsync(companyId, cancellationToken);

        public async Task RecordAsync(IReadOnlyList<Determination> seals, IReadOnlyList<Observation> observations, CancellationToken cancellationToken = default)
        {
            var last = seals[^1];
            var authorization = new ScopedWriteAuthorization();

            await using (var other = fixture.CreateContext(authorization))
            {
                other.Determinations.Add(Determination.Record(
                    DeterminationId.New(), ClaimKind.Calculation, last.RuleId, last.RuleVersion, last.Inputs, Marker, last.AsOfUtc, FilingLandingHarness.Now));

                using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
                {
                    await other.SaveChangesAsync(cancellationToken);
                }
            }

            await inner.RecordAsync(seals, observations, cancellationToken);
        }
    }
}
