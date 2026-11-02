using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Capital;

/// <summary>
/// The double-entry postings for one fill: shared by the opportunity executor and the paper account, so
/// the two paths can never book the same fill differently.
/// </summary>
/// <remarks>
/// A purchase moves cash into positions and pays a fee. A disposal moves it back, and records a realised
/// result only when the cost of what was sold is known - inventing a basis would put a fabricated profit
/// into the one ledger that must not contain one. Fees go to their own account, never into positions.
/// </remarks>
public static class FillPostings
{
    public static List<LedgerEntry> For(
        PositionChange change,
        string label,
        Money notional,
        Money fees,
        Money? relievedCost,
        DateTime occurredAtUtc,
        OpportunityId? opportunityId)
    {
        ArgumentNullException.ThrowIfNull(notional);
        ArgumentNullException.ThrowIfNull(fees);

        var entries = new List<LedgerEntry>();

        if (change == PositionChange.Acquired)
        {
            entries.Add(LedgerEntry.Post(LedgerAccount.Positions, LedgerAccount.Cash, notional, occurredAtUtc, $"Bought {label}", opportunityId));
        }
        else
        {
            entries.Add(LedgerEntry.Post(LedgerAccount.Cash, LedgerAccount.Positions, notional, occurredAtUtc, $"Sold {label}", opportunityId));

            if (relievedCost is { } basis)
            {
                if (notional.IsGreaterThan(basis))
                {
                    entries.Add(LedgerEntry.Post(LedgerAccount.Positions, LedgerAccount.RealisedGains, notional.Subtract(basis), occurredAtUtc, $"Realised gain on {label}", opportunityId));
                }
                else if (basis.IsGreaterThan(notional))
                {
                    entries.Add(LedgerEntry.Post(LedgerAccount.RealisedLosses, LedgerAccount.Positions, basis.Subtract(notional), occurredAtUtc, $"Realised loss on {label}", opportunityId));
                }
            }
        }

        if (fees.IsPositive)
        {
            entries.Add(LedgerEntry.Post(LedgerAccount.Fees, LedgerAccount.Cash, fees, occurredAtUtc, $"Fees on {label}", opportunityId));
        }

        return entries;
    }
}
