using System.Globalization;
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
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using DomainKind = AI.Investment.Domain.CorporateActions.CorporateActionType;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// DOM-4G: the three candidates DOM-4F proved, landed on top of DOM-4D's sixty-five.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Three, derived rather than named.</strong> The landing scope is the set difference between
/// what the production resolver resolves today and what DOM-4D actually landed. If that difference is
/// not exactly three the stage stops before landing anything, because a scope nobody derived is a scope
/// nobody bounded.
/// </para>
/// <para>
/// <strong>The existing sixty-five are rebuilt first, and required to be exact.</strong> No prior test
/// database state is assumed. The cumulative identity of DOM-3A, DOM-4A, DOM-4B, DOM-4C and DOM-4F is
/// materialised from the declarations, the sixty-five are landed through the DOM-2 seam, and only then
/// are the three added - so the cumulative total is measured rather than asserted from a prior run.
/// </para>
/// <para>
/// <strong>Nothing writes directly.</strong> Each landing goes candidate → V2 rule → translation →
/// <c>ActionProposal</c> → <c>ActionGateway</c> → append, exactly as DOM-2 built it and DOM-4D used it.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4gIncrementalLandingTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The knowledge instant the determinations are computed at, as DOM-4D and DOM-4E used.</summary>
    private static readonly DateTime EvaluationInstant = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly PostgresFixture _fixture;

    public Dom4gIncrementalLandingTests(PostgresFixture fixture) => _fixture = fixture;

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

    private sealed record LandingParameters(string Symbol, string Effective) : IActionParameters
    {
        public string Describe() => $"land split for {Symbol} effective {Effective}";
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

    /// <summary>One candidate whose Security resolves at its own event date.</summary>
    private sealed record Landing(
        string VendorSymbol,
        DateOnly Effective,
        SplitRatioHalves Ratio,
        string ArchiveSha256,
        SecurityId SecurityId);

    private async Task MaterializeIdentityAsync()
    {
        foreach (var identity in Dom4dLandingSet.CumulativeIdentity(includeDom4f: true))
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

            await materializer.MaterializeAsync(
                new SymbolMaterialization(
                    identity.VendorSymbol,
                    identity.Cik,
                    identity.HasVendorSeries
                        ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                        : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                    identity.Stage + ": evidence-backed instrument identity",
                    identity.SeriesFirst,
                    identity.SeriesLast,
                    0),
                identity.IssuerName,
                identity.IssuerClaims);
        }
    }

    /// <summary>Every corpus candidate whose Security resolves as at its own event date.</summary>
    private async Task<(List<Landing> Resolved, List<string> Unresolved)> ResolveAsync()
    {
        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true)
            .ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);

        var halves = Dom4dLandingSet.ArchiveHalves();

        var resolved = new List<Landing>();
        var unresolved = new List<string>();

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var (symbol, eventDate) in Dom4dLandingSet.Corpus())
        {
            var key = Dom4dLandingSet.Key(symbol, eventDate);

            if (!identities.TryGetValue(symbol, out var identity))
            {
                unresolved.Add(key);

                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;
            var resolution = await resolver.ResolveAsync(kind, value, source, Dom4dLandingSet.PublishedAt(eventDate));

            if (!resolution.IsResolved || resolution.SecurityId is not { } securityId)
            {
                unresolved.Add(key);

                continue;
            }

            Assert.True(halves.ContainsKey(key), $"no verified archive entry for {key}");

            var (ratio, sha) = halves[key];

            resolved.Add(new Landing(symbol, eventDate, ratio, sha, securityId));
        }

        return (resolved, unresolved);
    }

    /// <summary>Lands one candidate through the DOM-2 seam. Duplicate when the fingerprint is held.</summary>
    private async Task<CorporateActionLandingOutcome> LandAsync(Landing landing)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        var store = new EfCorporateActionStore(context);

        var candidate = new CorporateActionCandidateV2(
            landing.SecurityId,
            landing.Ratio.Numerator < landing.Ratio.Denominator ? WireKind.ReverseSplit : WireKind.Split,
            landing.Ratio,
            null,
            landing.Effective,
            null,
            null,
            Dom4dLandingSet.EodhdSplits,
            $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}",
            ContentHash.Create(landing.ArchiveSha256));

        var verdict = CorporateActionV2Rule.Validate(candidate);

        Assert.True(verdict.IsAccepted, $"{landing.VendorSymbol} {landing.Effective}: {string.Join(",", verdict.Refusals)}");

        var translated = CorporateActionTranslation.TranslateV2(
            candidate, Dom4dLandingSet.PublishedAt(landing.Effective), Now);

        Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

        var action = translated.Action!;

        if (await store.FindByFingerprintAsync(action.DeduplicationFingerprint) is not null)
        {
            return CorporateActionLandingOutcome.Duplicate;
        }

        var proposal = ActionProposal.Create(
            CorrelationId.New(),
            Capability.ReferenceDataManagement,
            ActionType.Create(CorporateActionLandingService.LandingActionType),
            ActionTarget.Create("Security", action.SecurityId.ToString()),
            new LandingParameters(landing.VendorSymbol, landing.Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service("DOM4G"),
            "corporate-action:" + action.DeduplicationFingerprint,
            Now);

        var outcome = await Gateway(context, authorization).DispatchAsync(proposal, async ct =>
        {
            await store.AppendAsync(action, ct);

            return action;
        });

        return outcome.WasExecuted
            ? CorporateActionLandingOutcome.Accepted
            : CorporateActionLandingOutcome.DeniedByPolicy;
    }

    /// <summary>The DOM-4D landed set, as its own declaration records it.</summary>
    private static HashSet<string> PriorLanded() =>
        Dom4dLandingSet.DeclaredLandings()
            .Select(entry => Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective))
            .ToHashSet(StringComparer.Ordinal);

    // ---- §2 the delta ------------------------------------------------------------------------------

    /// <summary>
    /// The incremental scope is the set difference, and it is exactly three.
    /// </summary>
    /// <remarks>
    /// Derived, never named: what resolves today minus what DOM-4D landed. The symbols are then
    /// checked against DOM-4F's own evidence declaration, so two independent derivations have to agree
    /// before anything is landed.
    /// </remarks>
    [SkippableFact]
    public async Task The_incremental_scope_is_exactly_the_three_candidates_dom4f_proved()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, unresolved) = await ResolveAsync();

        Assert.Equal(68, resolved.Count);
        Assert.Equal(27, unresolved.Count);
        Assert.Equal(95, resolved.Count + unresolved.Count);

        var prior = PriorLanded();

        Assert.Equal(65, prior.Count);

        var delta = resolved
            .Select(entry => Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective))
            .Where(key => !prior.Contains(key))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["AIMD.US|2023-12-14", "AIMD.US|2025-06-30", "HIPO.US|2022-09-30"], delta);

        // Every one of DOM-4D's sixty-five still resolves: the delta is an addition, never a swap.
        var resolvedKeys = resolved
            .Select(entry => Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(prior.Except(resolvedKeys, StringComparer.Ordinal));

        // And DOM-4F's own declaration names the same three.
        Assert.Equal(delta, Dom4dLandingSet.Dom4fProvenCandidates());
    }

    // ---- §3 the raw evidence -----------------------------------------------------------------------

    /// <summary>
    /// The three carry verified raw evidence and exact halves; nothing is reconstructed from a quotient.
    /// </summary>
    [SkippableFact]
    public async Task The_three_carry_exact_raw_evidence()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, _) = await ResolveAsync();

        var archive = DurableSplitArchive.Read();

        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);

        var known = archive.Documents.Select(document => document.Sha256).ToHashSet(StringComparer.Ordinal);
        var prior = PriorLanded();

        var incremental = resolved
            .Where(entry => !prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .OrderBy(entry => entry.VendorSymbol, StringComparer.Ordinal)
            .ThenBy(entry => entry.Effective)
            .ToList();

        Assert.Equal(3, incremental.Count);

        // Exact halves as the archive states them. All three are reverse splits.
        Assert.Equal(1m, incremental[0].Ratio.Numerator);
        Assert.Equal(5m, incremental[0].Ratio.Denominator);
        Assert.Equal(1m, incremental[1].Ratio.Numerator);
        Assert.Equal(5m, incremental[1].Ratio.Denominator);
        Assert.Equal(1m, incremental[2].Ratio.Numerator);
        Assert.Equal(25m, incremental[2].Ratio.Denominator);

        foreach (var entry in incremental)
        {
            Assert.Contains(entry.ArchiveSha256, known);
            Assert.True(entry.Ratio.Numerator < entry.Ratio.Denominator, entry.VendorSymbol);

            // corporate-action@2 accepts the halves as stated, with no division anywhere.
            var candidate = new CorporateActionCandidateV2(
                entry.SecurityId,
                WireKind.ReverseSplit,
                entry.Ratio,
                null,
                entry.Effective,
                null,
                null,
                Dom4dLandingSet.EodhdSplits,
                $"{entry.VendorSymbol}:{entry.Effective:yyyy-MM-dd}",
                ContentHash.Create(entry.ArchiveSha256));

            Assert.True(CorporateActionV2Rule.Validate(candidate).IsAccepted);
        }
    }

    // ---- §4-§7 landing -----------------------------------------------------------------------------

    /// <summary>
    /// The sixty-five are rebuilt exactly, then the three are added, and the total is measured.
    /// </summary>
    [SkippableFact]
    public async Task The_sixty_five_are_rebuilt_and_the_three_are_added()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, _) = await ResolveAsync();
        var prior = PriorLanded();

        var existing = resolved
            .Where(entry => prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .ToList();

        var incremental = resolved
            .Where(entry => !prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .ToList();

        Assert.Equal(65, existing.Count);
        Assert.Equal(3, incremental.Count);

        // The prior sixty-five, rebuilt from the declarations rather than assumed to still be present.
        foreach (var entry in existing)
        {
            Assert.Equal(CorporateActionLandingOutcome.Accepted, await LandAsync(entry));
        }

        int afterExisting;

        await using (var context = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            afterExisting = await context.Set<CorporateAction>().CountAsync();
        }

        Assert.Equal(65, afterExisting);

        // Only now the three.
        var outcomes = new List<CorporateActionLandingOutcome>();

        foreach (var entry in incremental)
        {
            outcomes.Add(await LandAsync(entry));
        }

        Assert.Equal(3, outcomes.Count(outcome => outcome == CorporateActionLandingOutcome.Accepted));
        Assert.DoesNotContain(outcomes, outcome => outcome != CorporateActionLandingOutcome.Accepted);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(68, await reader.Set<CorporateAction>().CountAsync());
    }

    /// <summary>Every newly landed action reproduces its raw evidence exactly.</summary>
    [SkippableFact]
    public async Task Each_new_action_reproduces_its_evidence_exactly()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, _) = await ResolveAsync();
        var prior = PriorLanded();

        var incremental = resolved
            .Where(entry => !prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .ToList();

        foreach (var entry in resolved)
        {
            await LandAsync(entry);
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var persisted = await reader.Set<CorporateAction>().ToListAsync();

        Assert.Equal(68, persisted.Count);

        foreach (var entry in incremental)
        {
            var recordId = $"{entry.VendorSymbol}:{entry.Effective:yyyy-MM-dd}";
            var action = persisted.Single(row => row.SourceRecordId == recordId);

            Assert.Equal(entry.SecurityId, action.SecurityId);
            Assert.Equal(DomainKind.ReverseSplit, action.Type);
            Assert.Equal(entry.Effective, action.EffectiveDate);
            Assert.Equal(entry.Ratio.Numerator, action.SplitNewShares);
            Assert.Equal(entry.Ratio.Denominator, action.SplitOldShares);
            Assert.Equal(Dom4dLandingSet.EodhdSplits, action.SourceId);
            Assert.Equal(recordId, action.SourceRecordId);
            Assert.Equal(entry.ArchiveSha256, action.EvidenceContentHash.Value);
        }
    }

    /// <summary>§7: landing the three a second time creates nothing.</summary>
    [SkippableFact]
    public async Task A_second_incremental_run_creates_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, _) = await ResolveAsync();
        var prior = PriorLanded();

        foreach (var entry in resolved)
        {
            await LandAsync(entry);
        }

        int before;

        await using (var context = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            before = await context.Set<CorporateAction>().CountAsync();
        }

        Assert.Equal(68, before);

        var incremental = resolved
            .Where(entry => !prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .ToList();

        var second = new List<CorporateActionLandingOutcome>();

        foreach (var entry in incremental)
        {
            second.Add(await LandAsync(entry));
        }

        Assert.Equal(3, second.Count(outcome => outcome == CorporateActionLandingOutcome.Duplicate));
        Assert.DoesNotContain(second, outcome => outcome == CorporateActionLandingOutcome.Accepted);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(before, await after.Set<CorporateAction>().CountAsync());
    }

    // ---- §8 determinations -------------------------------------------------------------------------

    /// <summary>
    /// The determination state is measured on both sides of the delta, not assumed to move by three.
    /// </summary>
    /// <remarks>
    /// A determination is one plan per Security, so two actions on one Security compose into one plan
    /// with two factors rather than two plans. AIMD is exactly that case, which is why the count is
    /// taken rather than predicted.
    /// </remarks>
    [SkippableFact]
    public async Task The_determination_state_is_measured_and_deterministic()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        var (resolved, _) = await ResolveAsync();
        var prior = PriorLanded();

        var existing = resolved
            .Where(entry => prior.Contains(Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective)))
            .ToList();

        foreach (var entry in existing)
        {
            await LandAsync(entry);
        }

        var before = await PlansAsync();

        Assert.Equal(53, before.Count);
        Assert.Equal(65, before.Sum(plan => plan.Factors.Count));

        foreach (var entry in resolved.Except(existing))
        {
            await LandAsync(entry);
        }

        var after = await PlansAsync();

        // Two new Securities, one of which carries two of the three new actions.
        Assert.Equal(55, after.Count);
        Assert.Equal(68, after.Sum(plan => plan.Factors.Count));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var actions = await reader.Set<CorporateAction>().AsNoTracking().ToListAsync();

        // Recomputing from the same inputs at the same instant adds no second logical determination.
        var again = after
            .Select(plan => SplitAdjustmentPlan.Build(plan.SecurityId, EvaluationInstant, actions))
            .ToList();

        for (var index = 0; index < after.Count; index++)
        {
            Assert.False(after[index].IsRefused, after[index].Detail);

            Assert.Equal(
                SplitAdjustmentDetermination.OutputHash(after[index]).Value,
                SplitAdjustmentDetermination.OutputHash(again[index]).Value);

            Assert.Equal(after[index].InputHashes(actions), again[index].InputHashes(actions));

            var determination = SplitAdjustmentDetermination.From(after[index], actions, Now);

            Assert.Equal(ClaimKind.Calculation, determination.Kind);
            Assert.Equal(SplitAdjustmentPlan.RuleId, determination.RuleId);
            Assert.Equal(SplitAdjustmentPlan.RuleVersion, determination.RuleVersion);
            Assert.Equal(EvaluationInstant, determination.AsOfUtc);
        }

        // AIMD's two actions compose into one plan with two factors, ordered by effective date.
        var aimd = after.Single(plan => plan.Factors.Count == 2
            && plan.Factors.All(factor => factor.NewShares == 1m && factor.OldShares == 5m));

        Assert.Equal(new DateOnly(2023, 12, 14), aimd.Factors[0].EffectiveDate);
        Assert.Equal(new DateOnly(2025, 6, 30), aimd.Factors[1].EffectiveDate);

        // Point in time: before anything was published no plan sees a factor.
        var beforeAnything = Dom4dLandingSet.PublishedAt(resolved.Min(entry => entry.Effective)).AddSeconds(-1);

        Assert.All(
            after.Select(plan => SplitAdjustmentPlan.Build(plan.SecurityId, beforeAnything, actions)),
            plan => Assert.Empty(plan.Factors));
    }

    /// <summary>Every distinct Security carrying a landed split, as a plan at the evaluation instant.</summary>
    private async Task<List<SplitAdjustmentPlan>> PlansAsync()
    {
        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var actions = await reader.Set<CorporateAction>().AsNoTracking().ToListAsync();

        return [.. actions
            .Select(action => action.SecurityId)
            .Distinct()
            .OrderBy(id => id.Value)
            .Select(id => SplitAdjustmentPlan.Build(id, EvaluationInstant, actions))];
    }

    // ---- §23 regressions ---------------------------------------------------------------------------

    /// <summary>Landing the three creates no identity and does not move the gate.</summary>
    [SkippableFact]
    public async Task The_incremental_landing_creates_no_identity_and_does_not_move_the_gate()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync();

        int companies;
        int securities;
        int identifiers;

        await using (var before = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            companies = await before.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securities = await before.Set<Security>().CountAsync();
            identifiers = await before.Set<Security>().SelectMany(security => security.Identifiers).CountAsync();
        }

        var (resolvedBefore, unresolvedBefore) = await ResolveAsync();

        foreach (var entry in resolvedBefore)
        {
            await LandAsync(entry);
        }

        await using (var after = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(companies, await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
            Assert.Equal(securities, await after.Set<Security>().CountAsync());
            Assert.Equal(identifiers, await after.Set<Security>().SelectMany(s => s.Identifiers).CountAsync());
            Assert.Equal(0, await after.Set<Listing>().CountAsync());
        }

        var (resolvedAfter, unresolvedAfter) = await ResolveAsync();

        Assert.Equal(68, resolvedAfter.Count);
        Assert.Equal(27, unresolvedAfter.Count);
        Assert.Equal(resolvedBefore.Count, resolvedAfter.Count);
        Assert.Equal(unresolvedBefore.Count, unresolvedAfter.Count);
    }
}
