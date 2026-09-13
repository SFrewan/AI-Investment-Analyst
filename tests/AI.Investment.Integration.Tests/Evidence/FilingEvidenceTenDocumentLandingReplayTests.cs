using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// F7: the ten acquired filing documents landed into the dedicated test database, twice, then counted.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Gated.</strong> Set <c>AIINV_F7_REPLAY=1</c>. The documents are read from the durable archive root
/// through the ordinary read-only archive; nothing is stored there. The database is the fixture's, and the test
/// refuses to start unless its name ends in <c>_tests</c>.
/// </para>
/// <para>
/// <strong>Two passes.</strong> First with no companies held - every link is unbound evidence - and then, after a
/// reset, with the two issuers seeded by exact CIK through an authorised write. Each pass lands all ten documents
/// and lands them again, and the second landing must write nothing. The final state is left in the test database
/// for the census; the suite's next reset removes it.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class FilingEvidenceTenDocumentLandingReplayTests
{
    private const string GateVariable = "AIINV_F7_REPLAY";
    private const string DurableRoot = "src/AI.Investment.Api/archive";
    private const string PointerFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/sec-8k-pointers-six-members.json";
    private const string BreachFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/gate6-breaches-six-members.json";
    private const string Report = "artifacts/verify/f7-ten-document-landing-replay.md";

    private const string QumuCik = "0000892482";
    private const string ShpwCik = "0001784851";

    /// <summary>Label, CIK, accession, payload SHA-256, and the fact-set digest F6w recorded for it.</summary>
    private static readonly (string Label, string Cik, string Accession, string Sha256, string F6wDigest)[] Documents =
    [
        ("QUMU", QumuCik, "0000892482-22-000086", "e916545f88e8315903c49015cb8ce146b7a8da201b56cddeb694666c7e3b7824", "f14450cf2fe46e6fde186a25ccedd4ae5388e18fad4438f71e3fc45ac52d9748"),
        ("QUMU", QumuCik, "0001493152-22-035853", "4e010fd3dd27162a2a7d679899e85008fccef54c7d443debf2cca5f78dccb18c", "bef6988d27c25cb7405ea8df4c6c263ac3b30be1aa8910262f965200e64eaedd"),
        ("QUMU", QumuCik, "0001493152-23-002750", "875f7bb9a6cbb4f3204d9e11100e00441733ad9ba3e66b388aafe31545c41c73", "11db21e383aff10bc706a63aed18537d370c5fac9c7ec60573b804f55c3fddec"),
        ("QUMU", QumuCik, "0001493152-23-002992", "dc39320e53d68ee4c9968720156f635f4838dc089037df05881e3e9b66896c1b", "eea7c975c53543bab8c0c1e93eed83b6495dfd9e87ffe31d1889210d81d92366"),
        ("QUMU", QumuCik, "0001493152-23-003970", "e8985c3515938260038266ae18df6b657a5cca900ef0093a1c10faca32584776", "5aaa485416be4151c85c32eb33fc4d91a205b93375e69fdec1b778280b7348da"),
        ("SHPW", ShpwCik, "0001628280-24-013627", "ff9f56bc8604a785c817d8e4abfeb89d3ed4518ae7522091b1d9e3b238ffa2cc", "8aa64e06d27c0e257a7136a63a45f96f1ba7bff873e98dd8112c5d5971847107"),
        ("SHPW", ShpwCik, "0001628280-24-020860", "c8f0028da1d3ea0bc06fedd0ae829fa9eb34377d42702cbd32f5a93aaaaa9332", "f68e87d7944c5deaa3cc9f6beb219de2fb93c195043558a8d20de23c4efcfeae"),
        ("SHPW", ShpwCik, "0001628280-24-025193", "afe07b7db5335b7cbc691c4a1c2294d84d5b0d75f4ac280d360a1a70d1a26142", "aa5b6bdb5d135fea387643c957f33ac0b3e34f0ab9a4551f0acb6d3beafb3bfc"),
        ("SHPW", ShpwCik, "0001628280-24-028284", "1051784da2810aee8f667ba5e27131c2628addbaef8e35aac4966d0bec0d7774", "68fe6ccec4aef1a9b9b56c0f3c4e1ec86d5e0488daf0c5181ef5c8eab75d18a5"),
        ("SHPW", ShpwCik, "0001628280-24-030980", "ecec377cb0715c9a4654c895159256d7f3972526267b4910858be90a5067e80e", "fb75010853e408c8e61a538a262fa38ff6f05e450cfd47e61c538f3aec7a1edb"),
    ];

    /// <summary>The session the EODHD normaliser stamps a US close with, as configured for development.</summary>
    private static readonly ExchangeSessionOptions UsSession = new()
    {
        Code = UsEquitySessionCalendar.UnitedStates,
        SessionCloseUtc = TimeSpan.FromHours(20),
        PublicationDelay = TimeSpan.FromHours(4),
    };

    private static readonly string[] LinkStates = ["state=EvidencedEvent", "state=CompanyBound", "state=TemporallyLinked"];

    private readonly PostgresFixture _fixture;

    public FilingEvidenceTenDocumentLandingReplayTests(PostgresFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task The_ten_documents_land_into_the_test_database_idempotently_and_link_without_resolving()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The ten-document landing replay is off. Set {GateVariable}=1 to run it.");
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var database = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString).Database;
        Assert.True(
            database is not null && database.EndsWith(PostgresFixture.RequiredDatabaseSuffix, StringComparison.OrdinalIgnoreCase),
            "The landing replay writes only to a database named for tests.");

        var root = RawArchiveRoot.Anchor();
        var archiveRoot = Path.Combine(root, DurableRoot);
        var filings = HeldFilings(root);
        var breaches = HeldBreaches(root);

        var hashesBefore = Documents.ToDictionary(d => d.Sha256, d => Hex(File.ReadAllBytes(PayloadPath(archiveRoot, d.Sha256))));
        var sidecarsBefore = Documents.ToDictionary(d => d.Sha256, d => Hex(File.ReadAllBytes(Path.ChangeExtension(PayloadPath(archiveRoot, d.Sha256), ".json"))));
        Assert.All(Documents, d => Assert.Equal(d.Sha256, hashesBefore[d.Sha256]));

        var report = new StringBuilder();
        report.AppendLine("# F7 — ten-document landing replay");
        report.AppendLine();
        report.AppendLine(Inv($"Database `{database}` · parser `{SecFilingDocumentEvidenceParser.ParserId}` · link rule `{BreachDocumentLinker.RuleId}@{BreachDocumentLinker.RuleVersion}` · contract `{GateSixResolutionContract.Digest}` · archive `{DurableRoot}` read only · no network."));
        report.AppendLine();
        report.AppendLine(Inv($"Breaches linked: QUMU {breaches.Count(b => b.Breach.Cik == QumuCik)}, SHPW {breaches.Count(b => b.Breach.Cik == ShpwCik)}. Knowable instant = US close on t1 ({UsSession.SessionCloseUtc:hh\\:mm} UTC daylight, +1h standard) + {UsSession.PublicationDelay:hh\\:mm} publication delay, as `EodhdDailyPriceNormalizer` stamps `PublishedAtUtc`."));

        // ---------- pass 1: no companies held ----------

        await _fixture.ResetAsync();

        var unbound = await LandAllAsync(archiveRoot, filings, breaches, report, "Pass 1 — no company held");
        Assert.All(unbound.First, o => Assert.Equal(FilingLandingStatus.Landed, o.Status));
        Assert.All(unbound.Second, o => Assert.Equal(FilingLandingStatus.AlreadyLanded, o.Status));
        Assert.Equal(unbound.CensusAfterFirst, unbound.CensusAfterSecond);

        await using (var read = NewReadContext())
        {
            var links = await read.Determinations.AsNoTracking().Where(d => d.RuleId == BreachDocumentLinker.RuleId).ToListAsync();
            Assert.All(links, l => Assert.Contains("\ncompany-link=unresolved|", l.OutputCanonical, StringComparison.Ordinal));
            Assert.All(links, l => Assert.EndsWith("\nstate=EvidencedEvent", l.OutputCanonical, StringComparison.Ordinal));
        }

        // ---------- F8 pass: issuers held, and securities reported held for them (none created) ----------

        await _fixture.ResetAsync();
        await SeedCompaniesAsync();

        var secured = await LandAllAsync(
            archiveRoot,
            filings,
            breaches,
            report,
            "F8 pass — issuers held by exact CIK, two securities reported held per issuer (none created)",
            s => new FilingLandingHarness.SecuritiesHeldStore(s));

        Assert.All(secured.First, o => Assert.Equal(FilingLandingStatus.Landed, o.Status));
        Assert.All(secured.Second, o => Assert.Equal(FilingLandingStatus.AlreadyLanded, o.Status));
        Assert.Equal(secured.CensusAfterFirst, secured.CensusAfterSecond);

        await using (var read = NewReadContext())
        {
            var securedLines = (await read.Determinations.AsNoTracking().Where(d => d.RuleId == BreachDocumentLinker.RuleId).ToListAsync())
                .SelectMany(l => l.OutputCanonical.Split('\n'))
                .Where(x => x.StartsWith("security-link", StringComparison.Ordinal))
                .ToList();

            Assert.Equal(155, securedLines.Count);
            Assert.All(securedLines, x => Assert.EndsWith("]=unresolved|security=|reason=NoResolvedIdentifierAssertion", x, StringComparison.Ordinal));
            Assert.Equal(0, await read.Securities.CountAsync());
            Assert.Equal(0, await read.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM security_identifiers").SingleAsync());

            report.AppendLine();
            report.AppendLine(Inv($"F8 pass: {securedLines.Count} security lines, all `unresolved|security=|reason=NoResolvedIdentifierAssertion`; securities 0; security identifiers 0; every document landed."));
        }

        // ---------- pass 2: both issuers held by exact CIK ----------

        await _fixture.ResetAsync();
        await SeedCompaniesAsync();

        var bound = await LandAllAsync(archiveRoot, filings, breaches, report, "Pass 2 — QUMU and SHPW held by exact CIK (second landing: documents reversed, breaches reversed and duplicated)", permuteSecond: true);
        Assert.All(bound.First, o => Assert.Equal(FilingLandingStatus.Landed, o.Status));
        Assert.All(bound.Second, o => Assert.Equal(FilingLandingStatus.AlreadyLanded, o.Status));
        Assert.Equal(bound.CensusAfterFirst, bound.CensusAfterSecond);

        // ---------- F8: a conflicting duplicate breach is refused identically in both orders ----------

        await using (var harness = FilingLandingHarness.Create(_fixture, archiveRoot: archiveRoot))
        {
            var shpw = Documents.Last();
            var victim = breaches.Where(b => b.Breach.Cik == ShpwCik).OrderBy(b => b.Breach.Id.Value, StringComparer.Ordinal).First();
            var shifted = new KnowableBreach(victim.Breach, victim.KnowableAtUtc.AddDays(1));

            var forward = await harness.LandAsync(filings[shpw.Accession], ContentHash.Create(shpw.Sha256), [.. breaches, shifted]);
            var backward = await harness.LandAsync(filings[shpw.Accession], ContentHash.Create(shpw.Sha256), [shifted, .. Enumerable.Reverse(breaches)]);

            Assert.Equal(FilingLandingStatus.Refused, forward.Status);
            Assert.Equal(FilingLandingRefusal.ConflictingBreachInput, forward.Refusal);
            Assert.Equal((forward.Status, forward.Refusal, forward.Detail), (backward.Status, backward.Refusal, backward.Detail));
            Assert.Equal(bound.CensusAfterSecond, await CensusAsync());

            report.AppendLine();
            report.AppendLine(Inv($"F8 conflicting duplicate breach (one SHPW breach supplied again one day later), both orders: {forward.Status} / {forward.Refusal}, identical detail; census unchanged {bound.CensusAfterSecond}."));
        }

        // ---------- what was landed ----------

        await using (var read = NewReadContext())
        {
            var determinations = await read.Determinations.AsNoTracking().ToListAsync();
            var factSets = determinations.Where(d => d.RuleId == "sec-8k-document-evidence").ToList();
            var breachSeals = determinations.Where(d => d.RuleId == BreachSeal.RuleId).ToList();
            var links = determinations.Where(d => d.RuleId == BreachDocumentLinker.RuleId).ToList();
            var observations = await read.Observations.AsNoTracking().ToListAsync();
            var companies = await read.Companies.AsNoTracking().ToListAsync();

            Assert.Equal(10, factSets.Count);
            Assert.All(Documents, d => Assert.Single(factSets, f => f.Inputs.Single().Value == d.Sha256 && f.OutputContentHash.Value == d.F6wDigest));
            Assert.All(determinations, d => Assert.True(d.InputsHashMatchesInputs()));

            var expectedBreachSeals = breaches.Select(b => b.Breach.Id.Value).Distinct().Count();
            Assert.Equal(expectedBreachSeals, breachSeals.Count);
            Assert.All(breachSeals, s => Assert.Contains(breaches, b => b.Breach.Id == s.OutputContentHash));

            var expectedLinks = Documents.Sum(d => breaches.Count(b => b.Breach.Cik == d.Cik));
            Assert.Equal(expectedLinks, links.Count);

            var lines = links.Select(l => l.OutputCanonical.Split('\n')).ToList();
            var states = lines.Select(l => l[^1]).ToList();

            Assert.All(states, s => Assert.Contains(s, LinkStates));
            Assert.All(lines, l => Assert.Single(l, x => x.StartsWith("company-link=resolved|", StringComparison.Ordinal)));

            var exhibitLines = lines.SelectMany(l => l).Where(x => x.StartsWith("item=9.01|", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(exhibitLines);
            Assert.All(exhibitLines, x => Assert.EndsWith("|relation=NotEvaluated|dates=|admissibility=inadmissible-f6y-d2", x, StringComparison.Ordinal));

            var securityLines = lines.SelectMany(l => l).Where(x => x.StartsWith("security-link", StringComparison.Ordinal)).ToList();
            Assert.All(securityLines, x => Assert.EndsWith("]=unresolved|security=|reason=NoCandidateSecurity", x, StringComparison.Ordinal));

            var shpwLinks = links.Where(l => l.OutputCanonical.Contains("document=" + ShpwCik + "|", StringComparison.Ordinal)).ToList();
            Assert.Equal(5 * breaches.Count(b => b.Breach.Cik == ShpwCik), shpwLinks.Count);
            Assert.All(shpwLinks, l =>
            {
                var classes = l.OutputCanonical.Split('\n').Where(x => x.StartsWith("security-link", StringComparison.Ordinal)).ToList();

                // Two registered classes, two lines, distinguished by title; the symbol appears in neither.
                Assert.Equal(2, classes.Distinct(StringComparer.Ordinal).Count());
                Assert.DoesNotContain(classes, x => x.Contains("SHPW", StringComparison.Ordinal));
            });

            Assert.All(observations, o =>
            {
                Assert.Equal(FilingEvidenceFacts.SubjectKind, o.Subject.Kind);
                Assert.StartsWith("filing-document.", o.Attribute, StringComparison.Ordinal);
            });

            Assert.Equal(0, await read.Securities.CountAsync());
            Assert.Equal(0, await read.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM security_identifiers").SingleAsync());
            Assert.Equal(0, await read.ListingEvents.CountAsync());
            Assert.Equal(0, await read.QuarantinedPayloads.CountAsync());
            Assert.Equal(2, companies.Count);
            Assert.DoesNotContain(determinations, d => d.RuleId.StartsWith("event-date-intersection", StringComparison.Ordinal));

            var temporallyLinked = links.Where(l => l.OutputCanonical.EndsWith("\nstate=TemporallyLinked", StringComparison.Ordinal)).ToList();

            report.AppendLine();
            report.AppendLine("## Census after pass 2");
            report.AppendLine();
            report.AppendLine("| Object | Count |");
            report.AppendLine("|---|---:|");
            report.AppendLine(Inv($"| Fact-set seals (`sec-8k-document-evidence@1`) | {factSets.Count} |"));
            report.AppendLine(Inv($"| Breach seals (`gate6.breach@1`) | {breachSeals.Count} |"));
            report.AppendLine(Inv($"| Breach × document links (`gate6.breach-evidence-link@2`) | {links.Count} |"));
            var factLines = factSets.SelectMany(f => f.OutputCanonical.Split('\n').Skip(1)).ToList();
            Assert.All(factSets, f => Assert.Equal(FilingFactDigest.Header, f.OutputCanonical.Split('\n')[0]));
            Assert.Equal(observations.Count, factLines.Count(l => l.StartsWith("filing-document.", StringComparison.Ordinal)));

            // F8 regression invariants, pinned to the F7 census.
            Assert.Equal(322, factLines.Count);
            Assert.Equal(254, observations.Count);
            Assert.Equal(68, factLines.Count(l => l.StartsWith("filing.", StringComparison.Ordinal)));
            Assert.Equal(16, breachSeals.Count);
            Assert.Equal(80, links.Count);
            Assert.Equal(78, states.Count(x => x == "state=CompanyBound"));
            Assert.Equal(2, states.Count(x => x == "state=TemporallyLinked"));

            report.AppendLine(Inv($"| Facts sealed in the ten fact sets (all attributes) | {factLines.Count} |"));
            report.AppendLine(Inv($"| — of which `filing-document.*` (also landed as observations) | {factLines.Count(l => l.StartsWith("filing-document.", StringComparison.Ordinal))} |"));
            report.AppendLine(Inv($"| — of which `filing.*` index metadata (seal only) | {factLines.Count(l => l.StartsWith("filing.", StringComparison.Ordinal))} |"));
            report.AppendLine(Inv($"| Largest fact-set canonical text (characters) | {factSets.Max(f => f.OutputCanonical.Length)} |"));
            report.AppendLine(Inv($"| Largest link canonical text (characters) | {links.Max(l => l.OutputCanonical.Length)} |"));
            report.AppendLine(Inv($"| Determinations, all rules | {determinations.Count} |"));
            report.AppendLine(Inv($"| Document-fact observations (`filing-document.*`) | {observations.Count} |"));
            report.AppendLine(Inv($"| Distinct observation subjects | {observations.Select(o => o.Subject.Identifier).Distinct().Count()} |"));
            report.AppendLine(Inv($"| Company links resolved (link rows) | {lines.Count(l => l.Any(x => x.StartsWith("company-link=resolved|", StringComparison.Ordinal)))} |"));
            report.AppendLine(Inv($"| Security link lines, all unresolved | {securityLines.Count} (unresolved {securityLines.Count(x => x.Contains("]=unresolved|", StringComparison.Ordinal))}) |"));
            report.AppendLine(Inv($"| Item 9.01 lines, all inadmissible | {exhibitLines.Count} |"));
            report.AppendLine(Inv($"| Links by state | EvidencedEvent {states.Count(s => s == "state=EvidencedEvent")} · CompanyBound {states.Count(s => s == "state=CompanyBound")} · TemporallyLinked {states.Count(s => s == "state=TemporallyLinked")} · Resolved 0 |"));
            report.AppendLine(Inv($"| Rule C selections persisted (`event-date-intersection`) | {determinations.Count(d => d.RuleId.StartsWith("event-date-intersection", StringComparison.Ordinal))} |"));
            report.AppendLine(Inv($"| Companies / securities / security identifiers / listing events / quarantined payloads | {companies.Count} / 0 / 0 / 0 / 0 |"));
            report.AppendLine(Inv($"| Processed-action claims | {await read.ProcessedActions.CountAsync()} |"));
            report.AppendLine();
            report.AppendLine("## Temporally linked (S4) links");
            report.AppendLine();
            report.AppendLine("| Breach | Document | Item lines inside the interval |");
            report.AppendLine("|---|---|---|");

            foreach (var link in temporallyLinked.OrderBy(l => l.OutputCanonical, StringComparer.Ordinal))
            {
                var l = link.OutputCanonical.Split('\n');
                var breach = breaches.Single(b => "breach=" + b.Breach.Id.Value == l[2]).Breach;
                report.AppendLine(Inv(
                    $"| {breach.SeriesKey} {Date(breach.Interval.From)}→{Date(breach.Interval.To)} | `{l[3]["document=".Length..]}` | {string.Join("<br>", l.Where(x => x.StartsWith("item=", StringComparison.Ordinal) && x.Contains("relation=InsideInterval", StringComparison.Ordinal)).Select(x => "`" + x + "`"))} |"));
            }

            report.AppendLine();
            report.AppendLine("## Fact-set digests");
            report.AppendLine();
            report.AppendLine("| Member | Accession | Document SHA-256 | Stored output hash | F6w digest | Equal |");
            report.AppendLine("|---|---|---|---|---|---|");

            foreach (var d in Documents)
            {
                var seal = factSets.Single(f => f.Inputs.Single().Value == d.Sha256);
                report.AppendLine(Inv($"| {d.Label} | `{d.Accession}` | `{d.Sha256}` | `{seal.OutputContentHash.Value}` | `{d.F6wDigest}` | {(seal.OutputContentHash.Value == d.F6wDigest ? "yes" : "NO")} |"));
            }
        }

        // ---------- the archive is exactly as it was ----------

        Assert.All(Documents, d => Assert.Equal(hashesBefore[d.Sha256], Hex(File.ReadAllBytes(PayloadPath(archiveRoot, d.Sha256)))));
        Assert.All(Documents, d => Assert.Equal(sidecarsBefore[d.Sha256], Hex(File.ReadAllBytes(Path.ChangeExtension(PayloadPath(archiveRoot, d.Sha256), ".json")))));

        report.AppendLine();
        report.AppendLine("Payload and sidecar SHA-256 re-verified after both passes: unchanged (10/10, 10/10).");

        File.WriteAllText(Path.Combine(root, Report), report.ToString());
    }

    private async Task<(List<FilingLandingOutcome> First, List<FilingLandingOutcome> Second, (int, int, int, int, int) CensusAfterFirst, (int, int, int, int, int) CensusAfterSecond)> LandAllAsync(
        string archiveRoot,
        Dictionary<string, FilingPointer> filings,
        List<KnowableBreach> breaches,
        StringBuilder report,
        string title,
        Func<AI.Investment.Application.Abstractions.IFilingEvidenceLandingStore, AI.Investment.Application.Abstractions.IFilingEvidenceLandingStore>? decorateStore = null,
        bool permuteSecond = false)
    {
        var knowable = breaches;
        var first = new List<FilingLandingOutcome>();
        var second = new List<FilingLandingOutcome>();

        await using (var harness = FilingLandingHarness.Create(_fixture, archiveRoot: archiveRoot, decorateStore: decorateStore))
        {
            foreach (var d in Documents)
            {
                first.Add(await harness.LandAsync(filings[d.Accession], ContentHash.Create(d.Sha256), [.. knowable]));
            }
        }

        var afterFirst = await CensusAsync();

        await using (var harness = FilingLandingHarness.Create(_fixture, archiveRoot: archiveRoot, decorateStore: decorateStore))
        {
            // F8: with permuteSecond the documents land in reverse order with the breach list reversed and duplicated;
            // results are recorded back in document order so the report rows line up.
            var order = permuteSecond ? Documents.Reverse().ToArray() : Documents;
            KnowableBreach[] secondBreaches = permuteSecond ? [.. Enumerable.Reverse(knowable), .. knowable] : [.. knowable];
            var byAccession = new Dictionary<string, FilingLandingOutcome>(StringComparer.Ordinal);

            foreach (var d in order)
            {
                byAccession.Add(d.Accession, await harness.LandAsync(filings[d.Accession], ContentHash.Create(d.Sha256), secondBreaches));
            }

            second.AddRange(Documents.Select(d => byAccession[d.Accession]));
        }

        var afterSecond = await CensusAsync();

        report.AppendLine();
        report.AppendLine(Inv($"## {title}"));
        report.AppendLine();
        report.AppendLine("| # | Member | Accession | Landing 1 | Seals | Observations | Landing 2 | Seals held | Observations held |");
        report.AppendLine("|---|---|---|---|---:|---:|---|---:|---:|");

        for (var i = 0; i < Documents.Length; i++)
        {
            report.AppendLine(Inv(
                $"| {i + 1} | {Documents[i].Label} | `{Documents[i].Accession}` | {first[i].Status} | {first[i].SealsRecorded} | {first[i].ObservationsRecorded} | {second[i].Status} | {second[i].Plan?.SealsAlreadyHeld} | {second[i].Plan?.ObservationsAlreadyHeld} |"));
        }

        report.AppendLine();
        report.AppendLine(Inv($"Census (fact sets, breach seals, links, observations, claims) after landing 1: {afterFirst}; after landing 2: {afterSecond}."));

        return (first, second, afterFirst, afterSecond);
    }

    private async Task SeedCompaniesAsync()
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        context.Companies.Add(Company.Create(CompanyId.New(), "Qumu Corp", FilingLandingHarness.Now, cik: Cik.Create(QumuCik)));
        context.Companies.Add(Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", FilingLandingHarness.Now, cik: Cik.Create(ShpwCik)));

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(FilingLandingHarness.Now)))
        {
            await context.SaveChangesAsync();
        }
    }

    private async Task<(int FactSets, int Breaches, int Links, int Observations, int Claims)> CensusAsync()
    {
        await using var read = NewReadContext();

        return (
            await read.Determinations.CountAsync(d => d.RuleId == "sec-8k-document-evidence"),
            await read.Determinations.CountAsync(d => d.RuleId == BreachSeal.RuleId),
            await read.Determinations.CountAsync(d => d.RuleId == BreachDocumentLinker.RuleId),
            await read.Observations.CountAsync(),
            await read.ProcessedActions.CountAsync());
    }

    private AppDbContext NewReadContext() => _fixture.CreateContext(new ScopedWriteAuthorization());

    private static string PayloadPath(string archiveRoot, string sha) => Path.Combine(archiveRoot, sha[..2], sha[2..4], sha + ".bin");

    private static Dictionary<string, FilingPointer> HeldFilings(string root)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, PointerFixture)));

        return fixture.RootElement.GetProperty("Pointers").EnumerateArray()
            .Select(p => FilingPointer.Parse(
                p.GetProperty("Cik").GetString(),
                p.GetProperty("AccessionNumber").GetString(),
                p.GetProperty("PrimaryDocument").GetString(),
                p.GetProperty("Form").GetString(),
                p.GetProperty("FilingDate").GetString(),
                p.GetProperty("ReportDate").GetString(),
                p.GetProperty("AcceptanceDateTime").GetString(),
                p.GetProperty("Items").GetString()))
            .Where(p => p.IsEligible)
            .ToDictionary(p => p.Filing!.Key.AccessionNumber, p => p.Filing!, StringComparer.Ordinal);
    }

    private static List<KnowableBreach> HeldBreaches(string root)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, BreachFixture)));

        return fixture.RootElement.GetProperty("Breaches").EnumerateArray()
            .Where(b => b.GetProperty("Label").GetString() is "QUMU" or "SHPW")
            .Select(b =>
            {
                var breach = new BreachReference(
                    b.GetProperty("Cik").GetString()!,
                    b.GetProperty("SeriesKey").GetString()!,
                    ContentHash.Create(b.GetProperty("SeriesPayloadSha256").GetString()!),
                    DateOnly.Parse(b.GetProperty("From").GetString()!, CultureInfo.InvariantCulture),
                    DateOnly.Parse(b.GetProperty("To").GetString()!, CultureInfo.InvariantCulture));

                return new KnowableBreach(breach, KnowableAt(breach.Interval.To));
            })
            .ToList();
    }

    /// <summary>The <c>PublishedAtUtc</c> the EODHD normaliser gives the close of <paramref name="session"/>.</summary>
    private static DateTime KnowableAt(DateOnly session)
    {
        var tradingDate = session.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        return tradingDate + UsEquitySessionCalendar.CloseOn(UsSession, tradingDate) + UsSession.PublicationDelay;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
