using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// The DOM-1 corporate-actions store against a real database.
/// </summary>
/// <remarks>
/// <para>
/// Three things can only be proved here. That the append-only guard actually refuses an update and a
/// delete at <c>SaveChanges</c>; that the unique index over the fingerprint makes re-ingestion
/// idempotent <em>without</em> rejecting a second source's independent claim; and that the exact
/// split ratio survives a <c>numeric(28,10)</c> round-trip, which a quotient would not.
/// </para>
/// <para>
/// Every write here opens an authorisation window, because a corporate action is deliberately NOT
/// exempt from needing one - recording evidence that restates a price series is a domain write.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class CorporateActionPersistenceTests : IAsyncLifetime
{
    private static readonly SecurityId Security = SecurityId.Create(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    private static readonly SecurityId OtherSecurity = SecurityId.Create(Guid.Parse("44444444-4444-4444-4444-444444444444"));
    private static readonly SourceId Eodhd = SourceId.Create("eodhd");
    private static readonly SourceId Rival = SourceId.Create("rival-vendor");
    private static readonly ContentHash Evidence = ContentHash.Compute("splits-document"u8);

    private static readonly DateOnly Effective = new(2022, 6, 6);
    private static readonly DateTime Published = new(2022, 6, 6, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Recorded = new(2022, 6, 7, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);

    private readonly PostgresFixture _fixture;

    public CorporateActionPersistenceTests(PostgresFixture fixture) => _fixture = fixture;

    /// <summary>Resets, then creates the two securities every action here names.</summary>
    /// <remarks>
    /// DOM-5B gave <c>corporate_actions.security_id</c> a foreign key, so the ids below have to
    /// denote rows. See <see cref="ReferencedSecurities"/>: nothing these tests assert changed.
    /// </remarks>
    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (_fixture.Available)
        {
            await ReferencedSecurities.EnsureAsync(_fixture, Now, Security, OtherSecurity);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static CorporateAction Split(
        CorporateActionId? id = null,
        SecurityId? security = null,
        SourceId? source = null,
        string record = "AAPL.US",
        decimal newShares = 4m,
        decimal oldShares = 1m,
        DateOnly? effective = null,
        DateTime? published = null,
        CorporateActionSupersession? supersession = null) =>
        CorporateAction.Record(
            id ?? CorporateActionId.New(),
            security ?? Security,
            // The member follows the ratio, because the domain refuses a label that disagrees with
            // the orientation it claims.
            newShares < oldShares ? CorporateActionType.ReverseSplit : CorporateActionType.Split,
            CorporateActionDates.Create(
                effective ?? Effective,
                published ?? Published,
                Recorded > (published ?? Published) ? Recorded : (published ?? Published).AddHours(1)),
            CorporateActionEvidence.Create(source ?? Eodhd, record, Evidence, "eodhd-splits@1"),
            SplitRatio.Create(newShares, oldShares),
            supersession);

    private async Task<T> WriteAsync<T>(Func<AppDbContext, T> act)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            var result = act(context);
            await context.SaveChangesAsync();
            return result;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Schema
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task The_corporate_actions_table_exists_with_the_designed_columns_and_indexes()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await context.CorporateActions.CountAsync());

        var entity = context.Model.FindEntityType(typeof(CorporateAction))!;

        // Exactly one foreign key, and it is the one DOM-5B added. This assertion used to be
        // Assert.Empty, on DOM-1's reasoning that evidence may arrive before the reference row.
        // DOM-5B measured that: CorporateActionLandingService resolves identity first and refuses
        // IdentityUnresolved, so the ordering the missing constraint protected cannot occur, and all
        // that was left was the ability to store a reference to nothing. Inverted rather than
        // deleted, and strictly tighter than before - the delete behaviour is now asserted too.
        var securityFk = Assert.Single(entity.GetForeignKeys());

        Assert.Equal("securities", securityFk.PrincipalEntityType.GetTableName());
        Assert.Equal(["security_id"], securityFk.Properties.Select(p => p.GetColumnName()));
        Assert.Equal(["id"], securityFk.PrincipalKey.Properties.Select(p => p.GetColumnName()));

        // Restrict, never cascade: a corporate action is immutable evidence and must not be deleted
        // as a side effect of removing the row it refers to.
        Assert.Equal(DeleteBehavior.Restrict, securityFk.DeleteBehavior);
        Assert.NotEqual(DeleteBehavior.Cascade, securityFk.DeleteBehavior);

        // No navigation in either direction. The reference is the column and nothing more.
        Assert.Null(securityFk.DependentToPrincipal);
        Assert.Null(securityFk.PrincipalToDependent);

        var columns = entity.GetProperties().Select(p => p.GetColumnName()).ToList();

        // Two halves, never a quotient.
        Assert.Contains("split_new_shares", columns);
        Assert.Contains("split_old_shares", columns);
        Assert.DoesNotContain("split_ratio", columns);

        // The instants stay distinct.
        Assert.Contains("effective_date", columns);
        Assert.Contains("published_at_utc", columns);
        Assert.Contains("recorded_at_utc", columns);
        Assert.Contains("announced_at_utc", columns);
        Assert.Contains("ex_date", columns);
        Assert.Contains("payable_date", columns);

        // Identity is the security. No ticker column exists to be keyed by.
        Assert.Contains("security_id", columns);
        Assert.DoesNotContain(columns, c => c!.Contains("ticker", StringComparison.OrdinalIgnoreCase));

        var indexes = entity.GetIndexes().ToList();

        var fingerprint = indexes.Single(i => i.GetDatabaseName() == "ux_corporate_actions_fingerprint");
        Assert.True(fingerprint.IsUnique);

        Assert.Contains(indexes, i => i.GetDatabaseName() == "ix_corporate_actions_security_effective");
        Assert.Contains(indexes, i => i.GetDatabaseName() == "ix_corporate_actions_published_at_utc");
        Assert.Contains(indexes, i => i.GetDatabaseName() == "ix_corporate_actions_supersedes");
        Assert.Contains(indexes, i => i.GetDatabaseName() == "ix_corporate_actions_evidence_content_hash");

        // The supersession index must NOT be unique: two sources may each correct the same claim.
        Assert.False(indexes.Single(i => i.GetDatabaseName() == "ix_corporate_actions_supersedes").IsUnique);
    }

    // ---------------------------------------------------------------------------------------
    // Append and read back
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task A_split_round_trips_with_its_ratio_exact()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // One for three: the case a stored quotient could not represent.
        var written = Split(newShares: 1m, oldShares: 3m);
        await WriteAsync(c => c.CorporateActions.Add(written));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var stored = await reader.CorporateActions.SingleAsync();

        // The invariant that makes re-ingestion idempotent across a restart: the fingerprint a claim
        // carries must not change when it comes back from a numeric(28,10) column, which hands back
        // 1.0000000000 where 1 went in.
        Assert.Equal(written.DeduplicationFingerprint, stored.DeduplicationFingerprint);

        Assert.Equal(
            stored.DeduplicationFingerprint,
            CorporateAction.ComputeFingerprint(
                stored.SecurityId,
                stored.Type,
                stored.EffectiveDate,
                stored.SourceId,
                stored.SourceRecordId,
                stored.SplitRatio));

        Assert.Equal(1m, stored.SplitNewShares);
        Assert.Equal(3m, stored.SplitOldShares);
        Assert.True(stored.SplitRatio!.IsReverse);
        Assert.Equal("1/3", stored.SplitRatio.Canonical);
        Assert.Equal(Security, stored.SecurityId);
        Assert.Equal(CorporateActionType.ReverseSplit, stored.Type);
        Assert.Equal(Effective, stored.EffectiveDate);
        Assert.Equal(Eodhd, stored.SourceId);
        Assert.Equal(Evidence, stored.EvidenceContentHash);

        // Unstated instants come back null rather than defaulted.
        Assert.Null(stored.AnnouncedAtUtc);
        Assert.Null(stored.ExDate);
        Assert.Null(stored.PayableDate);
        Assert.Null(stored.SupersedesId);
        Assert.Equal(CorporateActionSupersessionKind.None, stored.SupersessionKind);
    }

    // ---------------------------------------------------------------------------------------
    // Idempotency, and its boundary
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task Re_ingesting_the_same_vendor_row_is_refused_by_the_unique_fingerprint()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split()));

        // Same claim, new surrogate id and a later publication - as a re-acquisition would produce.
        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(async () =>
            await WriteAsync(c => c.CorporateActions.Add(Split(published: Published.AddDays(30)))));

        // Asserted on the SQL state rather than the message: PostgreSQL redacts the constraint
        // detail unless the connection opts into including it, so a message match would pass or
        // fail depending on a connection-string setting rather than on the behaviour under test.
        var postgres = Assert.IsType<Npgsql.PostgresException>(error.InnerException);

        Assert.Equal("23505", postgres.SqlState);
        Assert.Equal("ux_corporate_actions_fingerprint", postgres.ConstraintName);
    }

    /// <summary>
    /// The index must not swallow a second source. This is the case a unique index over
    /// (security, type, effective date) would have got wrong.
    /// </summary>
    [SkippableFact]
    public async Task Two_sources_claiming_the_same_event_both_persist()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split(source: Eodhd, record: "AAPL.US")));
        await WriteAsync(c => c.CorporateActions.Add(Split(source: Rival, record: "AAPL")));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var stored = await reader.CorporateActions
            .Where(a => a.SecurityId == Security)
            .ToListAsync();

        Assert.Equal(2, stored.Count);
        Assert.Equal(2, stored.Select(a => a.SourceId.Value).Distinct(StringComparer.Ordinal).Count());

        // Same event, same day, neither discarded.
        Assert.Single(stored.Select(a => a.EffectiveDate).Distinct());
    }

    [SkippableFact]
    public async Task A_conflicting_ratio_from_the_same_source_is_a_separate_claim()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split(newShares: 4m, oldShares: 1m)));
        await WriteAsync(c => c.CorporateActions.Add(Split(newShares: 2m, oldShares: 1m)));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(2, await reader.CorporateActions.CountAsync());
    }

    // ---------------------------------------------------------------------------------------
    // Append-only enforcement
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task Updating_a_corporate_action_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split()));

        var authorization = new ScopedWriteAuthorization();
        await using var context = _fixture.CreateContext(authorization);

        var stored = await context.CorporateActions.SingleAsync();

        // Reach past the domain's own immutability with the change tracker, which is exactly what a
        // careless caller holding a tracked entity would do.
        context.Entry(stored).Property(nameof(CorporateAction.SplitNewShares)).CurrentValue = 8m;

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            var error = await Assert.ThrowsAsync<UnauthorizedWriteException>(
                () => context.SaveChangesAsync());

            Assert.Contains("append-only", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [SkippableFact]
    public async Task Deleting_a_corporate_action_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split()));

        var authorization = new ScopedWriteAuthorization();
        await using var context = _fixture.CreateContext(authorization);

        var stored = await context.CorporateActions.SingleAsync();
        context.CorporateActions.Remove(stored);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            var error = await Assert.ThrowsAsync<UnauthorizedWriteException>(
                () => context.SaveChangesAsync());

            Assert.Contains("append-only", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The refusal holds even with an authorisation window open. An authorisation permits an effect;
    /// it has never permitted editing the account of that effect.
    /// </summary>
    [SkippableFact]
    public async Task An_unauthorised_append_is_also_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        context.CorporateActions.Add(Split());

        await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());
    }

    // ---------------------------------------------------------------------------------------
    // Correction and supersession
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task A_correction_appends_and_leaves_the_original_untouched()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var original = Split(newShares: 4m, oldShares: 1m);
        await WriteAsync(c => c.CorporateActions.Add(original));

        var correction = Split(
            newShares: 2m,
            oldShares: 1m,
            published: Published.AddDays(2),
            supersession: CorporateActionSupersession.Create(
                original.Id,
                CorporateActionSupersessionKind.Correction,
                "vendor restated the ratio"));

        await WriteAsync(c => c.CorporateActions.Add(correction));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var rows = await reader.CorporateActions.OrderBy(a => a.PublishedAtUtc).ToListAsync();

        Assert.Equal(2, rows.Count);

        // The original still says what it always said, and is NOT marked.
        Assert.Equal(4m, rows[0].SplitNewShares);
        Assert.Null(rows[0].SupersedesId);
        Assert.Equal(CorporateActionSupersessionKind.None, rows[0].SupersessionKind);

        // The correction names it, and the relationship survives the round-trip.
        Assert.Equal(2m, rows[1].SplitNewShares);
        Assert.Equal(original.Id, rows[1].SupersedesId);
        Assert.Equal(CorporateActionSupersessionKind.Correction, rows[1].SupersessionKind);
        Assert.Equal("vendor restated the ratio", rows[1].SupersessionReason);
    }

    // ---------------------------------------------------------------------------------------
    // Temporal query semantics
    // ---------------------------------------------------------------------------------------
    [SkippableFact]
    public async Task As_known_at_filters_on_publication_and_never_on_the_effective_date()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // Took effect on the 6th, but was not published until the 9th.
        await WriteAsync(c => c.CorporateActions.Add(Split(
            effective: new DateOnly(2022, 6, 6),
            published: new DateTime(2022, 6, 9, 20, 0, 0, DateTimeKind.Utc))));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());
        var reader = new EfCorporateActionReader(context);

        // A reconstruction of the 7th must not see it, even though it had already taken effect.
        var onTheSeventh = await reader.AsKnownAtAsync(
            Security, new DateTime(2022, 6, 7, 23, 59, 0, DateTimeKind.Utc));

        Assert.Empty(onTheSeventh);

        var afterPublication = await reader.AsKnownAtAsync(
            Security, new DateTime(2022, 6, 10, 0, 0, 0, DateTimeKind.Utc));

        Assert.Single(afterPublication);
    }

    [SkippableFact]
    public async Task Effective_between_selects_the_window_and_still_respects_knowability()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split(
            effective: new DateOnly(2022, 3, 1), published: new DateTime(2022, 3, 1, 20, 0, 0, DateTimeKind.Utc))));
        await WriteAsync(c => c.CorporateActions.Add(Split(
            effective: new DateOnly(2022, 6, 6), published: new DateTime(2022, 6, 6, 20, 0, 0, DateTimeKind.Utc))));
        await WriteAsync(c => c.CorporateActions.Add(Split(
            effective: new DateOnly(2022, 9, 9), published: new DateTime(2022, 9, 9, 20, 0, 0, DateTimeKind.Utc))));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());
        var reader = new EfCorporateActionReader(context);

        var inWindow = await reader.EffectiveBetweenAsync(
            Security,
            new DateOnly(2022, 1, 1),
            new DateOnly(2022, 12, 31),
            Now);

        Assert.Equal(3, inWindow.Count);

        // The same window, asked as at July: the September split had not been published.
        var asAtJuly = await reader.EffectiveBetweenAsync(
            Security,
            new DateOnly(2022, 1, 1),
            new DateOnly(2022, 12, 31),
            new DateTime(2022, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(2, asAtJuly.Count);
    }

    [SkippableFact]
    public async Task A_supersession_chain_survives_the_round_trip()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var original = Split(newShares: 4m, oldShares: 1m);
        await WriteAsync(c => c.CorporateActions.Add(original));

        var first = Split(
            newShares: 3m,
            oldShares: 1m,
            published: Published.AddDays(1),
            supersession: CorporateActionSupersession.Create(
                original.Id, CorporateActionSupersessionKind.Correction, "first restatement"));

        await WriteAsync(c => c.CorporateActions.Add(first));

        var second = Split(
            newShares: 2m,
            oldShares: 1m,
            published: Published.AddDays(2),
            supersession: CorporateActionSupersession.Create(
                first.Id, CorporateActionSupersessionKind.Correction, "second restatement"));

        await WriteAsync(c => c.CorporateActions.Add(second));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());
        var reader = new EfCorporateActionReader(context);

        var chain = await reader.SupersessionChainAsync(original.Id, Now);

        Assert.Equal([first.Id, second.Id], chain.Select(a => a.Id).ToArray());

        // And the chain is itself point-in-time: as at the first day, only the first correction had
        // been published.
        var earlier = await reader.SupersessionChainAsync(original.Id, Published.AddDays(1));

        Assert.Equal([first.Id], earlier.Select(a => a.Id).ToArray());
    }

    [SkippableFact]
    public async Task Conflicting_claims_are_surfaced_and_not_resolved()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await WriteAsync(c => c.CorporateActions.Add(Split(source: Eodhd, record: "AAPL.US", newShares: 4m)));
        await WriteAsync(c => c.CorporateActions.Add(Split(source: Rival, record: "AAPL", newShares: 2m)));

        // A different security's uncontested claim must not be reported as a conflict.
        await WriteAsync(c => c.CorporateActions.Add(Split(security: OtherSecurity, record: "MSFT.US")));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());
        var reader = new EfCorporateActionReader(context);

        var conflicts = await reader.ConflictingAsync(Security, Now);

        Assert.Equal(2, conflicts.Count);
        Assert.Equal(2, conflicts.Select(a => a.SourceId.Value).Distinct(StringComparer.Ordinal).Count());

        // Neither is picked: both come back, and no precedence is applied.
        Assert.Contains(conflicts, a => a.SplitNewShares == 4m);
        Assert.Contains(conflicts, a => a.SplitNewShares == 2m);

        Assert.Empty(await reader.ConflictingAsync(OtherSecurity, Now));
    }
}
