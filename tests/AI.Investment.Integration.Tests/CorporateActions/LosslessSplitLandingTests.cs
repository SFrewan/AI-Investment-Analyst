using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;
using DomainKind = AI.Investment.Domain.CorporateActions.CorporateActionType;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// The DOM architecture gate, on the evidence-backed subset: identity, then lossless landing, then
/// exact reproduction of the archived split semantics.
/// </summary>
/// <remarks>
/// <para>
/// The nineteen rows below are the real corpus, and they are now <strong>read from the archived
/// bytes</strong>: <see cref="DurableSplitArchive"/> resolves the tracked archive through the
/// production <c>RawArchiveRoot</c>, verifies every document against the manifest's size and
/// SHA-256, and parses the halves with the production <c>@2</c> parser. DOM-3B could not do this,
/// because the only copy of the archive was a build-output directory that git ignores and a clean
/// removes; a harness reading it would have asserted nothing the first time anyone rebuilt.
/// </para>
/// <para>
/// <strong>The transcription is kept as the pin, not as the source.</strong>
/// <see cref="PinnedSplits"/> is DOM-3B's table exactly as DOM-3B wrote it, and
/// <c>The_durable_archive_reproduces_the_DOM_3B_corpus_exactly</c> asserts the bytes still produce
/// it row for row. Deleting it would have removed the only thing that can detect the archive
/// drifting away from what the sealed stage measured; keeping it as the authority would have left
/// two sources of truth free to disagree in silence.
/// </para>
/// <para>
/// <strong>Two of the nineteen are the whole reason the contract was versioned:</strong> HOFV.US is
/// 1/22 and SEEL.US 2023-11-28 is 1/30. The legacy store holds 0.0454545454545455 and
/// 0.0333333333333333 for them, neither of which multiplied by its denominator gives one.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class LosslessSplitLandingTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");

    /// <summary>One archived split: the symbol, its effective date and the vendor's exact halves.</summary>
    private sealed record ArchivedSplit(string Symbol, string Effective, decimal Numerator, decimal Denominator);

    /// <summary>One identity-backed symbol: CIK plus the evidenced series extent.</summary>
    private sealed record IdentifiedSymbol(string Symbol, string Cik, string SeriesFirst, string SeriesLast);

    private static readonly IdentifiedSymbol[] Symbols =
    [
        new("AXDX.US", "0000727207", "2021-09-01", "2025-05-15"),
        new("BIOR.US", "0001580063", "2021-09-01", "2026-03-27"),
        new("BRDS.US", "0001861449", "2021-09-01", "2024-02-21"),
        new("CFMS.US", "0001305773", "2021-09-01", "2023-09-14"),
        new("CLRD.US", "0000895665", "2021-09-01", "2026-08-31"),
        new("CYRN.US", "0001084577", "2021-09-01", "2023-05-05"),
        new("DM.US", "0001754820", "2021-09-01", "2025-04-01"),
        new("HOFV.US", "0001708176", "2021-09-01", "2026-01-02"),
        new("MDP.US", "0000065011", "2021-09-01", "2021-12-02"),
        new("MRSN.US", "0001442836", "2021-09-01", "2026-01-05"),
        new("NVEE.US", "0001532961", "2021-09-01", "2025-08-01"),
        new("NXTP.US", "0001372183", "2021-09-01", "2026-08-31"),
        new("SEEL.US", "0001017491", "2021-09-01", "2024-11-18"),
        new("SOND.US", "0001819395", "2021-09-01", "2026-01-23"),
        new("STAF.US", "0001499717", "2021-09-01", "2025-07-18"),
    ];

    /// <summary>
    /// DOM-3B's transcription, byte for byte. The regression pin, never the source.
    /// </summary>
    private static readonly ArchivedSplit[] PinnedSplits =
    [
        new("AXDX.US", "2023-07-12", 1m, 10m),
        new("BIOR.US", "2023-01-03", 1m, 25m),
        new("BIOR.US", "2024-10-18", 1m, 10m),
        new("BRDS.US", "2023-05-19", 1m, 25m),
        new("CFMS.US", "2022-11-10", 1m, 25m),
        new("CLRD.US", "2021-09-21", 1749m, 1000m),
        new("CYRN.US", "2022-02-09", 1m, 20m),
        new("DM.US", "2024-06-11", 1m, 10m),
        new("HOFV.US", "2022-12-27", 1m, 22m),
        new("MDP.US", "2021-11-18", 2m, 1m),
        new("MRSN.US", "2025-07-28", 1m, 25m),
        new("NVEE.US", "2024-10-11", 4m, 1m),
        new("NXTP.US", "2023-01-06", 1m, 20m),
        new("SEEL.US", "2023-11-28", 1m, 30m),
        new("SEEL.US", "2024-05-16", 1m, 8m),
        new("SEEL.US", "2024-09-27", 1m, 16m),
        new("SOND.US", "2023-09-21", 1m, 20m),
        new("STAF.US", "2022-06-24", 1m, 10m),
        new("STAF.US", "2024-06-26", 1m, 10m),
    ];

    /// <summary>
    /// The corpus every test below lands: read from the durable archive, never transcribed.
    /// </summary>
    /// <remarks>
    /// A field initialiser rather than a fixture, and deliberately so. If the archive is missing, a
    /// document fails verification or a ratio cannot be parsed, <see cref="DurableSplitArchive"/>
    /// throws and every test in this class fails loudly with the reason. The alternative - a
    /// harness that notices the evidence is gone and quietly asserts less - is precisely the
    /// failure mode this stage exists to remove.
    /// </remarks>
    private static readonly ArchivedSplit[] Splits = ReadFromDurableArchive();

    /// <summary>Projects the verified archive onto the identity-backed symbols.</summary>
    private static ArchivedSplit[] ReadFromDurableArchive()
    {
        var identified = Symbols.Select(symbol => symbol.Symbol).ToHashSet(StringComparer.Ordinal);

        return
        [
            .. DurableSplitArchive.Read().Splits
                .Where(row => identified.Contains(row.Symbol))
                .Select(row => new ArchivedSplit(
                    row.Symbol,
                    row.Effective.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    row.Ratio.Numerator,
                    row.Ratio.Denominator))
        ];
    }

    private readonly PostgresFixture _fixture;

    public LosslessSplitLandingTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class ContextUnitOfWork(AppDbContext context) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            context.SaveChangesAsync(cancellationToken);
    }

    private sealed class FixedTestClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed class FixedTestCorrelation : ICorrelationContext
    {
        public CorrelationId Current { get; } = CorrelationId.New();
    }

    private sealed class PermissiveContext : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PolicyContext.Create(
                "IntegrationTest",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }

    private static ActionGateway Gateway(AppDbContext context, ScopedWriteAuthorization authorization) =>
        new(
            new PolicyEngine(),
            new PermissiveContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            new FixedTestClock(Now));

    /// <summary>The archived document's content hash for a symbol. Synthetic but stable.</summary>
    private static ContentHash ArchiveHash(string symbol) =>
        ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes($"eodhd-splits-document:{symbol}"));

    /// <summary>Publication: the effective session close, as the splits normaliser stamps it.</summary>
    private static DateTime PublishedAt(string effective) =>
        DateTime.SpecifyKind(DateOnly.Parse(effective).ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

    private async Task MaterializeIdentitiesAsync()
    {
        foreach (var symbol in Symbols)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var context = _fixture.CreateContext(authorization);

            var materializer = new SecurityMasterMaterializer(
                new CompanyRepository(context),
                new SecurityRepository(context),
                new ContextUnitOfWork(context),
                Gateway(context, authorization),
                new FixedTestCorrelation(),
                new FixedTestClock(Now));

            var plan = new SymbolMaterialization(
                symbol.Symbol,
                symbol.Cik,
                IdentityEvidenceCategory.SufficientForSecurityAndIdentifier,
                "issuer-stated-security-identity with a held series",
                DateOnly.Parse(symbol.SeriesFirst),
                DateOnly.Parse(symbol.SeriesLast),
                Splits.Count(s => s.Symbol == symbol.Symbol));

            var result = await materializer.MaterializeAsync(plan, $"ISSUER {symbol.Cik}");

            Assert.True(
                result.Outcome is MaterializationOutcome.Created or MaterializationOutcome.AlreadyPresent,
                $"{symbol.Symbol}: {result.Outcome} - {result.Detail}");
        }
    }

    private async Task<List<CorporateActionLandingResult>> LandAsync()
    {
        var results = new List<CorporateActionLandingResult>();

        foreach (var split in Splits)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var context = _fixture.CreateContext(authorization);

            var resolver = new SecurityResolver(new SecurityRepository(context));
            var store = new EfCorporateActionStore(context);

            var resolution = await resolver.ResolveAsync(
                SecurityIdentifierKind.VendorSymbol,
                split.Symbol,
                EodhdEod,
                PublishedAt(split.Effective));

            if (!resolution.IsResolved)
            {
                results.Add(CorporateActionLandingResult.Refused(
                    CorporateActionLandingOutcome.IdentityUnresolved, split.Symbol));
                continue;
            }

            // The @2 candidate: exact halves from the archive, validated by the @2 rule.
            var candidate = new CorporateActionCandidateV2(
                resolution.SecurityId,
                split.Numerator < split.Denominator ? WireKind.ReverseSplit : WireKind.Split,
                new SplitRatioHalves(split.Numerator, split.Denominator),
                null,
                DateOnly.Parse(split.Effective),
                null,
                null,
                EodhdSplits,
                $"{split.Symbol}:{split.Effective}",
                ArchiveHash(split.Symbol));

            var verdict = CorporateActionV2Rule.Validate(candidate);
            Assert.True(verdict.IsAccepted, $"{split.Symbol} {split.Effective}: {string.Join(",", verdict.Refusals)}");

            var translated = CorporateActionTranslation.TranslateV2(
                candidate, PublishedAt(split.Effective), Now);

            Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

            var action = translated.Action!;

            var held = await store.FindByFingerprintAsync(action.DeduplicationFingerprint);

            if (held is not null)
            {
                results.Add(new CorporateActionLandingResult(
                    CorporateActionLandingOutcome.Duplicate, null, held.Id, split.Symbol));
                continue;
            }

            // Through the seam: policy, kill switch, idempotency, audit, authorisation, then append.
            var proposal = ActionProposal.Create(
                CorrelationId.New(),
                Capability.ReferenceDataManagement,
                ActionType.Create(CorporateActionLandingService.LandingActionType),
                ActionTarget.Create("Security", action.SecurityId.ToString()),
                new LandingParameters(split.Symbol, split.Effective),
                ActionEconomics.NoFinancialEffect(),
                ProposedBy.Service("DOM3B"),
                "corporate-action:" + action.DeduplicationFingerprint,
                Now);

            var outcome = await Gateway(context, authorization)
                .DispatchAsync(proposal, async ct =>
                {
                    await store.AppendAsync(action, ct);
                    return action;
                });

            results.Add(outcome.WasExecuted
                ? new CorporateActionLandingResult(CorporateActionLandingOutcome.Accepted, action, null, split.Symbol)
                : CorporateActionLandingResult.Refused(CorporateActionLandingOutcome.DeniedByPolicy, outcome.Reason));
        }

        return results;
    }

    private sealed record LandingParameters(string Symbol, string Effective) : IActionParameters
    {
        public string Describe() => $"land split for {Symbol} effective {Effective}";
    }

    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The archived bytes still produce DOM-3B's corpus, row for row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not a <c>SkippableFact</c>: it touches no database, and the condition it guards against -
    /// the evidence being gone or changed - must never be reported as a skip.
    /// </para>
    /// <para>
    /// The comparison is on the halves as decimals, which in .NET compare by value and not by
    /// scale, so the archive's <c>1.000000/10.000000</c> equals the pinned <c>1/10</c>. That is the
    /// same insensitivity <c>SplitRatioHalves.Canonical</c> relies on, and it is asserted here too:
    /// if scale ever started to matter, the <c>@2</c> hashes would move and this would say so.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_durable_archive_reproduces_the_DOM_3B_corpus_exactly()
    {
        var archive = DurableSplitArchive.Read();

        // The manifest's own rule, recomputed from the bytes, reproduces the digest it declares.
        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);
        Assert.Equal(74, archive.DocumentCount);
        Assert.Equal(74, archive.Documents.Count);

        // 73 symbols carry splits; the 74th document is the empty response, bound to no symbol.
        Assert.Equal(73, archive.Documents.Count(document => document.SubjectIdentifier is not null));
        Assert.Single(archive.Documents, document => document.SubjectIdentifier is null);
        Assert.Equal(95, archive.Splits.Count);

        // And the identity-backed projection is DOM-3B's nineteen, in order, unchanged.
        Assert.Equal(PinnedSplits.Length, Splits.Length);

        for (var index = 0; index < PinnedSplits.Length; index++)
        {
            var pinned = PinnedSplits[index];
            var read = Splits[index];

            Assert.Equal(pinned.Symbol, read.Symbol);
            Assert.Equal(pinned.Effective, read.Effective);
            Assert.Equal(pinned.Numerator, read.Numerator);
            Assert.Equal(pinned.Denominator, read.Denominator);

            Assert.Equal(
                new SplitRatioHalves(pinned.Numerator, pinned.Denominator).Canonical,
                new SplitRatioHalves(read.Numerator, read.Denominator).Canonical);
        }
    }

    /// <summary>
    /// The archive the harness reads is the tracked one, never a build output.
    /// </summary>
    /// <remarks>
    /// The point of DOM-3C's preservation work is that this location survives a clean, so a harness
    /// that drifted back to <c>bin/</c> would quietly undo it. The assertion is on the resolved
    /// path rather than on configuration, because configuration is what drifted last time.
    /// </remarks>
    [Fact]
    public void The_harness_reads_the_durable_archive_and_not_a_build_output()
    {
        var location = DurableSplitArchive.Location();
        var expected = Path.Combine(DurableSplitArchive.Anchor(), "src", "AI.Investment.Api", "archive");

        Assert.Equal(expected, location.TrimEnd(Path.DirectorySeparatorChar));

        foreach (var segment in location.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            Assert.NotEqual("bin", segment);
            Assert.NotEqual("obj", segment);
            Assert.NotEqual("artifacts", segment);
        }

        Assert.True(File.Exists(DurableSplitArchive.ManifestPath()));
    }

    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task The_nineteen_evidence_backed_splits_land_and_reproduce_exactly()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentitiesAsync();

        var results = await LandAsync();

        // §14 accounting.
        Assert.Equal(19, results.Count);
        Assert.Equal(19, results.Count(r => r.Outcome == CorporateActionLandingOutcome.Accepted));
        Assert.DoesNotContain(results, r => r.Outcome == CorporateActionLandingOutcome.IdentityUnresolved);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var stored = await reader.CorporateActions.AsNoTracking().ToListAsync();

        Assert.Equal(19, stored.Count);

        // §16: RAW ARCHIVE vs CorporateAction, exactly, for every one.
        foreach (var split in Splits)
        {
            var effective = DateOnly.Parse(split.Effective);

            var matches = stored.Where(a => a.EffectiveDate == effective).ToList();
            var expectedReverse = split.Numerator < split.Denominator;

            var action = Assert.Single(
                matches,
                a => a.SplitNewShares == split.Numerator && a.SplitOldShares == split.Denominator);

            // Exact equality on every dimension the gate names. No tolerance anywhere.
            Assert.Equal(split.Numerator, action.SplitNewShares);
            Assert.Equal(split.Denominator, action.SplitOldShares);
            Assert.Equal(effective, action.EffectiveDate);
            Assert.Equal(expectedReverse, action.SplitRatio!.IsReverse);
            Assert.Equal(
                expectedReverse ? DomainKind.ReverseSplit : DomainKind.Split,
                action.Type);
            Assert.Equal("corporate-action@2", action.NormalizationRule);

            // The archived proportion survives the round-trip through numeric(28,10) exactly.
            Assert.Equal(
                split.Numerator,
                action.SplitOldShares!.Value * action.SplitNewShares!.Value / split.Denominator);
        }
    }

    /// <summary>
    /// The two ratios the legacy quotient could not represent, now exact in the database.
    /// </summary>
    [SkippableFact]
    public async Task The_two_previously_lossy_ratios_are_now_exact()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentitiesAsync();
        await LandAsync();

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var hofv = await reader.CorporateActions.AsNoTracking()
            .SingleAsync(a => a.EffectiveDate == new DateOnly(2022, 12, 27));

        Assert.Equal(1m, hofv.SplitNewShares);
        Assert.Equal(22m, hofv.SplitOldShares);
        Assert.Equal(1m, hofv.SplitNewShares!.Value * 22m / hofv.SplitOldShares!.Value);
        Assert.NotEqual(1m, 0.0454545454545455m * 22m);

        var seel = await reader.CorporateActions.AsNoTracking()
            .SingleAsync(a => a.EffectiveDate == new DateOnly(2023, 11, 28));

        Assert.Equal(1m, seel.SplitNewShares);
        Assert.Equal(30m, seel.SplitOldShares);
        Assert.NotEqual(1m, 0.0333333333333333m * 30m);
    }

    /// <summary>Re-running the same corpus appends nothing.</summary>
    [SkippableFact]
    public async Task A_second_landing_run_creates_no_further_rows()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentitiesAsync();
        await LandAsync();

        var second = await LandAsync();

        Assert.Equal(19, second.Count(r => r.Outcome == CorporateActionLandingOutcome.Duplicate));
        Assert.DoesNotContain(second, r => r.Outcome == CorporateActionLandingOutcome.Accepted);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(19, await reader.CorporateActions.CountAsync());
    }

    /// <summary>
    /// SEEL.US carries three splits. The adjustment determination composes them in effective-date
    /// order, from the corporate actions rather than from any observation.
    /// </summary>
    [SkippableFact]
    public async Task A_split_adjustment_determination_is_produced_from_the_landed_actions()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentitiesAsync();
        await LandAsync();

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        var seel = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", EodhdEod,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(seel.IsResolved);

        var actions = await context.CorporateActions.AsNoTracking()
            .Where(a => a.SecurityId == seel.SecurityId!.Value)
            .ToListAsync();

        Assert.Equal(3, actions.Count);

        var plan = SplitAdjustmentPlan.Build(seel.SecurityId!.Value, Now, actions);

        Assert.False(plan.IsRefused);
        Assert.Equal("2023-11-28=1/30;2024-05-16=1/8;2024-09-27=1/16", plan.CanonicalOutput());

        // Point in time: as at the start of 2024 only the first had been published.
        var earlier = SplitAdjustmentPlan.Build(
            seel.SecurityId!.Value, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), actions);

        Assert.Equal("2023-11-28=1/30", earlier.CanonicalOutput());

        // And the determination reproduces byte-identically from the same inputs.
        var first = SplitAdjustmentDetermination.From(plan, actions, Now);
        var again = SplitAdjustmentDetermination.From(plan, actions, Now.AddHours(1));

        Assert.Equal(first.OutputCanonical, again.OutputCanonical);
        Assert.Equal(first.InputsHash, again.InputsHash);
    }
}
