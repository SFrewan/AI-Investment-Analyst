namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// The shadow columns that scope rows of the existing ledger and position tables to a paper account. Shadow, so the
/// domain's <c>LedgerEntry</c> and <c>PositionEvent</c> stay unaware of where they are stored.
/// </summary>
public static class PaperShadow
{
    /// <summary><c>paper_account_id</c>: NULL for the platform's own book; the paper account otherwise.</summary>
    public const string AccountId = "PaperAccountId";

    /// <summary><c>ledger_entries.paper_ordinal</c>: the entry's position in the paper account's ledger.</summary>
    public const string Ordinal = "PaperOrdinal";
}
