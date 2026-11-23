using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution.History;

/// <summary>One ledger account's folded balance (an additive fold of <see cref="LedgerEntry.EffectOn"/>).</summary>
public sealed record PaperRunningBalance(string Name, LedgerAccountKind Kind, decimal Amount)
{
    public LedgerAccount Account => LedgerAccount.Create(Name, Kind);
}

/// <summary>One security's position, exactly as the Acquire/Dispose fold left it - closed positions included.</summary>
public sealed record PaperRunningPosition(Guid SecurityId, string Instrument, decimal Quantity, decimal CostBasis, decimal RealisedPnL, string Currency)
{
    public Position Restore() =>
        Position.Restore(new SecurityId(SecurityId), Instrument, Quantity, Money.Create(CostBasis, ValueObjects.Currency.Create(Currency)),
            Money.Create(RealisedPnL, ValueObjects.Currency.Create(Currency)));
}

/// <summary>An order that is not settled at the snapshot: what a resumed account must find again among the active rows.</summary>
public sealed record PaperActiveOrderState(Guid OrderIntentId, PaperOrderState State, decimal FilledQuantity, long LastTransitionSequence);

/// <summary>
/// The RK-1 day aggregates a resumed account cannot rescan: for the LATEST UTC day on which a realised loss or a fill was
/// recorded, that day's realised losses and gross fill notional. Any other day contributed nothing at or after it.
/// </summary>
public sealed record PaperRiskDay(DateTime Day, decimal RealisedLosses, decimal GrossFillNotional);

/// <summary>
/// PAPER-HARDENING-1B (ADR §3): the running account state - the minimum derived state that continues execution without the
/// historical prefix. Derived and reproducible from the authoritative history; never itself authoritative.
/// </summary>
/// <remarks>
/// Not in it: settled orders and their fills, the audit, reconciliation history, risk assessments (all stay authoritative
/// rows, looked up when needed), the global kill switch (external current state, read at decision time), credentials,
/// machine data and any wall-clock creation time.
/// </remarks>
public sealed record PaperRunningState(
    string AccountId,
    string Currency,
    AccountExecutionState ExecutionState,
    bool ReconciliationRequired,
    long Sequence,
    long LedgerEntryCount,
    IReadOnlyList<PaperRunningBalance> Balances,
    IReadOnlyList<PaperRunningPosition> Positions,
    PositionOrderBoundary? PositionOrderBoundary,
    IReadOnlyList<PaperActiveOrderState> ActiveOrders,
    long? ReconciliationWatermark,
    PaperRiskDay? RiskDay,
    DateTime? LastRealisedLossAtUtc,
    string HistoryHead,
    string LedgerHead,
    string AccountingPolicyVersion)
{
    /// <summary>The payload schema: <c>paper-running-state@1</c>, snapshot schema version 1.</summary>
    public const string PayloadSchema = "paper-running-state@1";

    /// <summary>The state of an account with no history: genesis heads, nothing folded.</summary>
    public static PaperRunningState Genesis(string accountId, Currency currency, AccountExecutionState state = AccountExecutionState.Normal) => new(
        accountId.Trim(), currency.Code, state, false, 0, 0, [], [], null, [], null, null, null,
        PaperDigestV2.Hex(PaperDigestV2.HistoryGenesis(accountId)), PaperDigestV2.Hex(PaperDigestV2.LedgerGenesis(accountId)), AccountingPrecisionPolicyV1.Version);

    /// <summary>The account commitment over the two heads and cursors (<c>paper-history-chain@2</c>).</summary>
    public string Commitment => PaperDigestV2.Commitment(HistoryHead, Sequence, LedgerHead, LedgerEntryCount);

    /// <summary><c>paper-account-state@2</c>.</summary>
    public string StateDigest() => PaperDigestV2.StateDigest(Encode());

    public Money Balance(LedgerAccount account) =>
        Money.Create(Balances.FirstOrDefault(b => b.Name == account.Name && b.Kind == account.Kind)?.Amount ?? 0m, ValueObjects.Currency.Create(Currency));

    /// <summary>
    /// The canonical payload. Fixed field order; every collection is in a defined order (balances by name then kind,
    /// positions and orders by their id's canonical text) so no dictionary or query order can reach the bytes.
    /// </summary>
    public byte[] Encode()
    {
        Validate();

        var w = new PaperCanonicalWriter().Text(PayloadSchema).Whole(PaperDigestV2.SnapshotSchemaVersion).Text(AccountId).Text(Currency).Enum(ExecutionState)
            .Bool(ReconciliationRequired).Whole(Sequence).Whole(LedgerEntryCount).Text(AccountingPolicyVersion).Text(HistoryHead).Text(LedgerHead);

        w.Whole(Balances.Count);

        foreach (var b in Balances)
        {
            w.Text(b.Name).Enum(b.Kind).Number(b.Amount);
        }

        w.Whole(Positions.Count);

        foreach (var p in Positions)
        {
            w.Identifier(p.SecurityId).Text(p.Instrument).Number(p.Quantity).Number(p.CostBasis).Number(p.RealisedPnL).Text(p.Currency);
        }

        if (PositionOrderBoundary is { } boundary)
        {
            w.Bool(true).Time(boundary.OccurredAtUtc).OptionalWhole(boundary.Sequence).Text(boundary.VenueReference);
        }
        else
        {
            w.Bool(false);
        }

        w.Whole(ActiveOrders.Count);

        foreach (var o in ActiveOrders)
        {
            w.Identifier(o.OrderIntentId).Enum(o.State).Number(o.FilledQuantity).Whole(o.LastTransitionSequence);
        }

        w.OptionalWhole(ReconciliationWatermark);

        if (RiskDay is { } day)
        {
            w.Bool(true).Time(day.Day).Number(day.RealisedLosses).Number(day.GrossFillNotional);
        }
        else
        {
            w.Bool(false);
        }

        w.OptionalTime(LastRealisedLossAtUtc);

        return w.ToArray();
    }

    /// <summary>Reads a payload, refusing anything not exactly in canonical form (re-encoding must give the same bytes).</summary>
    public static PaperRunningState Decode(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var r = new PaperCanonicalReader(payload);

        if (r.Text() != PayloadSchema || r.Whole() != PaperDigestV2.SnapshotSchemaVersion)
        {
            throw new DomainRuleViolationException("PaperSnapshot.UnsupportedVersion", "The snapshot payload is not paper-running-state@1.");
        }

        var accountId = r.Text();
        var currency = r.Text();
        var state = r.Enum<AccountExecutionState>();
        var reconciliationRequired = r.Bool();
        var sequence = r.Whole();
        var ledgerCount = r.Whole();
        var policy = r.Text();
        var historyHead = r.Text();
        var ledgerHead = r.Text();

        var balances = new List<PaperRunningBalance>();

        for (long i = 0, n = Count(r); i < n; i++)
        {
            balances.Add(new PaperRunningBalance(r.Text(), r.Enum<LedgerAccountKind>(), r.Number()));
        }

        var positions = new List<PaperRunningPosition>();

        for (long i = 0, n = Count(r); i < n; i++)
        {
            positions.Add(new PaperRunningPosition(r.Identifier(), r.Text(), r.Number(), r.Number(), r.Number(), r.Text()));
        }

        PositionOrderBoundary? boundary = r.Bool() ? new PositionOrderBoundary(r.Time(), r.OptionalWhole(), r.Text()) : null;

        var active = new List<PaperActiveOrderState>();

        for (long i = 0, n = Count(r); i < n; i++)
        {
            active.Add(new PaperActiveOrderState(r.Identifier(), r.Enum<PaperOrderState>(), r.Number(), r.Whole()));
        }

        var watermark = r.OptionalWhole();
        PaperRiskDay? riskDay = r.Bool() ? new PaperRiskDay(r.Time(), r.Number(), r.Number()) : null;
        var lastLoss = r.OptionalTime();
        r.End();

        var decoded = new PaperRunningState(accountId, currency, state, reconciliationRequired, sequence, ledgerCount, balances, positions, boundary, active,
            watermark, riskDay, lastLoss, historyHead, ledgerHead, policy);

        if (!decoded.Encode().AsSpan().SequenceEqual(payload))
        {
            throw new DomainRuleViolationException("PaperCanonical.Malformed", "The snapshot payload does not re-encode to itself; it is not canonical.");
        }

        return decoded;
    }

    /// <summary>Every invariant the fold guarantees; a payload that breaks one is refused, never repaired.</summary>
    public void Validate()
    {
        static DomainRuleViolationException Invalid(string detail) => new("PaperSnapshot.Invalid", "The running state is invalid: " + detail + ".");

        if (string.IsNullOrWhiteSpace(AccountId) || AccountId != AccountId.Trim())
        {
            throw Invalid("no canonical account id");
        }

        if (Sequence < 0 || LedgerEntryCount < 0)
        {
            throw Invalid("a negative cursor");
        }

        if (!string.Equals(AccountingPolicyVersion, AccountingPrecisionPolicyV1.Version, StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException("PaperSnapshot.UnsupportedVersion", $"The running state was folded under {AccountingPolicyVersion}; this build continues only {AccountingPrecisionPolicyV1.Version}.");
        }

        _ = PaperDigestV2.FromHex(HistoryHead);
        _ = PaperDigestV2.FromHex(LedgerHead);
        _ = ValueObjects.Currency.Create(Currency);

        if (!Ordered(Balances.Select(b => b.Name + "\u0000" + b.Kind)))
        {
            throw Invalid("balances are not in canonical order or repeat");
        }

        if (!Ordered(Positions.Select(p => p.SecurityId.ToString("D"))) || !Ordered(ActiveOrders.Select(o => o.OrderIntentId.ToString("D"))))
        {
            throw Invalid("positions or active orders are not in canonical order or repeat");
        }

        foreach (var p in Positions)
        {
            if (p.Currency != Currency)
            {
                throw Invalid("a position in another currency");
            }

            _ = p.Restore();
        }

        foreach (var o in ActiveOrders)
        {
            if (o.State is PaperOrderState.Filled or PaperOrderState.Cancelled or PaperOrderState.Rejected or PaperOrderState.Expired or PaperOrderState.Resolved
                || o.FilledQuantity < 0m || o.LastTransitionSequence <= 0 || o.LastTransitionSequence > Sequence)
            {
                throw Invalid($"active order {o.OrderIntentId:D} is settled or out of range");
            }
        }

        if (ReconciliationWatermark is { } w && (w <= 0 || w > Sequence))
        {
            throw Invalid("the reconciliation watermark is out of range");
        }

        if (PositionOrderBoundary is { } b && (b.Sequence is not { } s || s <= 0 || s > Sequence))
        {
            throw Invalid("the position-order boundary is out of range");
        }

        if (RiskDay is { } d && (d.Day != d.Day.Date || d.RealisedLosses < 0m || d.GrossFillNotional < 0m))
        {
            throw Invalid("the risk day is malformed");
        }
    }

    private static long Count(PaperCanonicalReader r)
    {
        var n = r.Whole();

        return n is >= 0 and <= 1_000_000 ? n : throw new DomainRuleViolationException("PaperCanonical.Malformed", "A collection count is out of range.");
    }

    private static bool Ordered(IEnumerable<string> keys)
    {
        string? previous = null;

        foreach (var key in keys)
        {
            if (previous is not null && string.CompareOrdinal(previous, key) >= 0)
            {
                return false;
            }

            previous = key;
        }

        return true;
    }
}
