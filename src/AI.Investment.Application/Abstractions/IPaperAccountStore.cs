using AI.Investment.Application.Observability;
using AI.Investment.Domain.Execution;

namespace AI.Investment.Application.Abstractions;

/// <summary>The outcome of persisting a paper account.</summary>
public enum PaperSaveOutcome
{
    /// <summary>Every new record was committed in one transaction.</summary>
    Saved = 0,

    /// <summary>The store already holds exactly this account; nothing was written.</summary>
    NothingToSave = 1,

    /// <summary>Another writer committed first, or the account is behind the stored one. Nothing was written.</summary>
    ConcurrentWriteRejected = 2,

    /// <summary>The idempotency key is already bound to a different order. Nothing was written.</summary>
    IdempotencyConflict = 3,

    /// <summary>The account holds a position event without a SecurityId. Identity is never inferred. Nothing was written.</summary>
    LegacyPositionIdentity = 4,

    /// <summary>A value would lose precision or time resolution in storage, so the reload could not reproduce it. Nothing was written.</summary>
    PrecisionExceeded = 5,

    /// <summary>
    /// PAPER-HARDENING-1B: the account is on the @1 digests and is read-only under the 1B runtime until the operator transition
    /// moves it to the @2 chain (PaperAccountRequiresDigestTransition). Nothing was written.
    /// </summary>
    RequiresDigestTransition = 6,
}

public sealed record PaperSaveResult(PaperSaveOutcome Outcome, string Detail)
{
    public bool Committed => Outcome == PaperSaveOutcome.Saved;
}

/// <summary>
/// PAPER-PERSISTENCE-1: governed persistence of a paper account.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Saving is a domain write.</strong> It happens only inside an open write-authorisation window, as every effect
/// does; outside one the database context refuses it. Saving never enables paper execution, and a stored account carries no
/// eligibility.
/// </para>
/// <para>
/// <strong>Append-only and atomic.</strong> A save appends the account's new records - ledger entries, position events,
/// orders, transitions, fills, audit, reconciliations - and advances the header, all in one transaction. A failure part
/// way commits nothing.
/// </para>
/// <para>
/// <strong>Loading reproduces or refuses.</strong> <see cref="LoadAsync"/> rebuilds the account through
/// <see cref="PaperAccount.Rehydrate"/>, which refuses a record that does not reproduce its stored digests.
/// </para>
/// </remarks>
public interface IPaperAccountStore
{
    Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// PAPER-HARDENING-1A: one atomic unit of work - the account's new records and the RK-1 assessment the same operation
    /// produced (null: none) commit together in one transaction, or nothing commits. There is no window in which the account
    /// audit names an assessment the risk read model does not hold, and none in which an assessment exists for an outcome
    /// that was never recorded.
    /// </summary>
    Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? risk, CancellationToken cancellationToken = default);

    /// <summary>The persisted account, or null when none has that id.</summary>
    Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default);
}

/// <summary>
/// PAPER-HARDENING-1B: an @2 account that cannot be loaded safely - refused, never repaired in passing. Writes are refused
/// until the operator acts (rebuild, or investigation of an inconsistent tail).
/// </summary>
public sealed class PaperAccountUnavailableException(string accountId, string status, string detail)
    : InvalidOperationException($"{status}: paper account {accountId} cannot be loaded: {detail}")
{
    public const string SnapshotUnavailable = "PaperSnapshotUnavailable";
    public const string TailInconsistent = "PaperAccountTailInconsistent";
    public const string ActiveTailTooLarge = "PaperActiveTailTooLarge";

    /// <summary>This build's paper schema (migrations 16, 17, 18 and 19) is not deployed to the database: nothing is queried or written.</summary>
    public const string SchemaNotDeployed = "SchemaNotDeployed";

    public string AccountId { get; } = accountId;

    /// <summary>PaperSnapshotUnavailable (rebuild required), PaperAccountTailInconsistent (fail closed) or PaperActiveTailTooLarge.</summary>
    public string Status { get; } = status;
}
