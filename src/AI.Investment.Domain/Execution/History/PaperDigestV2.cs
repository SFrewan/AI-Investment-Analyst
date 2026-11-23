using System.Security.Cryptography;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Domain.Execution.History;

/// <summary>
/// PAPER-HARDENING-1B (ADR 0002 §5-§6): the @2 digest family. Every hash is SHA-256 over a canonical encoding whose FIRST
/// field is its own domain separator, so a value computed in one class can never be valid in another merely because the
/// remaining bytes coincide.
/// </summary>
public static class PaperDigestV2
{
    // ---- versions ---------------------------------------------------------------------------------------------
    public const string HistoryChainVersion = "paper-history-chain@2";
    public const string LedgerChainVersion = "paper-ledger-chain@2";
    public const string StateVersion = "paper-account-state@2";

    /// <summary>The @2 audit digest IS the history chain: every audit entry is a link of it (ADR §6).</summary>
    public const string AuditVersion = "paper-account-audit@2";
    public const string SnapshotVersion = "paper-snapshot@1";
    public const string TransitionVersion = "paper-transition@1";

    /// <summary>The snapshot payload schema written by this build.</summary>
    public const int SnapshotSchemaVersion = 1;

    /// <summary>The digest version a header carries once it is on the @2 chain.</summary>
    public const int DigestVersion = 2;

    // ---- domain separators (ADR §6; declarations/deployment/paper-hardening-1b-design.json) ---------------------
    public const string HistoryGenesisDomain = "AIINV:PAPER:HISTORY:V2:GENESIS";
    public const string HistoryLinkDomain = "AIINV:PAPER:HISTORY:V2:LINK";
    public const string LedgerGenesisDomain = "AIINV:PAPER:LEDGER:V2:GENESIS";
    public const string LedgerLinkDomain = "AIINV:PAPER:LEDGER:V2:LINK";
    public const string AccountDomain = "AIINV:PAPER:ACCOUNT:V2";
    public const string StateDomain = "AIINV:PAPER:STATE:V2";
    public const string SnapshotDomain = "AIINV:PAPER:SNAPSHOT:V1";
    public const string TransitionDomain = "AIINV:PAPER:TRANSITION:V1";

    /// <summary>The record-hash domain: SHA-256(RECORD | bytes). Record bytes already carry their own schema tag.</summary>
    public const string RecordDomain = "AIINV:PAPER:RECORD:V2";

    public static IReadOnlyList<string> Domains { get; } =
    [
        HistoryGenesisDomain, HistoryLinkDomain, LedgerGenesisDomain, LedgerLinkDomain, AccountDomain, StateDomain, SnapshotDomain, TransitionDomain, RecordDomain,
    ];

    public static byte[] HistoryGenesis(string accountId) => Sha(new PaperCanonicalWriter().Text(HistoryGenesisDomain).Text(Id(accountId)));

    public static byte[] LedgerGenesis(string accountId) => Sha(new PaperCanonicalWriter().Text(LedgerGenesisDomain).Text(Id(accountId)));

    /// <summary>H(n) = SHA-256(LINK | H(n-1) | n | SHA-256(RECORD | record_n)). Needs the previous head alone.</summary>
    public static byte[] HistoryLink(byte[] previous, long sequence, byte[] record) =>
        Sha(new PaperCanonicalWriter().Text(HistoryLinkDomain).Bytes(Head(previous)).Whole(sequence).Bytes(RecordHash(record)));

    /// <summary>L(k+1) = SHA-256(LINK | L(k) | k | SHA-256(RECORD | ledger_k)), k the 0-based paper ordinal.</summary>
    public static byte[] LedgerLink(byte[] previous, long ordinal, byte[] record) =>
        Sha(new PaperCanonicalWriter().Text(LedgerLinkDomain).Bytes(Head(previous)).Whole(ordinal).Bytes(RecordHash(record)));

    public static byte[] RecordHash(byte[] record) => Sha(new PaperCanonicalWriter().Text(RecordDomain).Bytes(record ?? throw new ArgumentNullException(nameof(record))));

    /// <summary>The account commitment: <c>paper-history-chain@2</c> over both heads and both cursors.</summary>
    public static string Commitment(string historyHead, long sequence, string ledgerHead, long ledgerEntryCount) =>
        Hex(Sha(new PaperCanonicalWriter().Text(AccountDomain).Text(HexHead(historyHead)).Whole(sequence).Text(HexHead(ledgerHead)).Whole(ledgerEntryCount)));

    /// <summary><c>paper-account-state@2</c>: SHA-256(STATE | canonical running-state payload).</summary>
    public static string StateDigest(byte[] payload) => Hex(Sha(new PaperCanonicalWriter().Text(StateDomain).Bytes(payload ?? throw new ArgumentNullException(nameof(payload)))));

    /// <summary>The snapshot digest binds account, sequence, schema version, commitment, policy and the payload (ADR §6).</summary>
    public static string SnapshotDigest(string accountId, long snapshotSequence, int schemaVersion, string commitment, string accountingPolicyVersion, byte[] payload) =>
        Hex(Sha(new PaperCanonicalWriter().Text(SnapshotDomain).Text(Id(accountId)).Whole(snapshotSequence).Whole(schemaVersion).Text(HexHead(commitment))
            .Text(accountingPolicyVersion).Bytes(Sha(payload ?? throw new ArgumentNullException(nameof(payload))))));

    /// <summary>transition_id = SHA-256(TRANSITION | account | sequence | V1 state | V1 audit | V2 commitment) (ADR §8).</summary>
    public static string TransitionId(string accountId, long transitionSequence, string v1StateDigest, string v1AuditDigest, string v2Commitment) =>
        Hex(Sha(new PaperCanonicalWriter().Text(TransitionDomain).Text(Id(accountId)).Whole(transitionSequence).Text(HexHead(v1StateDigest))
            .Text(HexHead(v1AuditDigest)).Text(HexHead(v2Commitment))));

    public static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    public static byte[] FromHex(string value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? Convert.FromHexString(value)
            : throw new DomainRuleViolationException("PaperDigestV2.MalformedHead", "A chain head is 64 lowercase hex digits.");

    internal static byte[] Sha(PaperCanonicalWriter writer) => SHA256.HashData(writer.ToArray());

    private static byte[] Sha(byte[] value) => SHA256.HashData(value);

    private static byte[] Head(byte[] head) =>
        head is { Length: 32 } ? head : throw new DomainRuleViolationException("PaperDigestV2.MalformedHead", "A chain head is 32 bytes.");

    private static string HexHead(string head) => Hex(FromHex(head));

    private static string Id(string accountId) =>
        string.IsNullOrWhiteSpace(accountId) ? throw new DomainValidationException(nameof(accountId), "A paper account needs an id.") : accountId.Trim();
}

/// <summary>The resumable history chain (<c>paper-history-chain@2</c>): exactly one record per sequence 1..N, no gap, no repeat.</summary>
public sealed class PaperHistoryChain
{
    public PaperHistoryChain(string accountId)
        : this(PaperDigestV2.HistoryGenesis(accountId), 0L)
    {
    }

    /// <summary>Resumes from a stored head: the prefix is never needed.</summary>
    public PaperHistoryChain(byte[] head, long sequence)
    {
        if (sequence < 0)
        {
            throw new DomainValidationException(nameof(sequence), "A chain sequence is never negative.");
        }

        Head = (byte[])(head ?? throw new ArgumentNullException(nameof(head))).Clone();
        Sequence = sequence;
    }

    public byte[] Head { get; private set; }

    public string HeadHex => PaperDigestV2.Hex(Head);

    public long Sequence { get; private set; }

    public void Append(long sequence, byte[] record)
    {
        if (sequence != Sequence + 1)
        {
            throw new DomainRuleViolationException("PaperAccount.TailInconsistent",
                $"PaperAccountTailInconsistent: the history chain expected sequence {Sequence + 1} and was given {sequence}; a gap or a repeat is never chained.");
        }

        Head = PaperDigestV2.HistoryLink(Head, sequence, record);
        Sequence = sequence;
    }
}

/// <summary>The resumable ledger chain (<c>paper-ledger-chain@2</c>) over the paper ordinal 0..L-1, contiguous.</summary>
public sealed class PaperLedgerChain
{
    public PaperLedgerChain(string accountId)
        : this(PaperDigestV2.LedgerGenesis(accountId), 0L)
    {
    }

    public PaperLedgerChain(byte[] head, long count)
    {
        if (count < 0)
        {
            throw new DomainValidationException(nameof(count), "A ledger count is never negative.");
        }

        Head = (byte[])(head ?? throw new ArgumentNullException(nameof(head))).Clone();
        Count = count;
    }

    public byte[] Head { get; private set; }

    public string HeadHex => PaperDigestV2.Hex(Head);

    /// <summary>The number of entries chained; the next ordinal expected.</summary>
    public long Count { get; private set; }

    public void Append(long ordinal, byte[] record)
    {
        if (ordinal != Count)
        {
            throw new DomainRuleViolationException("PaperAccount.TailInconsistent",
                $"PaperAccountTailInconsistent: the ledger chain expected ordinal {Count} and was given {ordinal}; a gap or a repeat is never chained.");
        }

        Head = PaperDigestV2.LedgerLink(Head, ordinal, record);
        Count = ordinal + 1;
    }
}

/// <summary>
/// The canonical record of each history owner (ADR §5). Exactly one owner per sequence - an audit entry, an order transition
/// or a position event - and the unsequenced rows are embedded in the audit entry that names them: an order intent in its
/// IntentAdmitted entry, a fill in its FillApplied entry, a reconciliation record in its Reconciled entry. The embedding is
/// strict: an entry whose attachment is missing is an inconsistent history, never encoded without it.
/// </summary>
public static class PaperHistoryEncoding
{
    public const byte OwnerAudit = 1;
    public const byte OwnerTransition = 2;
    public const byte OwnerPosition = 3;

    public static byte[] Audit(string accountId, PaperAuditEntry entry, PaperOrderSnapshot? intent, PaperFill? fill, PaperReconciliationRecord? reconciliation)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var w = new PaperCanonicalWriter().Whole(OwnerAudit).Text("audit@1").Text(accountId).Whole(entry.Sequence).Time(entry.AtUtc).Enum(entry.Kind).Text(entry.Subject).Text(entry.Detail);

        switch (entry.Kind)
        {
            case PaperAuditKind.IntentAdmitted:
                var o = intent ?? throw Missing(entry, "its order intent");

                if (!string.Equals(o.OrderIntentId.ToString("D"), entry.Subject, StringComparison.Ordinal))
                {
                    throw Missing(entry, "the intent it names");
                }

                w.Text("intent@1").Identifier(o.OrderIntentId).Identifier(o.ProposalId).Identifier(o.SecurityId.Value).Text(o.DisplayInstrument).Enum(o.Side).Number(o.Quantity)
                    .Enum(o.OrderType).OptionalMoney(o.LimitPrice).Enum(o.TimeInForce).Time(o.CreatedAtUtc).Identifier(o.RiskAssessmentId).Identifier(o.PolicyDecisionId)
                    .Text(o.IdempotencyKey).Enum(o.ExecutionMode).Identifier(o.OpportunityId.Value).Money(o.ReservationPrice);

                // PAPER-REAL-READINESS-1: appended only when the intent names a strategy, so every earlier record hashes
                // exactly as before and the anchored @2 heads stay valid.
                if (o.StrategyId is { } strategy)
                {
                    w.Text("strategy@1").Identifier(strategy.Value);
                }

                break;

            case PaperAuditKind.FillApplied:
                var f = fill ?? throw Missing(entry, "its fill");

                if (!string.Equals(f.FillId, entry.Subject, StringComparison.Ordinal))
                {
                    throw Missing(entry, "the fill it names");
                }

                w.Text("fill@1").Text(f.FillId).Identifier(f.OrderIntentId).Identifier(f.SecurityId.Value).Enum(f.Side).Number(f.Quantity).Money(f.Price).Money(f.Fees)
                    .Money(f.ReferencePrice).Time(f.FilledAtUtc).Whole(f.FillNumber).Text(f.FillPolicyVersion).Text(f.SlippageModel).Text(f.FeeModel).Text(f.MarketSnapshotDigest);
                break;

            case PaperAuditKind.Reconciled:
                var r = reconciliation ?? throw Missing(entry, "its reconciliation record");

                if (r.Sequence != entry.Sequence)
                {
                    throw Missing(entry, "the reconciliation at its sequence");
                }

                w.Text("reconciliation@" + r.PersistenceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)).Whole(r.PersistenceVersion).Time(r.AtUtc)
                    .OptionalWhole(r.PreviousSuccessfulWatermark).OptionalText(r.StatementDigest).OptionalText(r.InternalStateDigest)
                    .Whole(r.RelevantOrderCount).Whole(r.MatchedCount).Whole(r.MismatchCount).Enum(r.Kind).Whole(r.Result.Items.Count);

                // Items in their recorded ordinal order - the order they were compared and stored in.
                foreach (var i in r.Result.Items)
                {
                    w.Text(i.Subject).Enum(i.Status).Text(i.Detail);
                }

                break;

            default:
                if (intent is not null || fill is not null || reconciliation is not null)
                {
                    throw new DomainRuleViolationException("PaperAccount.TailInconsistent", $"PaperAccountTailInconsistent: a {entry.Kind} entry carries no attachment.");
                }

                break;
        }

        return w.ToArray();
    }

    public static byte[] Transition(string accountId, Guid orderIntentId, PaperOrderTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);

        return new PaperCanonicalWriter().Whole(OwnerTransition).Text("transition@1").Text(accountId).Whole(transition.Sequence).Identifier(orderIntentId)
            .Enum(transition.From).Enum(transition.To).Time(transition.AtUtc).Text(transition.Reason).ToArray();
    }

    public static byte[] Position(string accountId, PositionEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (e.SecurityId is null || e.Sequence is null)
        {
            throw new DomainRuleViolationException("PaperAccount.LegacyPositionIdentity", "A chained position event carries a SecurityId and a sequence.");
        }

        return new PaperCanonicalWriter().Whole(OwnerPosition).Text("position@1").Text(accountId).Whole(e.Sequence.Value).Identifier(e.SecurityId.Value.Value)
            .Text(e.Instrument).Enum(e.Change).Number(e.Quantity).Money(e.Price).Money(e.Fees).Text(e.VenueReference).Identifier(e.OpportunityId.Value).Time(e.OccurredAtUtc).ToArray();
    }

    public static byte[] Ledger(string accountId, long ordinal, LedgerEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);

        return new PaperCanonicalWriter().Text("ledger@1").Text(accountId).Whole(ordinal).Text(e.Debit.Name).Enum(e.Debit.Kind).Text(e.Credit.Name).Enum(e.Credit.Kind)
            .Money(e.Amount).Time(e.OccurredAtUtc).Text(e.Description).OptionalIdentifier(e.OpportunityId?.Value).OptionalIdentifier(e.ExecutionId).ToArray();
    }

    private static DomainRuleViolationException Missing(PaperAuditEntry entry, string what) =>
        new("PaperAccount.TailInconsistent", $"PaperAccountTailInconsistent: the {entry.Kind} entry at sequence {entry.Sequence} is missing {what}; it is never chained without it.");
}
