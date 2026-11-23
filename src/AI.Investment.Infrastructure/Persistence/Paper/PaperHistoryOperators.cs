using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AI.Investment.Infrastructure.Persistence.Paper;

public enum PaperTransitionOutcome
{
    Unknown = 0,
    Transitioned = 1,

    /// <summary>The account is already on @2 by an anchored transition (PaperDigestTransitionAlreadyApplied): nothing changes.</summary>
    AlreadyApplied = 2,

    /// <summary>The request contradicts the recorded transition or the stored @1 evidence (PaperDigestTransitionConflict).</summary>
    Conflict = 3,

    /// <summary>Not transitioned; nothing was written.</summary>
    Refused = 4,
}

/// <summary>Where a fault may be injected into a transition (tests only). Every point before the commit leaves nothing.</summary>
public enum PaperTransitionStage
{
    BeforeLock = 1,
    AfterLock = 2,
    DuringV1Verification = 3,
    AfterV2Computation = 4,
    AfterSnapshotInsert = 5,
    AfterAnchorInsert = 6,
    AfterHeaderUpdate = 7,
    BeforeCommit = 8,
    AfterCommit = 9,
}

public sealed record PaperTransitionResult(PaperTransitionOutcome Outcome, string Code, string Detail, PaperDigestTransitionRecord? Anchor);

/// <summary>
/// PAPER-HARDENING-1B (ADR §7-§8): the operator-driven @1 -> @2 transition of ONE account. Never automatic: migration 18
/// transitions nothing, and the runtime only refuses writes to an @1 account.
/// </summary>
/// <remarks>
/// <para><strong>Fence.</strong> The account's advisory lock (the key every 1B save and rebuild takes) is held for the whole
/// transition, at session level so it is held BEFORE the REPEATABLE READ snapshot is taken; the header is then updated with
/// <c>WHERE sequence = @verified AND digest_version = 1</c>, so even a writer that takes no lock (a pre-1B binary) makes the
/// transition fail rather than race it.</para>
/// <para><strong>Verify, then compute.</strong> The full @1 history is read in keyset chunks; every rehydration rule and the
/// stored <c>paper-account-state@1</c> / <c>-audit@1</c> digests must reproduce exactly. The @2 chains, the running state and
/// the first snapshot are then computed from the same verified rows.</para>
/// <para><strong>One transaction.</strong> The Transition snapshot, the anchor (final @1 digests, counts, @2 values) and the
/// header advance commit together. Before the commit the account is reloaded through the @2 path inside the same transaction
/// and its economics must equal the verified @1 state exactly; otherwise everything rolls back.</para>
/// <para><strong>Idempotent.</strong> transition_id is a pure function of the verified history. A retry after a lost
/// acknowledgement finds the anchor (AlreadyApplied); an expectation that contradicts it is a Conflict.</para>
/// <para>The caller supplies a context whose write window is open; the operator role writes the anchor and digest_version,
/// which paper_runtime is never granted.</para>
/// </remarks>
public sealed class PaperDigestTransitionOperator
{
    public const string ToolVersion = "paper-transition-operator@1";
    public const string AlreadyAppliedCode = "PaperDigestTransitionAlreadyApplied";
    public const string ConflictCode = "PaperDigestTransitionConflict";

    private readonly AppDbContext _db;
    private readonly TimeProvider _time;
    private readonly int _chunk;
    private readonly Func<PaperTransitionStage, Task>? _fault;

    public PaperDigestTransitionOperator(AppDbContext db, TimeProvider? time = null, int chunkSize = PaperHistoryScanner.DefaultChunkSize, Func<PaperTransitionStage, Task>? fault = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _time = time ?? TimeProvider.System;
        _chunk = chunkSize;
        _fault = fault;
    }

    public async Task<PaperTransitionResult> TransitionAsync(string accountId, string operatorReference, string? expectedV1StateDigest = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorReference);

        var id = accountId.Trim();
        await Fault(PaperTransitionStage.BeforeLock).ConfigureAwait(false);

        await using var session = await PaperSessionLock.AcquireAsync(_db, id, cancellationToken).ConfigureAwait(false);
        await Fault(PaperTransitionStage.AfterLock).ConfigureAwait(false);

        var committed = false;

        try
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);

            var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

            if (header is null)
            {
                return new(PaperTransitionOutcome.Refused, "PaperAccountNotFound", "no such account", null);
            }

            var existing = await _db.PaperDigestTransitions.AsNoTracking().SingleOrDefaultAsync(t => t.AccountId == id, cancellationToken).ConfigureAwait(false);

            if (header.DigestVersion == PaperDigestV2.DigestVersion)
            {
                return existing is null
                    ? new(PaperTransitionOutcome.Refused, "PaperAccountNativeV2", "the account was born on @2 and has no @1 history to transition", null)
                    : expectedV1StateDigest is not null && expectedV1StateDigest != existing.V1StateDigest
                        ? new(PaperTransitionOutcome.Conflict, ConflictCode, "the account was transitioned from a different @1 state", existing)
                        : new(PaperTransitionOutcome.AlreadyApplied, AlreadyAppliedCode, "the account is already on @2 by transition " + existing.TransitionId, existing);
            }

            if (existing is not null)
            {
                return new(PaperTransitionOutcome.Conflict, ConflictCode, "an anchor exists but the header is still @1; the evidence is inconsistent and needs investigation", existing);
            }

            if (header.StateDigest is not { Length: 64 } v1State || header.AuditDigest is not { Length: 64 } v1Audit)
            {
                return new(PaperTransitionOutcome.Refused, "PaperV1EvidenceMissing", "the @1 header carries no @1 digests", null);
            }

            if (expectedV1StateDigest is not null && expectedV1StateDigest != v1State)
            {
                return new(PaperTransitionOutcome.Conflict, ConflictCode, "the stored @1 state digest is not the one the operator expected", null);
            }

            var faulted = false;
            var scanner = new PaperHistoryScanner(_db, _chunk, async _ =>
            {
                if (!faulted)
                {
                    faulted = true;
                    await Fault(PaperTransitionStage.DuringV1Verification).ConfigureAwait(false);
                }
            });

            PaperHistoryScan scan;

            try
            {
                scan = await scanner.ScanAsync(header, new PaperScanOptions(true, true, new HashSet<long>(), new HashSet<long>()), cancellationToken).ConfigureAwait(false);
            }
            catch (DomainRuleViolationException e)
            {
                return new(PaperTransitionOutcome.Refused, "PaperV1VerificationFailed", e.Message, null);
            }

            if (scan.V1StateDigest != v1State || scan.V1AuditDigest != v1Audit)
            {
                return new(PaperTransitionOutcome.Refused, "PaperV1VerificationFailed",
                    "the @1 history does not reproduce the stored paper-account-state@1 / -audit@1 digests; nothing was transitioned", null);
            }

            var state = scan.State!;
            var commitment = state.Commitment;
            var stateDigest = state.StateDigest();
            await Fault(PaperTransitionStage.AfterV2Computation).ConfigureAwait(false);

            var now = _time.GetUtcNow().UtcDateTime;
            var snapshot = PaperSnapshotRows.Create(state, PaperSnapshotKind.Transition, now);
            _db.PaperAccountSnapshots.Add(snapshot);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            await Fault(PaperTransitionStage.AfterSnapshotInsert).ConfigureAwait(false);

            var anchor = new PaperDigestTransitionRecord
            {
                AccountId = id,
                TransitionId = PaperDigestV2.TransitionId(id, header.Sequence, v1State, v1Audit, commitment),
                TransitionSequence = header.Sequence,
                V1StateDigest = v1State,
                V1AuditDigest = v1Audit,
                V1OrderCount = scan.Counts.Orders,
                V1TransitionCount = scan.Counts.Transitions,
                V1FillCount = scan.Counts.Fills,
                V1AuditCount = scan.Counts.Audit,
                V1LedgerCount = scan.Counts.Ledger,
                V1PositionEventCount = scan.Counts.PositionEvents,
                V1ReconciliationCount = scan.Counts.Reconciliations,
                V2HistoryHead = state.HistoryHead,
                V2LedgerHead = state.LedgerHead,
                V2Commitment = commitment,
                V2StateDigest = stateDigest,
                SnapshotDigest = snapshot.SnapshotDigest,
                AccountingPolicyVersion = state.AccountingPolicyVersion,
                DigestVersion = PaperDigestV2.DigestVersion,
                TransitionToolVersion = ToolVersion,
                TransitionedAtUtc = now,
                OperatorReference = operatorReference.Trim(),
            };

            _db.PaperDigestTransitions.Add(anchor);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            await Fault(PaperTransitionStage.AfterAnchorInsert).ConfigureAwait(false);

            // The @1 digest columns are NOT touched: they stay frozen at the verified values the anchor records.
            var row = Copy(header);
            _db.PaperAccounts.Attach(row);
            row.DigestVersion = PaperDigestV2.DigestVersion;
            row.HistoryHead = state.HistoryHead;
            row.LedgerHead = state.LedgerHead;
            row.DigestV2Commitment = commitment;
            row.StateDigestV2 = stateDigest;
            row.LastSnapshotSequence = header.Sequence;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            await Fault(PaperTransitionStage.AfterHeaderUpdate).ConfigureAwait(false);

            // Reload through the @2 path inside this transaction: the economics must be exactly the verified @1 state.
            var reloaded = await new EfPaperAccountStore(_db, _time).LoadAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("the transitioned account did not reload");
            var after = reloaded.RunningState();

            if (after.StateDigest() != stateDigest || after.Commitment != commitment || reloaded.Cash.Amount != state.Balance(Domain.Capital.LedgerAccount.Cash).Amount
                || reloaded.Positions.Positions.Count != state.Positions.Count)
            {
                return new(PaperTransitionOutcome.Refused, "PaperTransitionReloadMismatch", "the @2 reload does not equal the verified @1 economics; rolled back", null);
            }

            await Fault(PaperTransitionStage.BeforeCommit).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
            await Fault(PaperTransitionStage.AfterCommit).ConfigureAwait(false);

            return new(PaperTransitionOutcome.Transitioned, "PaperDigestTransitioned", $"transitioned at sequence {header.Sequence}; transition {anchor.TransitionId}", anchor);
        }
        catch (DbUpdateConcurrencyException) when (!committed)
        {
            return new(PaperTransitionOutcome.Refused, "PaperTransitionConcurrentWriter", "a writer advanced the account during the transition; nothing was transitioned", null);
        }
        catch (Exception e) when (!committed && EfPaperAccountStore.IsSerializationFailure(e))
        {
            return new(PaperTransitionOutcome.Refused, "PaperTransitionConcurrentWriter", "a concurrent transaction changed the account; nothing was transitioned", null);
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    private Task Fault(PaperTransitionStage stage) => _fault?.Invoke(stage) ?? Task.CompletedTask;

    internal static PaperAccountRecord Copy(PaperAccountRecord h) => new()
    {
        AccountId = h.AccountId,
        Currency = h.Currency,
        State = h.State,
        ReconciliationRequired = h.ReconciliationRequired,
        Sequence = h.Sequence,
        LedgerEntryCount = h.LedgerEntryCount,
        StateDigest = h.StateDigest,
        AuditDigest = h.AuditDigest,
        DigestVersion = h.DigestVersion,
        HistoryHead = h.HistoryHead,
        LedgerHead = h.LedgerHead,
        DigestV2Commitment = h.DigestV2Commitment,
        StateDigestV2 = h.StateDigestV2,
        LastSnapshotSequence = h.LastSnapshotSequence,
    };
}

/// <summary>
/// The account's advisory lock held at SESSION level - the same key the 1B saves take at transaction level, so each excludes
/// the other - acquired before any transaction snapshot is taken. Released on dispose, or by PostgreSQL when the session ends.
/// </summary>
internal sealed class PaperSessionLock : IAsyncDisposable
{
    private readonly AppDbContext _db;
    private readonly string _accountId;

    private PaperSessionLock(AppDbContext db, string accountId) => (_db, _accountId) = (db, accountId);

    public static async Task<PaperSessionLock> AcquireAsync(AppDbContext db, string accountId, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({"paper-account:" + accountId}, 0))", cancellationToken).ConfigureAwait(false);

        return new PaperSessionLock(db, accountId);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({"paper-account:" + _accountId}, 0))").ConfigureAwait(false);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}

public sealed record PaperDeepVerification(string AccountId, bool Green, int DigestVersion, string? Commitment, IReadOnlyList<string> Findings, PaperV1RecordCounts? Counts);

/// <summary>
/// PAPER-HARDENING-1B (ADR §9): the deep history verifier - read-only, operator-run, chunked. It recomputes both chains from
/// genesis and checks the transition anchor, every retained snapshot's commitment, and the header's current heads; with
/// <c>verifyState</c>, the running state against <c>paper-account-state@2</c>. An @1 account is verified against its @1
/// digests instead. Runtime validation (bounded snapshot + tail) deliberately does not do this on every load.
/// </summary>
/// <remarks>
/// It detects any edit, insert, delete or reorder of an authoritative history row, before or after a snapshot, and any
/// inconsistency between history, snapshots, anchor and header. It does NOT protect against an actor who can rewrite history,
/// snapshots, digests and anchor together (for example a database superuser): without an external seal such a forgery is
/// self-consistent.
/// </remarks>
public sealed class PaperHistoryVerifier(AppDbContext db, int chunkSize = PaperHistoryScanner.DefaultChunkSize)
{
    private readonly AppDbContext _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<PaperDeepVerification> VerifyAsync(string accountId, bool verifyState = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var id = accountId.Trim();
        var findings = new List<string>();

        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);

        var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

        if (header is null)
        {
            return new(id, false, 0, null, ["no such account"], null);
        }

        var scanner = new PaperHistoryScanner(_db, chunkSize);

        try
        {
            if (header.DigestVersion == 1)
            {
                var v1 = await scanner.ScanAsync(header, new PaperScanOptions(false, true, new HashSet<long>(), new HashSet<long>()), cancellationToken).ConfigureAwait(false);

                if (v1.V1StateDigest != header.StateDigest || v1.V1AuditDigest != header.AuditDigest)
                {
                    findings.Add("the @1 history does not reproduce the stored @1 digests");
                }

                return new(id, findings.Count == 0, 1, null, findings, v1.Counts);
            }

            var anchor = await _db.PaperDigestTransitions.AsNoTracking().SingleOrDefaultAsync(t => t.AccountId == id, cancellationToken).ConfigureAwait(false);
            var snapshots = await _db.PaperAccountSnapshots.AsNoTracking().Where(s => s.AccountId == id).OrderBy(s => s.SnapshotSequence)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            var historyCheckpoints = snapshots.Select(s => s.SnapshotSequence).Append(anchor?.TransitionSequence ?? 0).ToHashSet();
            var ledgerCheckpoints = snapshots.Select(s => s.LedgerEntryCount).Append(anchor?.V1LedgerCount ?? 0).ToHashSet();

            var scan = await scanner.ScanAsync(header, new PaperScanOptions(verifyState, false, historyCheckpoints, ledgerCheckpoints), cancellationToken).ConfigureAwait(false);

            if (scan.HistoryHead != header.HistoryHead || scan.LedgerHead != header.LedgerHead || scan.Commitment != header.DigestV2Commitment)
            {
                findings.Add("the recomputed chain heads do not equal the header's");
            }

            if (anchor is not null)
            {
                if (PaperDigestV2.TransitionId(id, anchor.TransitionSequence, anchor.V1StateDigest, anchor.V1AuditDigest, anchor.V2Commitment) != anchor.TransitionId)
                {
                    findings.Add("the transition anchor's id does not recompute");
                }

                if (!scan.HistoryHeads.TryGetValue(anchor.TransitionSequence, out var h) || h != anchor.V2HistoryHead
                    || !scan.LedgerHeads.TryGetValue(anchor.V1LedgerCount, out var l) || l != anchor.V2LedgerHead
                    || PaperDigestV2.Commitment(h, anchor.TransitionSequence, l, anchor.V1LedgerCount) != anchor.V2Commitment)
                {
                    findings.Add($"the history before the transition (sequence {anchor.TransitionSequence}) does not reproduce the anchor's @2 heads");
                }

                if (header.StateDigest != anchor.V1StateDigest || header.AuditDigest != anchor.V1AuditDigest)
                {
                    findings.Add("the header's frozen @1 digests differ from the anchor's");
                }
            }

            foreach (var s in snapshots)
            {
                var (state, refusal) = PaperSnapshotRows.Validate(s, id, header.Currency, header.Sequence, header.LedgerEntryCount);

                if (state is null)
                {
                    findings.Add($"snapshot {s.SnapshotSequence}: {refusal}");
                    continue;
                }

                if (!scan.HistoryHeads.TryGetValue(s.SnapshotSequence, out var h) || !scan.LedgerHeads.TryGetValue(s.LedgerEntryCount, out var l)
                    || PaperDigestV2.Commitment(h, s.SnapshotSequence, l, s.LedgerEntryCount) != s.Commitment)
                {
                    findings.Add($"snapshot {s.SnapshotSequence}: its commitment does not match the recomputed history");
                }
            }

            if (verifyState && scan.State!.StateDigest() != header.StateDigestV2)
            {
                findings.Add("the recomputed running state does not reproduce the header's paper-account-state@2");
            }

            return new(id, findings.Count == 0, 2, scan.Commitment, findings, scan.Counts);
        }
        catch (DomainException e)
        {
            findings.Add(e.Message);

            return new(id, false, header.DigestVersion, null, findings, null);
        }
    }
}

public sealed record PaperRebuildResult(string Outcome, long SnapshotSequence, string? SnapshotDigest, string Detail);

/// <summary>
/// PAPER-HARDENING-1B (ADR §10): the governed operator rebuild of an @2 account's snapshot, and the snapshot retention. Both
/// read the authoritative history in chunks; neither touches an economic row.
/// </summary>
public sealed class PaperSnapshotMaintenance
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _time;
    private readonly int _chunk;

    public PaperSnapshotMaintenance(AppDbContext db, TimeProvider? time = null, int chunkSize = PaperHistoryScanner.DefaultChunkSize)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _time = time ?? TimeProvider.System;
        _chunk = chunkSize;
    }

    /// <summary>
    /// Recomputes the chains and the running state from genesis, requires them to equal the header's commitment and
    /// <c>paper-account-state@2</c>, and writes a Rebuild snapshot at the header's sequence. Deterministic: two rebuilds of the
    /// same history give the same snapshot digest (the creation time is outside every digest).
    /// </summary>
    public async Task<PaperRebuildResult> RebuildAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var id = accountId.Trim();

        await using var session = await PaperSessionLock.AcquireAsync(_db, id, cancellationToken).ConfigureAwait(false);
        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);

        try
        {
            var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

            if (header is null || header.DigestVersion != PaperDigestV2.DigestVersion)
            {
                return new("Refused", 0, null, header is null ? "no such account" : "an @1 account has no @2 snapshot to rebuild; transition it");
            }

            if (header.Sequence == 0)
            {
                return new("Refused", 0, null, "the account has no history yet");
            }

            var scan = await new PaperHistoryScanner(_db, _chunk).ScanAsync(header, new PaperScanOptions(true, false, new HashSet<long>(), new HashSet<long>()), cancellationToken).ConfigureAwait(false);
            var state = scan.State!;

            if (state.Commitment != header.DigestV2Commitment || state.StateDigest() != header.StateDigestV2)
            {
                return new("Refused", header.Sequence, null, "PaperRebuildHeaderMismatch: the authoritative history does not reproduce the header; the history is suspect, nothing was written");
            }

            var snapshot = PaperSnapshotRows.Create(state, PaperSnapshotKind.Rebuild, _time.GetUtcNow().UtcDateTime);
            var existing = await _db.PaperAccountSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(s => s.AccountId == id && s.SnapshotSequence == header.Sequence, cancellationToken).ConfigureAwait(false);

            var replaced = false;

            if (existing is not null)
            {
                if (existing.SnapshotDigest == snapshot.SnapshotDigest && PaperSnapshotRows.Validate(existing, id, header.Currency, header.Sequence, header.LedgerEntryCount).State is not null)
                {
                    return new("NoChange", header.Sequence, existing.SnapshotDigest, "an identical, valid snapshot already exists at this sequence");
                }

                // The snapshot at this sequence does not validate (or does not match the authoritative history). It is
                // non-authoritative, so this explicit operator rebuild replaces it - except a Transition snapshot, which the
                // anchor holds forever (its foreign key refuses the delete) and which is reported instead.
                if (existing.Kind == nameof(PaperSnapshotKind.Transition))
                {
                    return new("Refused", header.Sequence, existing.SnapshotDigest, "the Transition snapshot at this sequence does not validate; it is anchor evidence and is never replaced - investigate");
                }

                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM paper_account_snapshots WHERE account_id = {id} AND snapshot_sequence = {header.Sequence} AND kind <> 'Transition'", cancellationToken).ConfigureAwait(false);
                replaced = true;
            }

            _db.PaperAccountSnapshots.Add(snapshot);

            if (header.Sequence > header.LastSnapshotSequence)
            {
                var row = PaperDigestTransitionOperator.Copy(header);
                _db.PaperAccounts.Attach(row);
                row.LastSnapshotSequence = header.Sequence;
            }

            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return new("Rebuilt", header.Sequence, snapshot.SnapshotDigest,
                $"Rebuild snapshot at {header.Sequence} from {scan.Sequence} sequences and {scan.LedgerEntryCount} ledger entries" + (replaced ? "; it replaced an invalid snapshot at that sequence" : string.Empty));
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Retention: keeps the Transition snapshot forever and the newest <see cref="PaperSnapshotRows.RetainedNormalSnapshots"/>
    /// VALID other snapshots; deletes only older Threshold/Rebuild snapshots, and only once three valid newer ones exist - a
    /// replacement is always committed and verified first. Anchors are never touched. Operator-run: paper_runtime holds no
    /// DELETE privilege.
    /// </summary>
    public async Task<IReadOnlyList<long>> PruneAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var id = accountId.Trim();

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlInterpolatedAsync(EfPaperAccountStore.AccountLock(id), cancellationToken).ConfigureAwait(false);

        var header = await _db.PaperAccounts.AsNoTracking().SingleAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);
        var rows = await _db.PaperAccountSnapshots.AsNoTracking().Where(s => s.AccountId == id && s.Kind != nameof(PaperSnapshotKind.Transition))
            .OrderByDescending(s => s.SnapshotSequence).ToListAsync(cancellationToken).ConfigureAwait(false);

        var kept = rows.Where(r => PaperSnapshotRows.Validate(r, id, header.Currency, header.Sequence, header.LedgerEntryCount).State is not null)
            .Take(PaperSnapshotRows.RetainedNormalSnapshots).ToList();

        if (kept.Count < PaperSnapshotRows.RetainedNormalSnapshots)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return [];
        }

        var oldestKept = kept[^1].SnapshotSequence;
        var pruned = rows.Where(r => r.SnapshotSequence < oldestKept).Select(r => r.SnapshotSequence).ToList();

        foreach (var sequence in pruned)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM paper_account_snapshots WHERE account_id = {id} AND snapshot_sequence = {sequence} AND kind <> 'Transition'", cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return pruned;
    }
}
