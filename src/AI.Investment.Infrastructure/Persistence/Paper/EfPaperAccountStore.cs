using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-PERSISTENCE-1 / PAPER-HARDENING-1B: persists and reloads a paper account. See <see cref="IPaperAccountStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two digest versions, one writer.</strong> An account whose header says <c>digest_version = 1</c> is read through
/// the @1 full path (every record, within <see cref="MaxV1RehydrationSequence"/>) and is READ-ONLY: a save refuses with
/// <c>PaperAccountRequiresDigestTransition</c> until the operator transition moves it to the @2 chain. A new account is born
/// @2. Every write goes through the @2 path.
/// </para>
/// <para>
/// <strong>@2 save: one transaction.</strong> It takes the account's advisory transaction lock (the same lock the operator
/// transition and rebuild take), re-reads the header, proves the account continues the stored @2 chain (its heads at the
/// stored cursors equal the header's), appends exactly the new records, advances the header's @2 columns under the optimistic
/// sequence/version check, stages the RK-1 assessment, and - when the new sequence first reaches the last snapshot + 500 -
/// writes the threshold snapshot. All of it commits together or not at all.
/// </para>
/// <para>
/// <strong>@2 load: bounded.</strong> One REPEATABLE READ snapshot: the header, the newest snapshot that validates, and only the
/// authoritative tail after it (never the historical prefix). A snapshot that fails validation, or whose position-order
/// boundary a tail event precedes, falls back to the next older one. A tail gap or a header mismatch fails closed
/// (<c>PaperAccountTailInconsistent</c>). No usable snapshot refuses (<c>PaperSnapshotUnavailable</c>: operator rebuild).
/// </para>
/// </remarks>
public sealed class EfPaperAccountStore : IPaperAccountStore
{
    /// <summary>The largest @1 history the @1 full path rebuilds (an @1 account is read-only until it transitions).</summary>
    public const long MaxV1RehydrationSequence = 20_000;

    /// <summary>
    /// PAPER-HARDENING-1B: the most sequenced records, and separately the most ledger entries, an @2 load replays after its
    /// snapshot. Lifetime history is unbounded; the active tail is not. 5,000 = 10x the 500-sequence threshold: a normal tail is
    /// at most 500 plus one save; falling back past all three retained normal snapshots stays near 2,000; anything beyond -
    /// a long-lost snapshot chain - is refused (PaperActiveTailTooLarge) and repaired by the operator rebuild, never loaded.
    /// </summary>
    public const long MaxActiveTailRecords = 5_000;

    private const string UniqueViolation = "23505";
    private const string SerializationFailure = "40001";
    private const string IdempotencyIndex = "ux_paper_orders_account_idempotency_key";
    private const string OrderPrimaryKey = "PK_paper_orders";

    private readonly AppDbContext _db;
    private readonly TimeProvider _time;
    private bool _schemaChecked;

    public EfPaperAccountStore(AppDbContext db)
        : this(db, TimeProvider.System)
    {
    }

    public EfPaperAccountStore(AppDbContext db, TimeProvider time)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    /// A serialization failure (40001) anywhere in the chain - EF's execution strategy wraps a transient one in an
    /// InvalidOperationException around the DbUpdateException.
    /// </summary>
    internal static bool IsSerializationFailure(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: SerializationFailure })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The advisory lock key shared by every 1B writer of one account: <c>hashtextextended('paper-account:' || id, 0)</c>.</summary>
    internal static FormattableString AccountLock(string accountId) => $"SELECT pg_advisory_xact_lock(hashtextextended({"paper-account:" + accountId}, 0))";

    public Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default) => SaveAsync(account, null, cancellationToken);

    /// <summary>
    /// PAPER-HARDENING-1A/1B: the account's new records, the RK-1 assessment of the same operation, the @2 header advance and
    /// (at the threshold) the snapshot, in one transaction.
    /// </summary>
    public async Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? risk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.DigestVersion != PaperDigestV2.DigestVersion)
        {
            return RequiresTransition(account.AccountId);
        }

        var s = account.Records();

        if (s.PositionEvents.Any(e => e.SecurityId is null || e.Sequence is null))
        {
            return new(PaperSaveOutcome.LegacyPositionIdentity,
                "LegacyPositionIdentityMigrationRequired: a position event without a SecurityId cannot be persisted; no ticker is mapped to a SecurityId.");
        }

        if (PaperRecordMapping.PrecisionProblem(s) is { } problem)
        {
            return new(PaperSaveOutcome.PrecisionExceeded, problem);
        }

        await EnsureSchemaAsync(s.AccountId, cancellationToken).ConfigureAwait(false);

        var owned = _db.Database.CurrentTransaction is null;
        await using var transaction = owned ? await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;

        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(AccountLock(s.AccountId), cancellationToken).ConfigureAwait(false);

            var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == s.AccountId, cancellationToken).ConfigureAwait(false);
            var baseSequence = header?.Sequence ?? 0L;
            long baseLedger = header?.LedgerEntryCount ?? 0;

            if (header is null && (s.BaseSequence > 0 || s.LedgerOffset > 0))
            {
                return new(PaperSaveOutcome.ConcurrentWriteRejected, "the account was resumed from a snapshot but no stored account exists; nothing was written");
            }

            if (header is not null)
            {
                if (header.DigestVersion != PaperDigestV2.DigestVersion)
                {
                    return RequiresTransition(s.AccountId);
                }

                if (s.Sequence == baseSequence)
                {
                    var current = account.RunningState();

                    return current.Commitment == header.DigestV2Commitment && current.StateDigest() == header.StateDigestV2 && account.LedgerEntryCount == header.LedgerEntryCount
                        ? new(PaperSaveOutcome.NothingToSave, "the stored account is identical")
                        : new(PaperSaveOutcome.ConcurrentWriteRejected, "the stored account has this sequence with different content");
                }

                if (s.Sequence < baseSequence || account.LedgerEntryCount < baseLedger || baseSequence < s.BaseSequence || baseLedger < s.LedgerOffset)
                {
                    return new(PaperSaveOutcome.ConcurrentWriteRejected, "the account is behind (or resumed past) the stored one");
                }

                // Continuity: the account must be the stored @2 history plus new records, not a different history that happens
                // to be longer. Its chain heads at the stored cursors must equal the stored heads exactly.
                if (account.HistoryHeadAt(baseSequence) != header.HistoryHead || account.LedgerHeadAt(baseLedger) != header.LedgerHead)
                {
                    return new(PaperSaveOutcome.ConcurrentWriteRejected, "the account diverges from the stored history; nothing was written");
                }
            }

            var state = account.RunningState();
            var lastSnapshot = header?.LastSnapshotSequence ?? 0L;
            var snapshot = state.Sequence >= lastSnapshot + PaperSnapshotRows.Threshold
                ? PaperSnapshotRows.Create(state, PaperSnapshotKind.Threshold, _time.GetUtcNow().UtcDateTime)
                : null;

            StageHeader(s, state, header, snapshot?.SnapshotSequence ?? lastSnapshot);
            PaperRecordMapping.StageRecords(_db, s, baseSequence, baseLedger);

            if (snapshot is not null)
            {
                // In the same unit: EF orders the snapshot's INSERT after the header it references.
                _db.PaperAccountSnapshots.Add(snapshot);
            }

            if (risk is not null)
            {
                RiskAssessmentStaging.Stage(_db, risk);
            }

            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new(PaperSaveOutcome.Saved, $"saved through sequence {s.Sequence}" + (snapshot is null ? string.Empty : $"; snapshot at {snapshot.SnapshotSequence}"));
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(PaperSaveOutcome.ConcurrentWriteRejected, "another writer advanced the account first; nothing was written");
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: UniqueViolation } unique)
        {
            return unique.ConstraintName is IdempotencyIndex or OrderPrimaryKey
                ? new(PaperSaveOutcome.IdempotencyConflict, "the idempotency key is already bound to a stored order; nothing was written")
                : new(PaperSaveOutcome.ConcurrentWriteRejected, "a record with the same identity was committed first (" + unique.ConstraintName + "); nothing was written");
        }
        catch (Exception exception) when (IsSerializationFailure(exception))
        {
            return new(PaperSaveOutcome.ConcurrentWriteRejected, "a concurrent transaction changed the account; nothing was written");
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    public async Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await EnsureSchemaAsync(accountId.Trim(), cancellationToken).ConfigureAwait(false);

        // PAPER-SOAK-1: one snapshot for the header and every child table. At READ COMMITTED each statement sees its own
        // snapshot, so a writer committing between them produced children newer than the header. REPEATABLE READ fixes the
        // snapshot at the first statement; nothing is written, so it never conflicts. An ambient transaction is joined.
        if (_db.Database.CurrentTransaction is not null)
        {
            return await LoadConsistentAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var account = await LoadConsistentAsync(accountId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return account;
    }

    /// <summary>
    /// PAPER-HARDENING-1B: this build reads and writes migration 18's columns and tables. Against a database without them (the
    /// real paper environment at 16 today, or 17) it refuses with SchemaNotDeployed before any statement that would name a
    /// missing table or column; checked once per store.
    /// </summary>
    private async Task EnsureSchemaAsync(string accountId, CancellationToken cancellationToken)
    {
        if (_schemaChecked)
        {
            return;
        }

        if (!await PaperPersistenceMigration.IsDeployedAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            throw new PaperAccountUnavailableException(accountId, PaperAccountUnavailableException.SchemaNotDeployed,
                "migrations 16, 17, 18 and 19 are not all applied to this database; this build neither reads nor writes paper state here");
        }

        _schemaChecked = true;
    }

    private async Task<PaperAccount?> LoadConsistentAsync(string accountId, CancellationToken cancellationToken)
    {
        var id = accountId.Trim();
        var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

        if (header is null)
        {
            return null;
        }

        return header.DigestVersion == 1
            ? await LoadV1Async(header, cancellationToken).ConfigureAwait(false)
            : await LoadV2Async(header, cancellationToken).ConfigureAwait(false);
    }

    // ---- @2 bounded load -------------------------------------------------------------------------------------------

    private async Task<PaperAccount> LoadV2Async(PaperAccountRecord header, CancellationToken cancellationToken)
    {
        var id = header.AccountId;
        var refusals = new List<string>();
        long? before = null;

        while (true)
        {
            var query = _db.PaperAccountSnapshots.AsNoTracking().Where(x => x.AccountId == id && x.SnapshotSequence <= header.Sequence);

            if (before is { } b)
            {
                query = query.Where(x => x.SnapshotSequence < b);
            }

            var row = await query.OrderByDescending(x => x.SnapshotSequence).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            PaperRunningState? start;

            if (row is null)
            {
                // Only an account that never had a snapshot resumes from genesis; one that had snapshots and lost them all is
                // refused for an operator rebuild rather than silently replayed in full.
                if (header.LastSnapshotSequence == 0 && refusals.Count == 0)
                {
                    start = PaperRunningState.Genesis(id, Currency.Create(header.Currency));
                }
                else
                {
                    throw new PaperAccountUnavailableException(id, PaperAccountUnavailableException.SnapshotUnavailable,
                        "no snapshot validates" + (refusals.Count == 0 ? string.Empty : ": " + string.Join("; ", refusals)) + ". Run the operator snapshot rebuild.");
                }
            }
            else
            {
                before = row.SnapshotSequence;
                var (validated, refusal) = PaperSnapshotRows.Validate(row, id, header.Currency, header.Sequence, header.LedgerEntryCount);

                if (validated is not null && row.Kind == nameof(PaperSnapshotKind.Transition)
                    && !await _db.PaperDigestTransitions.AsNoTracking().AnyAsync(t => t.AccountId == id && t.TransitionSequence == row.SnapshotSequence
                        && t.V2Commitment == row.Commitment && t.SnapshotDigest == row.SnapshotDigest, cancellationToken).ConfigureAwait(false))
                {
                    (validated, refusal) = (null, "transition snapshot does not match its anchor");
                }

                if (validated is null)
                {
                    refusals.Add($"snapshot {row.SnapshotSequence}: {refusal}");
                    continue;
                }

                start = validated;
            }

            if (header.Sequence - start.Sequence > MaxActiveTailRecords || header.LedgerEntryCount - start.LedgerEntryCount > MaxActiveTailRecords)
            {
                throw new PaperAccountUnavailableException(id, PaperAccountUnavailableException.ActiveTailTooLarge,
                    $"the tail after snapshot {start.Sequence} ({header.Sequence - start.Sequence} sequences, {header.LedgerEntryCount - start.LedgerEntryCount} ledger entries) exceeds {MaxActiveTailRecords}"
                    + (refusals.Count == 0 ? string.Empty : " (" + string.Join("; ", refusals) + ")") + ". Run the operator snapshot rebuild.");
            }

            var tail = await TailAsync(header, start.Sequence, start.LedgerEntryCount, cancellationToken).ConfigureAwait(false);

            try
            {
                return PaperAccount.Resume(start, tail, new EfPaperHistoryLookup(_db), header.DigestV2Commitment, header.StateDigestV2);
            }
            catch (DomainRuleViolationException e) when (e.Rule == PositionOrderBoundary.ViolationCode && start.Sequence > 0)
            {
                refusals.Add($"snapshot {start.Sequence}: PaperSnapshotPositionOrderViolated");
            }
            catch (DomainRuleViolationException e) when (e.Rule == "PaperAccount.TailInconsistent")
            {
                throw new PaperAccountUnavailableException(id, PaperAccountUnavailableException.TailInconsistent, e.Message);
            }
        }
    }

    /// <summary>Everything after (sequence, ledger ordinal): bounded by the tail guard, never the prefix.</summary>
    internal async Task<PaperAccountTail> TailAsync(PaperAccountRecord header, long afterSequence, long fromOrdinal, CancellationToken cancellationToken)
    {
        var id = header.AccountId;
        var fromOrdinalInt = checked((int)fromOrdinal);

        var ledger = await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && EF.Property<int?>(e, PaperShadow.Ordinal) >= fromOrdinalInt)
            .OrderBy(e => EF.Property<int?>(e, PaperShadow.Ordinal))
            .Select(e => new { Entry = e, Ordinal = EF.Property<int?>(e, PaperShadow.Ordinal) })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < ledger.Count; i++)
        {
            if (ledger[i].Ordinal != fromOrdinal + i)
            {
                throw new PaperAccountUnavailableException(id, PaperAccountUnavailableException.TailInconsistent,
                    $"PaperAccountTailInconsistent: ledger ordinal {fromOrdinal + i} is missing (found {ledger[i].Ordinal})");
            }
        }

        var positions = await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && e.Sequence > afterSequence)
            .OrderBy(e => e.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Literal states, so the condition implies ix_paper_orders_account_active's predicate; the other arm is
        // ix_paper_orders_account_last_transition.
        var orders = await _db.PaperOrders.AsNoTracking()
            .Where(o => o.AccountId == id
                && ((o.State != "Filled" && o.State != "Cancelled" && o.State != "Rejected" && o.State != "Expired" && o.State != "Resolved")
                    || o.LastTransitionSequence > afterSequence))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var orderIds = orders.Select(o => o.OrderIntentId).ToList();
        var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => orderIds.Contains(t.OrderIntentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);
        var fills = (await _db.PaperFills.AsNoTracking().Where(f => orderIds.Contains(f.OrderIntentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.OrderIntentId);

        var audit = await _db.PaperAuditEntries.AsNoTracking().Where(a => a.AccountId == id && a.Sequence > afterSequence).OrderBy(a => a.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var items = await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id && r.Sequence > afterSequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var summaries = await _db.PaperReconciliations.AsNoTracking().Where(r => r.AccountId == id && r.Sequence > afterSequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PaperAccountTail(
            header.Sequence,
            header.LedgerEntryCount,
            Enum.Parse<AccountExecutionState>(header.State),
            header.ReconciliationRequired,
            [.. ledger.Select(l => l.Entry)],
            positions,
            [.. orders.Select(o => PaperRecordMapping.Order(o, transitions[o.OrderIntentId], fills[o.OrderIntentId]))],
            [.. audit.Select(PaperRecordMapping.Audit)],
            PaperRecordMapping.Reconciliations(summaries, items));
    }

    // ---- @1 full path (read-only) ------------------------------------------------------------------------------------

    private async Task<PaperAccount> LoadV1Async(PaperAccountRecord header, CancellationToken cancellationToken)
    {
        var id = header.AccountId;

        if (header.Sequence > MaxV1RehydrationSequence)
        {
            throw new PaperHistoryTooLargeException(id, header.Sequence);
        }

        var currency = Currency.Create(header.Currency);

        var ledger = await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id)
            .OrderBy(e => EF.Property<int?>(e, PaperShadow.Ordinal))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var positions = await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id)
            .OrderBy(e => e.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var orders = await _db.PaperOrders.AsNoTracking().Where(o => o.AccountId == id).OrderBy(o => o.CreatedAtUtc).ThenBy(o => o.OrderIntentId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => t.AccountId == id).OrderBy(t => t.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);

        var fills = (await _db.PaperFills.AsNoTracking().Where(f => f.AccountId == id).OrderBy(f => f.OrderIntentId).ThenBy(f => f.FillNumber)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.OrderIntentId);

        var audit = await _db.PaperAuditEntries.AsNoTracking().Where(a => a.AccountId == id).OrderBy(a => a.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var items = await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id).OrderBy(r => r.Sequence).ThenBy(r => r.Ordinal)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var summaries = await _db.PaperReconciliations.AsNoTracking().Where(r => r.AccountId == id).OrderBy(r => r.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var snapshot = new PaperAccountSnapshot(
            header.AccountId,
            currency,
            Enum.Parse<AccountExecutionState>(header.State),
            header.ReconciliationRequired,
            header.Sequence,
            ledger,
            positions,
            [.. orders.Select(o => PaperRecordMapping.Order(o, transitions[o.OrderIntentId], fills[o.OrderIntentId]))],
            [.. audit.Select(PaperRecordMapping.Audit)],
            PaperRecordMapping.Reconciliations(summaries, items),
            header.StateDigest ?? string.Empty,
            header.AuditDigest ?? string.Empty);

        return PaperAccount.Rehydrate(snapshot);
    }

    // ---- staging -------------------------------------------------------------------------------------------------

    private void StageHeader(PaperAccountRecords s, PaperRunningState state, PaperAccountRecord? stored, long lastSnapshotSequence)
    {
        if (stored is null)
        {
            // Born on the @2 chain: no @1 history exists, so no @1 digest is fabricated.
            _db.PaperAccounts.Add(new PaperAccountRecord
            {
                AccountId = s.AccountId,
                Currency = s.Currency.Code,
                State = s.State.ToString(),
                ReconciliationRequired = s.ReconciliationRequired,
                Sequence = s.Sequence,
                LedgerEntryCount = checked((int)state.LedgerEntryCount),
                StateDigest = null,
                AuditDigest = null,
                DigestVersion = PaperDigestV2.DigestVersion,
                HistoryHead = state.HistoryHead,
                LedgerHead = state.LedgerHead,
                DigestV2Commitment = state.Commitment,
                StateDigestV2 = state.StateDigest(),
                LastSnapshotSequence = lastSnapshotSequence,
            });

            return;
        }

        // Attached at the stored values, then advanced: the UPDATE carries WHERE sequence = <stored> AND digest_version = 2, so a
        // concurrent writer that advanced first leaves this one updating no row, and the whole save fails. The @1 digest columns
        // and digest_version are never modified by an @2 save.
        var header = new PaperAccountRecord
        {
            AccountId = stored.AccountId,
            Currency = stored.Currency,
            State = stored.State,
            ReconciliationRequired = stored.ReconciliationRequired,
            Sequence = stored.Sequence,
            LedgerEntryCount = stored.LedgerEntryCount,
            StateDigest = stored.StateDigest,
            AuditDigest = stored.AuditDigest,
            DigestVersion = stored.DigestVersion,
            HistoryHead = stored.HistoryHead,
            LedgerHead = stored.LedgerHead,
            DigestV2Commitment = stored.DigestV2Commitment,
            StateDigestV2 = stored.StateDigestV2,
            LastSnapshotSequence = stored.LastSnapshotSequence,
        };

        _db.PaperAccounts.Attach(header);
        header.State = s.State.ToString();
        header.ReconciliationRequired = s.ReconciliationRequired;
        header.Sequence = s.Sequence;
        header.LedgerEntryCount = checked((int)state.LedgerEntryCount);
        header.HistoryHead = state.HistoryHead;
        header.LedgerHead = state.LedgerHead;
        header.DigestV2Commitment = state.Commitment;
        header.StateDigestV2 = state.StateDigest();
        header.LastSnapshotSequence = lastSnapshotSequence;
    }

    private static PaperSaveResult RequiresTransition(string accountId) =>
        new(PaperSaveOutcome.RequiresDigestTransition,
            $"{PaperAccount.RequiresDigestTransitionCode}: account {accountId} is on the @1 digests and is read-only under this runtime until the operator transition moves it to @2; nothing was written.");
}

/// <summary>A persisted @1 history larger than the @1 full path may rebuild. Refused, never truncated.</summary>
public sealed class PaperHistoryTooLargeException(string accountId, long sequence)
    : InvalidOperationException($"Paper account {accountId} has {sequence} sequenced @1 records; the most the @1 full path rebuilds is {EfPaperAccountStore.MaxV1RehydrationSequence}. Transition it to @2.");
