using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Risk;

/// <summary>One held exposure, keyed by SecurityId. The ticker is a display label and decides nothing.</summary>
public sealed record RiskPosition(SecurityId SecurityId, Money Exposure, string? Sector, string? DisplayTicker = null, decimal? HeldQuantity = null);

/// <summary>
/// An immutable, SecurityId-keyed view of the book a risk assessment reads. It is built by the
/// application layer from the event-sourced portfolio and the capital ledger; the assessment never
/// writes back to either.
/// </summary>
public sealed class RiskPortfolioSnapshot
{
    private RiskPortfolioSnapshot(
        Currency currency,
        Money equity,
        Money peakEquity,
        Money realisedLossToday,
        Money cycleCost,
        Money? grossNotionalToday,
        IReadOnlyDictionary<Capability, int> actionsToday,
        DateTime? lastRealisedLossAtUtc,
        IReadOnlyList<RiskPosition> positions)
    {
        Currency = currency;
        Equity = equity;
        PeakEquity = peakEquity;
        RealisedLossToday = realisedLossToday;
        CycleCost = cycleCost;
        GrossNotionalToday = grossNotionalToday;
        ActionsToday = actionsToday;
        LastRealisedLossAtUtc = lastRealisedLossAtUtc;
        Positions = positions;
    }

    public Currency Currency { get; }

    /// <summary>Portfolio NAV: the equity every ratio limit is measured against.</summary>
    public Money Equity { get; }

    public Money PeakEquity { get; }

    public Money RealisedLossToday { get; }

    public Money CycleCost { get; }

    /// <summary>Gross notional already traded in the current UTC day; null when not supplied.</summary>
    public Money? GrossNotionalToday { get; }

    public IReadOnlyDictionary<Capability, int> ActionsToday { get; }

    public DateTime? LastRealisedLossAtUtc { get; }

    /// <summary>Positions, sorted by SecurityId.</summary>
    public IReadOnlyList<RiskPosition> Positions { get; }

    /// <summary>The identity string a SecurityId takes at the limit-engine boundary. A Guid, never a ticker.</summary>
    public static string Key(SecurityId id) => id.Value.ToString("D", CultureInfo.InvariantCulture);

    public static RiskPortfolioSnapshot Create(
        Currency currency,
        Money equity,
        Money peakEquity,
        Money realisedLossToday,
        Money cycleCost,
        Money? grossNotionalToday,
        IReadOnlyDictionary<Capability, int>? actionsToday,
        DateTime? lastRealisedLossAtUtc,
        IEnumerable<RiskPosition> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);

        var list = positions.ToList();

        if (list.Select(p => p.SecurityId).Distinct().Count() != list.Count)
        {
            throw new DomainValidationException(
                nameof(positions),
                "A SecurityId appears twice. One security is one exposure; two rows would be added or overwritten silently.");
        }

        if (list.Any(p => p.Exposure.Currency != currency || p.Exposure.IsNegative))
        {
            throw new DomainValidationException(nameof(positions), $"Every exposure must be a non-negative amount in {currency}.");
        }

        var snapshot = new RiskPortfolioSnapshot(
            currency, equity, peakEquity, realisedLossToday, cycleCost, grossNotionalToday,
            new SortedDictionary<Capability, int>(actionsToday?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? []),
            lastRealisedLossAtUtc,
            [.. list.OrderBy(p => p.SecurityId.Value)]);

        // Validates every amount's currency and sign through the engine's own snapshot rules.
        _ = snapshot.ToExposureSnapshot();

        return snapshot;
    }

    /// <summary>The engine's view: the same book, keyed by SecurityId strings.</summary>
    public ExposureSnapshot ToExposureSnapshot() =>
        ExposureSnapshot.Create(
            Currency,
            Positions.Aggregate(Money.Zero(Currency), (sum, p) => sum.Add(p.Exposure)),
            PeakEquity,
            Equity,
            RealisedLossToday,
            CycleCost,
            ActionsToday,
            Positions.ToDictionary(p => Key(p.SecurityId), p => p.Exposure),
            LastRealisedLossAtUtc,
            GrossNotionalToday,
            Positions.Where(p => !string.IsNullOrWhiteSpace(p.Sector)).ToDictionary(p => Key(p.SecurityId), p => p.Sector!));

    /// <summary>The PortfolioSnapshotDigest. Tickers are excluded; positions are sorted.</summary>
    public string Digest() => SemanticDigest.Of("rk-1-portfolio-snapshot@1",
    [
        "currency=" + Currency,
        "equity=" + Amount(Equity),
        "peakEquity=" + Amount(PeakEquity),
        "realisedLossToday=" + Amount(RealisedLossToday),
        "cycleCost=" + Amount(CycleCost),
        "grossNotionalToday=" + (GrossNotionalToday is { } g ? Amount(g) : "unsupplied"),
        "lastRealisedLoss=" + (LastRealisedLossAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "none"),
        .. ActionsToday.Select(kv => "actions|" + kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)),
        .. Positions.Select(p => "position|" + Key(p.SecurityId) + "|" + Amount(p.Exposure) + "|" + (p.Sector ?? "unclassified") + "|held=" + (p.HeldQuantity?.ToString(CultureInfo.InvariantCulture) ?? "-")),
    ]);

    internal static string Amount(Money m) => m.Currency + ":" + m.Amount.ToString(CultureInfo.InvariantCulture);
}
