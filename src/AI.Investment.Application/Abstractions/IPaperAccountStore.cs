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

    /// <summary>The persisted account, or null when none has that id.</summary>
    Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default);
}
