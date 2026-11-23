using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Portfolio;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>PAPER-HARDENING-1B: why a snapshot was written. A Transition snapshot is kept forever; the others are acceleration.</summary>
public enum PaperSnapshotKind
{
    Transition = 1,
    Threshold = 2,
    Rebuild = 3,
}

/// <summary>
/// PAPER-HARDENING-1B: builds and validates snapshot rows. A row is only ever trusted after every bound field agrees with its
/// canonical payload and its digests recompute; anything else is reported, and the loader falls back - nothing is repaired.
/// </summary>
public static class PaperSnapshotRows
{
    /// <summary>The deterministic threshold: a snapshot is written by the save that first reaches the last one + 500 sequences.</summary>
    public const long Threshold = 500;

    /// <summary>Retention: the newest 3 valid non-transition snapshots, plus the transition snapshot forever.</summary>
    public const int RetainedNormalSnapshots = 3;

    public static PaperAccountSnapshotRecord Create(PaperRunningState state, PaperSnapshotKind kind, DateTime createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(state);

        var payload = state.Encode();
        var commitment = state.Commitment;

        return new PaperAccountSnapshotRecord
        {
            AccountId = state.AccountId,
            SnapshotSequence = state.Sequence,
            SnapshotSchemaVersion = PaperDigestV2.SnapshotSchemaVersion,
            DigestVersion = PaperDigestV2.DigestVersion,
            AccountingPolicyVersion = state.AccountingPolicyVersion,
            HistoryChainVersion = PaperDigestV2.HistoryChainVersion,
            LedgerEntryCount = state.LedgerEntryCount,
            HistoryHead = state.HistoryHead,
            LedgerHead = state.LedgerHead,
            Commitment = commitment,
            StateDigest = PaperDigestV2.StateDigest(payload),
            SnapshotDigest = PaperDigestV2.SnapshotDigest(state.AccountId, state.Sequence, PaperDigestV2.SnapshotSchemaVersion, commitment, state.AccountingPolicyVersion, payload),
            BoundaryOccurredAtUtc = state.PositionOrderBoundary?.OccurredAtUtc,
            BoundarySequence = state.PositionOrderBoundary?.Sequence,
            Payload = payload,
            Kind = kind.ToString(),
            CreatedAtUtc = createdAtUtc,
        };
    }

    /// <summary>
    /// The runtime validation of one row (ADR §9): account, sequence, versions, payload, both heads, commitment, state digest,
    /// snapshot digest and the position-order boundary. Returns the running state, or the reason it is not usable.
    /// </summary>
    public static (PaperRunningState? State, string? Refusal) Validate(PaperAccountSnapshotRecord row, string accountId, string currency, long headerSequence, long headerLedgerCount)
    {
        ArgumentNullException.ThrowIfNull(row);

        try
        {
            if (!string.Equals(row.AccountId, accountId, StringComparison.Ordinal))
            {
                return (null, "wrong account");
            }

            if (row.SnapshotSchemaVersion != PaperDigestV2.SnapshotSchemaVersion || row.DigestVersion != PaperDigestV2.DigestVersion
                || row.HistoryChainVersion != PaperDigestV2.HistoryChainVersion || row.AccountingPolicyVersion != AccountingPrecisionPolicyV1.Version)
            {
                return (null, "unsupported version");
            }

            if (row.SnapshotSequence <= 0 || row.SnapshotSequence > headerSequence || row.LedgerEntryCount > headerLedgerCount)
            {
                return (null, "wrong sequence");
            }

            if (!Enum.TryParse<PaperSnapshotKind>(row.Kind, out var kind) || !Enum.IsDefined(kind) || kind.ToString() != row.Kind)
            {
                return (null, "unknown kind");
            }

            var state = PaperRunningState.Decode(row.Payload);

            if (state.AccountId != row.AccountId || state.Sequence != row.SnapshotSequence || state.LedgerEntryCount != row.LedgerEntryCount
                || state.Currency != currency || state.AccountingPolicyVersion != row.AccountingPolicyVersion)
            {
                return (null, "payload does not match its row");
            }

            if (state.HistoryHead != row.HistoryHead)
            {
                return (null, "wrong history head");
            }

            if (state.LedgerHead != row.LedgerHead)
            {
                return (null, "wrong ledger head");
            }

            if (state.Commitment != row.Commitment)
            {
                return (null, "wrong commitment");
            }

            if (PaperDigestV2.StateDigest(row.Payload) != row.StateDigest)
            {
                return (null, "wrong state digest");
            }

            if (PaperDigestV2.SnapshotDigest(row.AccountId, row.SnapshotSequence, row.SnapshotSchemaVersion, row.Commitment, row.AccountingPolicyVersion, row.Payload) != row.SnapshotDigest)
            {
                return (null, "wrong snapshot digest");
            }

            if (state.PositionOrderBoundary?.OccurredAtUtc != row.BoundaryOccurredAtUtc || state.PositionOrderBoundary?.Sequence != row.BoundarySequence)
            {
                return (null, "invalid position-order boundary");
            }

            return (state, null);
        }
        catch (DomainException e)
        {
            return (null, "malformed payload: " + e.Message);
        }
        catch (FormatException e)
        {
            return (null, "malformed payload: " + e.Message);
        }
    }
}
