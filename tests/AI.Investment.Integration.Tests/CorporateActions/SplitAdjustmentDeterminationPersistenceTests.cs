using AI.Investment.Application.CorporateActions;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// The split-adjustment determination against a real database: reproducible, idempotent, and never
/// overwritten.
/// </summary>
/// <remarks>
/// Every corporate action here is a synthetic fixture. The point is the determination's behaviour,
/// not the evidence.
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class SplitAdjustmentDeterminationPersistenceTests : IAsyncLifetime
{
    private static readonly SecurityId Security = SecurityId.Create(Guid.Parse("99999999-9999-9999-9999-999999999999"));
    private static readonly SourceId Eodhd = SourceId.Create("eodhd");
    private static readonly DateTime KnownAt = new(2026, 9, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly PostgresFixture _fixture;

    public SplitAdjustmentDeterminationPersistenceTests(PostgresFixture fixture) => _fixture = fixture;

    /// <summary>Resets, then creates the security every synthetic action here names.</summary>
    /// <remarks>
    /// DOM-5B gave <c>corporate_actions.security_id</c> a foreign key. The actions stay synthetic -
    /// this is a test about the determination, not the evidence - but the security they name is now
    /// a row. See <see cref="ReferencedSecurities"/>.
    /// </remarks>
    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (_fixture.Available)
        {
            await ReferencedSecurities.EnsureAsync(_fixture, Now, Security);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static CorporateAction Split(DateOnly effective, decimal newShares, decimal oldShares)
    {
        var published = DateTime.SpecifyKind(effective.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

        return CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            newShares < oldShares ? CorporateActionType.ReverseSplit : CorporateActionType.Split,
            CorporateActionDates.Create(effective, published, published.AddHours(1)),
            CorporateActionEvidence.Create(
                Eodhd,
                $"TEST.US:{effective:yyyy-MM-dd}",
                ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes($"{effective}:{newShares}/{oldShares}")),
                "corporate-action@1"),
            SplitRatio.Create(newShares, oldShares));
    }

    private async Task WriteAsync(Action<AppDbContext> act)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            act(context);
            await context.SaveChangesAsync();
        }
    }

    [SkippableFact]
    public async Task A_determination_records_the_plan_and_names_its_evidence_by_hash()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var first = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        var second = Split(new DateOnly(2023, 5, 4), 3m, 1m);

        await WriteAsync(c => c.CorporateActions.AddRange(first, second));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());
        var stored = await reader.CorporateActions.AsNoTracking().ToListAsync();

        var plan = SplitAdjustmentPlan.Build(Security, KnownAt, stored);
        var determination = SplitAdjustmentDetermination.From(plan, stored, Now);

        await WriteAsync(c => c.Determinations.Add(determination));

        await using var check = _fixture.CreateContext(new ScopedWriteAuthorization());
        var back = await check.Determinations.SingleAsync();

        Assert.Equal(SplitAdjustmentPlan.RuleId, back.RuleId);
        Assert.Equal(SplitAdjustmentPlan.RuleVersion, back.RuleVersion);
        Assert.Equal(KnownAt, back.AsOfUtc);
        Assert.Null(back.Confidence);

        // Inputs are content hashes of the evidence, in the order the splits apply.
        Assert.Equal([first.EvidenceContentHash, second.EvidenceContentHash], back.Inputs);
        Assert.True(back.InputsHashMatchesInputs());
        Assert.Contains("2022-03-01=2/1;2023-05-04=3/1", back.OutputCanonical, StringComparison.Ordinal);
    }

    /// <summary>
    /// The reproducibility contract's fifth clause: recomputation from the same inputs yields
    /// byte-equal output. The round-trip is what makes this worth asserting - the halves come back
    /// from numeric(28,10) padded.
    /// </summary>
    [SkippableFact]
    public async Task Recomputing_from_the_stored_actions_reproduces_the_same_output()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var inMemory = new[] { Split(new DateOnly(2022, 3, 1), 1m, 3m) };

        await WriteAsync(c => c.CorporateActions.AddRange(inMemory));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());
        var stored = await reader.CorporateActions.AsNoTracking().ToListAsync();

        var before = SplitAdjustmentPlan.Build(Security, KnownAt, inMemory);
        var after = SplitAdjustmentPlan.Build(Security, KnownAt, stored);

        Assert.Equal(before.CanonicalOutput(), after.CanonicalOutput());
        Assert.Equal("2022-03-01=1/3", after.CanonicalOutput());

        Assert.Equal(
            SplitAdjustmentDetermination.OutputHash(before),
            SplitAdjustmentDetermination.OutputHash(after));
    }

    /// <summary>
    /// The same plan recomputed carries the same reproducibility key, so the determination store's
    /// unique index treats it as the determination it already holds rather than a second one.
    /// </summary>
    [SkippableFact]
    public async Task Recording_the_same_determination_twice_is_refused_by_the_reproducibility_key()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var actions = new[] { Split(new DateOnly(2022, 3, 1), 2m, 1m) };
        await WriteAsync(c => c.CorporateActions.AddRange(actions));

        var plan = SplitAdjustmentPlan.Build(Security, KnownAt, actions);

        await WriteAsync(c => c.Determinations.Add(SplitAdjustmentDetermination.From(plan, actions, Now)));

        // A second identical computation, with a different surrogate id.
        await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            WriteAsync(c => c.Determinations.Add(
                SplitAdjustmentDetermination.From(plan, actions, Now.AddHours(1)))));

        await using var check = _fixture.CreateContext(new ScopedWriteAuthorization());
        Assert.Equal(1, await check.Determinations.CountAsync());
    }

    /// <summary>
    /// A changed authoritative input produces a NEW determination beside the old one, which is left
    /// exactly as it was recorded.
    /// </summary>
    [SkippableFact]
    public async Task A_new_split_produces_a_new_determination_and_leaves_the_old_one_alone()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var first = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        await WriteAsync(c => c.CorporateActions.Add(first));

        var planOne = SplitAdjustmentPlan.Build(Security, KnownAt, [first]);
        var determinationOne = SplitAdjustmentDetermination.From(planOne, [first], Now);
        await WriteAsync(c => c.Determinations.Add(determinationOne));

        var second = Split(new DateOnly(2023, 5, 4), 3m, 1m);
        await WriteAsync(c => c.CorporateActions.Add(second));

        var planTwo = SplitAdjustmentPlan.Build(Security, KnownAt, [first, second]);
        await WriteAsync(c => c.Determinations.Add(
            SplitAdjustmentDetermination.From(planTwo, [first, second], Now.AddHours(2))));

        await using var check = _fixture.CreateContext(new ScopedWriteAuthorization());
        var all = await check.Determinations.AsNoTracking().OrderBy(d => d.RecordedAtUtc).ToListAsync();

        Assert.Equal(2, all.Count);

        // The first still says exactly what it said.
        Assert.Contains("2022-03-01=2/1", all[0].OutputCanonical, StringComparison.Ordinal);
        Assert.DoesNotContain("2023-05-04", all[0].OutputCanonical, StringComparison.Ordinal);

        Assert.Contains("2023-05-04=3/1", all[1].OutputCanonical, StringComparison.Ordinal);
    }

    /// <summary>The store appends and offers no way to rewrite what it appended.</summary>
    [SkippableFact]
    public async Task The_corporate_action_store_appends_through_an_authorised_window()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();
        await using var context = _fixture.CreateContext(authorization);
        var store = new EfCorporateActionStore(context);

        var action = Split(new DateOnly(2022, 3, 1), 2m, 1m);

        // Without a window the persistence guard refuses, exactly as it would for a side-door write.
        await Assert.ThrowsAsync<AI.Investment.Application.Abstractions.UnauthorizedWriteException>(
            () => store.AppendAsync(action));

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            await store.AppendAsync(action);
        }

        Assert.NotNull(await store.FindByFingerprintAsync(action.DeduplicationFingerprint));
    }
}
