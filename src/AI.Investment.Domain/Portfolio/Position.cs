using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Portfolio;

/// <summary>
/// What is held in one instrument, replayed from that instrument's events.
/// </summary>
/// <remarks>
/// <para>
/// A projection, never a stored row. Two readings of the same events produce the same position, and
/// there is no way for a position to disagree with the events behind it.
/// </para>
/// <para>
/// <strong><see cref="CostBasis"/> is the authoritative number; <see cref="AverageCost"/> is
/// derived from it.</strong> The other way round loses money: an average rounded to four decimal
/// places and multiplied back by a quantity does not reproduce what was paid, and the error
/// accumulates over every partial disposal until a fully closed position reports a basis that is
/// not zero. Relief on a disposal is proportional to the basis, so closing the last unit closes the
/// basis exactly.
/// </para>
/// <para>
/// <strong>Fees are not in the basis and not in <see cref="RealisedPnL"/></strong>, because the
/// capital ledger posts them to their own account rather than into <c>Positions</c>. This model
/// agrees with the ledger about what a holding cost, and neither of them blends the venue's charge
/// into the price.
/// </para>
/// </remarks>
public sealed record Position
{
    /// <summary>Decimal places an average cost is presented to.</summary>
    /// <remarks>
    /// The same precision the money columns are stored at. It is a presentation figure: nothing in
    /// this type or the calculator computes with it.
    /// </remarks>
    public const int AverageCostDecimals = 4;

    private Position(
        string instrument,
        decimal quantity,
        Money costBasis,
        Money realisedPnL,
        SecurityId? securityId = null)
    {
        Instrument = instrument;
        Quantity = quantity;
        CostBasis = costBasis;
        RealisedPnL = realisedPnL;
        SecurityId = securityId;
    }

    public string Instrument { get; }

    /// <summary>The authoritative security, when known. The instrument is then a display label only.</summary>
    public SecurityId? SecurityId { get; }

    /// <summary>Units held. Zero for a position that has been fully closed.</summary>
    public decimal Quantity { get; }

    /// <summary>What the held units cost, fees excluded. Exactly zero when nothing is held.</summary>
    public Money CostBasis { get; }

    /// <summary>
    /// Profit and loss on quantity that has actually been disposed of. Never touches open units.
    /// </summary>
    public Money RealisedPnL { get; }

    public bool IsOpen => Quantity > 0m;

    /// <summary>
    /// The mean cost of a held unit, rounded for presentation. Null when nothing is held.
    /// </summary>
    /// <remarks>
    /// Null rather than zero: an average cost of nothing is not zero, it is undefined, and a zero
    /// would read as a free holding on any screen that shows it.
    /// </remarks>
    public Money? AverageCost => Quantity > 0m
        ? Money.Create(
            Math.Round(CostBasis.Amount / Quantity, AverageCostDecimals, MidpointRounding.ToEven),
            CostBasis.Currency)
        : null;

    /// <summary>An instrument with no events, or one that has been closed.</summary>
    public static Position Flat(string instrument, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(currency);

        return new Position(Name(instrument), 0m, Money.Zero(currency), Money.Zero(currency));
    }

    /// <summary>A security with no events. The display label may be empty; the SecurityId is the identity.</summary>
    public static Position Flat(SecurityId securityId, string? displayInstrument, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(currency);

        return new Position(
            string.IsNullOrWhiteSpace(displayInstrument) ? securityId.Value.ToString("D") : displayInstrument.Trim(),
            0m,
            Money.Zero(currency),
            Money.Zero(currency),
            securityId);
    }

    /// <summary>
    /// PAPER-HARDENING-1B: restores a SecurityId-keyed position exactly as a snapshot recorded it - the state the
    /// Acquire/Dispose fold under <see cref="AccountingPrecisionPolicyV1"/> had reached. It computes nothing: every later
    /// change still goes through <see cref="Acquire"/> and <see cref="Dispose"/>.
    /// </summary>
    /// <remarks>
    /// It refuses what that fold can never produce: a negative quantity or cost basis, a closed position carrying a cost
    /// basis (a full close relieves the rest, so a closed basis is exactly zero), amounts or quantities outside the
    /// representable ranges of accounting-precision@1, or a cost and a realised P&amp;L in different currencies.
    /// </remarks>
    public static Position Restore(SecurityId securityId, string? displayInstrument, decimal quantity, Money costBasis, Money realisedPnL)
    {
        ArgumentNullException.ThrowIfNull(costBasis);
        ArgumentNullException.ThrowIfNull(realisedPnL);

        if (securityId.Value == Guid.Empty)
        {
            throw new DomainValidationException(nameof(securityId), "A restored position needs a SecurityId.");
        }

        if (quantity < 0m || costBasis.Amount < 0m)
        {
            throw new DomainRuleViolationException("Position.InvalidRestore", "A restored position never holds a negative quantity or cost basis.");
        }

        if (quantity == 0m && costBasis.Amount != 0m)
        {
            throw new DomainRuleViolationException("Position.InvalidRestore", "A closed position carries exactly zero cost basis under accounting-precision@1.");
        }

        if (costBasis.Currency != realisedPnL.Currency)
        {
            throw new DomainRuleViolationException("Position.InvalidRestore", "A restored position's cost and realised P&L are in one currency.");
        }

        if (!AccountingPrecisionPolicyV1.IsRepresentableQuantity(quantity)
            || !AccountingPrecisionPolicyV1.IsRepresentableAmount(costBasis.Amount)
            || !AccountingPrecisionPolicyV1.IsRepresentableAmount(realisedPnL.Amount))
        {
            throw new DomainRuleViolationException("Position.InvalidRestore", "A restored position lies outside accounting-precision@1's representable ranges.");
        }

        return new Position(
            string.IsNullOrWhiteSpace(displayInstrument) ? securityId.Value.ToString("D") : displayInstrument.Trim(),
            quantity,
            costBasis,
            realisedPnL,
            securityId);
    }

    /// <summary>
    /// PAPER-HARDENING-1B: the same position with every decimal at its minimal scale (trailing zeros removed). The value is
    /// unchanged - this is not rounding - but the rendering no longer depends on where the decimals came from (a database
    /// column's fixed scale, or a snapshot's canonical form).
    /// </summary>
    public Position Canonical() => new(
        Instrument,
        Minimal(Quantity),
        Money.Create(Minimal(CostBasis.Amount), CostBasis.Currency),
        Money.Create(Minimal(RealisedPnL.Amount), RealisedPnL.Currency),
        SecurityId);

    /// <summary>The value at its minimal scale: dividing by one with 28 trailing zeros normalises the scale exactly.</summary>
    public static decimal Minimal(decimal value) => value / 1.0000000000000000000000000000m;

    /// <summary>Applies an acquisition.</summary>
    public Position Acquire(decimal quantity, Money notional)
    {
        ArgumentNullException.ThrowIfNull(notional);

        EnsurePositive(quantity);
        EnsureCurrency(notional);

        return new Position(
            Instrument,
            Quantity + quantity,
            CostBasis.Add(notional),
            RealisedPnL,
            SecurityId);
    }

    /// <summary>
    /// Applies a disposal, relieving cost in proportion and realising the difference.
    /// </summary>
    /// <remarks>
    /// Disposing of the whole holding relieves the whole basis by construction - the proportion is
    /// one - so a closed position reports exactly zero rather than a rounding residue.
    /// </remarks>
    public Position Dispose(decimal quantity, Money proceeds)
    {
        ArgumentNullException.ThrowIfNull(proceeds);

        EnsurePositive(quantity);
        EnsureCurrency(proceeds);

        if (quantity > Quantity)
        {
            throw new DomainRuleViolationException(
                "Position.OverDisposal",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cannot dispose of {quantity} units of '{Instrument}' when {Quantity} are held. " +
                    $"This platform holds long positions only; the alternative to refusing is opening " +
                    $"a short one, which nothing in its execution path can do."));
        }

        // PAPER-PRECISION-1: the sealed residual-preserving allocation; remaining cost is the exact difference.
        var relieved = AccountingPrecisionPolicyV1.RelievedCost(CostBasis, Quantity, quantity);

        return new Position(
            Instrument,
            Quantity - quantity,
            CostBasis.Subtract(relieved),
            RealisedPnL.Add(proceeds.Subtract(relieved)),
            SecurityId);
    }

    private void EnsureCurrency(Money amount)
    {
        if (amount.Currency != CostBasis.Currency)
        {
            throw new DomainValidationException(
                nameof(amount),
                $"'{Instrument}' is held in {CostBasis.Currency} and the amount is in " +
                $"{amount.Currency}. This model does not convert; a position in two currencies is " +
                "two positions.");
        }
    }

    private static void EnsurePositive(decimal quantity)
    {
        if (quantity <= 0m)
        {
            throw new DomainValidationException(
                nameof(quantity),
                "A position change must move a positive number of units. Zero would be a fill that " +
                $"did not happen. Received {quantity.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    private static string Name(string? instrument) =>
        string.IsNullOrWhiteSpace(instrument)
            ? throw new DomainValidationException(nameof(instrument), "A position needs an instrument.")
            : instrument.Trim();

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Instrument}: {Quantity} at {CostBasis} (realised {RealisedPnL})");
}
