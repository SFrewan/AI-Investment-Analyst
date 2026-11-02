using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>How one subject compared between internal and external records.</summary>
public enum ReconciliationStatus
{
    Unknown = 0,
    Matched = 1,

    /// <summary>The external record has it; the internal record does not.</summary>
    MissingInternal = 2,

    /// <summary>The internal record has it; the external record does not.</summary>
    MissingExternal = 3,

    QuantityMismatch = 4,
    CashMismatch = 5,

    /// <summary>The internal order's venue outcome is unknown.</summary>
    Ambiguous = 6,
}

public sealed record ExternalOrderRecord(Guid OrderIntentId, decimal FilledQuantity);

public sealed record ExternalPositionRecord(SecurityId SecurityId, decimal Quantity);

/// <summary>What an external party reports. Synthetic only in this stage - there is no broker.</summary>
public sealed record ExternalStatement(IReadOnlyList<ExternalOrderRecord> Orders, IReadOnlyList<ExternalPositionRecord> Positions, Money Cash);

public sealed record ReconciliationItem(string Subject, ReconciliationStatus Status, string Detail);

/// <summary>Every comparison, sorted by subject. Anything not Matched requires reconciliation; nothing is auto-corrected.</summary>
public sealed record ReconciliationResult(IReadOnlyList<ReconciliationItem> Items)
{
    public bool Clean => Items.All(i => i.Status == ReconciliationStatus.Matched);
}
