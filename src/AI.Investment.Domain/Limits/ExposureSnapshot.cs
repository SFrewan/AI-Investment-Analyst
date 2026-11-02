using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Limits;

/// <summary>
/// What the platform currently has at stake, as the limit engine needs to see it.
/// </summary>
/// <remarks>
/// <para>
/// A value object assembled by the application layer from the capital ledger and the audit trail,
/// rather than something the engine queries for itself. The engine is then a pure function of
/// (proposal, snapshot, limits), which is what makes it exhaustively testable - and testable is the
/// bar these particular checks are held to, because they are the ones standing between a defect and
/// a loss.
/// </para>
/// <para>
/// Every amount is in one currency. A snapshot mixing currencies would make "total exposure" a
/// number that is not a quantity of anything.
/// </para>
/// </remarks>
public sealed record ExposureSnapshot
{
    private readonly Dictionary<Capability, int> _actionsToday;
    private readonly Dictionary<string, Money> _exposureByInstrument;
    private readonly Dictionary<string, string> _sectorByInstrument;

    private ExposureSnapshot(
        Currency currency,
        Money totalExposure,
        Money peakEquity,
        Money currentEquity,
        Money realisedLossToday,
        Money cycleCost,
        Dictionary<Capability, int> actionsToday,
        Dictionary<string, Money> exposureByInstrument,
        DateTime? lastRealisedLossAtUtc,
        Money? grossNotionalToday = null,
        Dictionary<string, string>? sectorByInstrument = null)
    {
        GrossNotionalToday = grossNotionalToday;
        _sectorByInstrument = sectorByInstrument ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Currency = currency;
        TotalExposure = totalExposure;
        PeakEquity = peakEquity;
        CurrentEquity = currentEquity;
        RealisedLossToday = realisedLossToday;
        CycleCost = cycleCost;
        _actionsToday = actionsToday;
        _exposureByInstrument = exposureByInstrument;
        LastRealisedLossAtUtc = lastRealisedLossAtUtc;
    }

    public Currency Currency { get; }

    public Money TotalExposure { get; }

    public Money PeakEquity { get; }

    public Money CurrentEquity { get; }

    /// <summary>Losses realised since midnight UTC, as a positive amount.</summary>
    public Money RealisedLossToday { get; }

    /// <summary>What the current operating cycle has spent on providers and models.</summary>
    public Money CycleCost { get; }

    public DateTime? LastRealisedLossAtUtc { get; }

    /// <summary>The fall from peak equity, never negative.</summary>
    public Money Drawdown =>
        PeakEquity.IsGreaterThan(CurrentEquity)
            ? PeakEquity.Subtract(CurrentEquity)
            : Money.Zero(Currency);

    public int ActionsToday(Capability capability) =>
        _actionsToday.TryGetValue(capability, out var count) ? count : 0;

    public Money ExposureTo(string? instrument) =>
        instrument is not null && _exposureByInstrument.TryGetValue(instrument, out var exposure)
            ? exposure
            : Money.Zero(Currency);

    /// <summary>
    /// Gross notional already traded today - buys and sells both counted, never netted. Null when the
    /// day's activity was not supplied, which a daily-notional limit reads as "cannot be measured".
    /// </summary>
    public Money? GrossNotionalToday { get; }

    /// <summary>The exposure held in instruments whose stated sector is <paramref name="sector"/>, compared ordinally.</summary>
    public Money ExposureToSector(string sector) =>
        _exposureByInstrument
            .Where(entry => _sectorByInstrument.TryGetValue(entry.Key, out var s) && string.Equals(s, sector, StringComparison.Ordinal))
            .Aggregate(Money.Zero(Currency), (sum, entry) => sum.Add(entry.Value));

    /// <summary>
    /// True when every held instrument states a sector. A sector total is only measurable over a book
    /// whose every position is classified; an unclassified position could belong to any sector.
    /// </summary>
    public bool EverySectorKnown => _exposureByInstrument.Keys.All(_sectorByInstrument.ContainsKey);

    /// <summary>
    /// The same snapshot, with what the operating cycle in hand has already spent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why this is a separate step rather than a field the provider fills.</strong> Every
    /// other figure here is a property of the book and can be read from the ledger. This one is a
    /// property of <em>the cycle currently being evaluated</em>, and the exposure provider is a
    /// repository-scoped service that has never been told which cycle that is. It therefore
    /// supplied a hard zero, and <c>MaxCostPerCycle</c> compared each proposal against the ceiling
    /// on its own and never accumulated - a limit that read as configured and enforced in
    /// <c>appsettings</c>, and was neither.
    /// </para>
    /// <para>
    /// The runner knows the cycle, so the runner supplies the number. Nothing else does, which is
    /// why this is deliberately not a defaulted argument on the provider: a caller that has no
    /// cycle should not be able to pass zero and have it look like an answer.
    /// </para>
    /// <para>
    /// Throws on a currency mismatch rather than converting, exactly as <see cref="Create"/> and
    /// <see cref="Money"/> itself do. If an installation configures the operations budget in one
    /// currency and its limits in another, the two figures are not comparable, and failing the
    /// gate loudly is the only honest outcome - there is no exchange rate anywhere in this system.
    /// </para>
    /// </remarks>
    public ExposureSnapshot WithCycleCost(Money cycleCost)
    {
        ArgumentNullException.ThrowIfNull(cycleCost);

        if (cycleCost.IsNegative)
        {
            throw new DomainValidationException(
                nameof(cycleCost),
                "A cycle's spend is recorded as a positive amount. A negative one would buy back " +
                "budget that was already spent.");
        }

        EnsureCurrency(Currency, cycleCost, nameof(cycleCost));

        return new ExposureSnapshot(
            Currency,
            TotalExposure,
            PeakEquity,
            CurrentEquity,
            RealisedLossToday,
            cycleCost,
            _actionsToday,
            _exposureByInstrument,
            LastRealisedLossAtUtc,
            GrossNotionalToday,
            _sectorByInstrument);
    }

    /// <summary>Nothing at stake, nothing spent, nothing lost. The starting state.</summary>
    public static ExposureSnapshot Flat(Currency currency, Money equity)
    {
        ArgumentNullException.ThrowIfNull(equity);

        return Create(currency, Money.Zero(currency), equity, equity, Money.Zero(currency), Money.Zero(currency));
    }

    public static ExposureSnapshot Create(
        Currency currency,
        Money totalExposure,
        Money peakEquity,
        Money currentEquity,
        Money realisedLossToday,
        Money cycleCost,
        IReadOnlyDictionary<Capability, int>? actionsToday = null,
        IReadOnlyDictionary<string, Money>? exposureByInstrument = null,
        DateTime? lastRealisedLossAtUtc = null,
        Money? grossNotionalToday = null,
        IReadOnlyDictionary<string, string>? sectorByInstrument = null)
    {
        ArgumentNullException.ThrowIfNull(totalExposure);
        ArgumentNullException.ThrowIfNull(peakEquity);
        ArgumentNullException.ThrowIfNull(currentEquity);
        ArgumentNullException.ThrowIfNull(realisedLossToday);
        ArgumentNullException.ThrowIfNull(cycleCost);

        EnsureCurrency(currency, totalExposure, nameof(totalExposure));
        EnsureCurrency(currency, peakEquity, nameof(peakEquity));
        EnsureCurrency(currency, currentEquity, nameof(currentEquity));
        EnsureCurrency(currency, realisedLossToday, nameof(realisedLossToday));
        EnsureCurrency(currency, cycleCost, nameof(cycleCost));

        if (realisedLossToday.IsNegative)
        {
            throw new DomainValidationException(
                nameof(realisedLossToday),
                "A realised loss is recorded as a positive amount. A negative one would compare the " +
                "wrong way against a ceiling and never bind.");
        }

        if (lastRealisedLossAtUtc is { } lastLoss)
        {
            DateRange.EnsureUtc(lastLoss, nameof(lastRealisedLossAtUtc));
        }

        if (grossNotionalToday is not null)
        {
            EnsureCurrency(currency, grossNotionalToday, nameof(grossNotionalToday));

            if (grossNotionalToday.IsNegative)
            {
                throw new DomainValidationException(
                    nameof(grossNotionalToday),
                    "Gross notional is a sum of magnitudes and cannot be negative.");
            }
        }

        var byInstrument = new Dictionary<string, Money>(StringComparer.OrdinalIgnoreCase);

        if (exposureByInstrument is not null)
        {
            foreach (var (instrument, exposure) in exposureByInstrument)
            {
                EnsureCurrency(currency, exposure, nameof(exposureByInstrument));
                byInstrument[instrument] = exposure;
            }
        }

        return new ExposureSnapshot(
            currency,
            totalExposure,
            peakEquity,
            currentEquity,
            realisedLossToday,
            cycleCost,
            actionsToday is null
                ? []
                : new Dictionary<Capability, int>(actionsToday),
            byInstrument,
            lastRealisedLossAtUtc,
            grossNotionalToday,
            Sectors(sectorByInstrument));
    }

    private static Dictionary<string, string> Sectors(IReadOnlyDictionary<string, string>? sectorByInstrument)
    {
        var sectors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (instrument, sector) in sectorByInstrument ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(sector))
            {
                throw new DomainValidationException(
                    nameof(sectorByInstrument),
                    $"'{instrument}' is given an empty sector. An unclassified position is left out of the map, not given a blank name.");
            }

            sectors[instrument] = sector.Trim();
        }

        return sectors;
    }

    public override string ToString() =>
        $"exposure {TotalExposure}, equity {CurrentEquity} (peak {PeakEquity}), " +
        $"loss today {RealisedLossToday}, cycle cost {CycleCost}";

    private static void EnsureCurrency(Currency currency, Money amount, string parameterName)
    {
        if (amount.Currency != currency)
        {
            throw new DomainValidationException(
                parameterName,
                $"Every amount in a snapshot must be in {currency}; received {amount.Currency}. " +
                "A total across currencies is not a quantity of anything.");
        }
    }
}
