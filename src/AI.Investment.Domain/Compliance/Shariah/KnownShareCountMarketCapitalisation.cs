using System.Globalization;
using AI.Investment.Domain.Common;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Why a point-in-time market capitalisation is or is not available.
/// </summary>
/// <remarks>
/// <see cref="MissingShareCount"/> is not the zero value; <see cref="NotEvaluated"/> is. A pair
/// nobody computed has no market capitalisation and no diagnosis, and conflating those two would
/// let an unevaluated pair be reported as an evidence gap.
/// </remarks>
public enum MarketCapitalisationStatus
{
    /// <summary>Not computed. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Computed from a latest-known share count and a point-in-time price.</summary>
    Ready = 1,

    /// <summary>No share count was knowable at the cutoff.</summary>
    MissingShareCount = 2,

    /// <summary>No price was knowable at the cutoff.</summary>
    MissingPrice = 3,

    /// <summary>The company-to-security identity is not point-in-time ready.</summary>
    IdentityNotPitReady = 4,

    /// <summary>Two equally authoritative share counts disagree.</summary>
    ConflictingShareCount = 5,

    /// <summary>Which class the count belongs to is unresolved.</summary>
    ClassScopeUnresolved = 6,

    /// <summary>The issuer has several classes and not all are priced.</summary>
    MultipleClassesIncomplete = 7,

    /// <summary>The instrument is a depositary receipt and no authoritative ratio is held.</summary>
    AdrRatioMissing = 8,

    /// <summary>A split lies between the share-count date and the price session and is unresolved.</summary>
    CorporateActionCoverageRefused = 9,

    /// <summary>The share count is not a usable number.</summary>
    InvalidShareCount = 10,

    /// <summary>The price is not a usable number.</summary>
    InvalidPrice = 11,

    /// <summary>The price currency is not stated.</summary>
    CurrencyUnknown = 12,

    /// <summary>A security structure this research path does not handle.</summary>
    UnsupportedSecurityStructure = 13,

    /// <summary>A stated reason none of the above describes.</summary>
    OtherExplicitReason = 14,
}

/// <summary>
/// A market capitalisation built from the latest share count knowable at a cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The name is the caveat.</strong> A split adjustment can make an old share count
/// comparable with a later price, but nothing here knows about issuance, buy-backs, conversions or
/// merger consideration between the share-count date and the price session. So this is not a claim
/// about the contemporaneous share count; it is the latest authoritative count that was knowable,
/// multiplied by a price that was knowable. SHAR-DATA-1B §22 asks for exactly that name, and the
/// sealed methodology's <c>LatestKnowablePeriod</c> aggregation is what makes it the right input.
/// </para>
/// <para>
/// <strong>Decimal throughout.</strong> A share count times a price is a denominator for a
/// threshold comparison, and binary floating point has no place in it.
/// </para>
/// <para>
/// <strong>A refusal never carries a value.</strong> Every non-ready status yields a null amount,
/// so a refused pair cannot be read as a market capitalisation of zero.
/// </para>
/// </remarks>
public sealed class KnownShareCountMarketCapitalisation
{
    /// <summary>The calculation identity, changed when the arithmetic or inputs change meaning.</summary>
    public const string CalculationId = "research.shariah.market-capitalisation-known-pit@1";

    private KnownShareCountMarketCapitalisation(
        MarketCapitalisationStatus status,
        decimal? amount,
        string? currency,
        decimal? shares,
        DateOnly? shareCountAsOf,
        DateTime? shareCountPublishedAtUtc,
        DateOnly? priceSessionDate,
        decimal? price,
        int? shareCountAgeDays,
        string reason)
    {
        Status = status;
        Amount = amount;
        Currency = currency;
        Shares = shares;
        ShareCountAsOf = shareCountAsOf;
        ShareCountPublishedAtUtc = shareCountPublishedAtUtc;
        PriceSessionDate = priceSessionDate;
        Price = price;
        ShareCountAgeDays = shareCountAgeDays;
        Reason = reason;
    }

    public MarketCapitalisationStatus Status { get; }

    /// <summary>The value, and null for every refusal.</summary>
    public decimal? Amount { get; }

    public string? Currency { get; }

    public decimal? Shares { get; }

    public DateOnly? ShareCountAsOf { get; }

    public DateTime? ShareCountPublishedAtUtc { get; }

    public DateOnly? PriceSessionDate { get; }

    public decimal? Price { get; }

    /// <summary>Whole days between the share-count as-of date and the price session.</summary>
    public int? ShareCountAgeDays { get; }

    public string Reason { get; }

    public bool IsReady => Status == MarketCapitalisationStatus.Ready && Amount is not null;

    /// <summary>A refusal. Never carries an amount.</summary>
    public static KnownShareCountMarketCapitalisation Refuse(
        MarketCapitalisationStatus status, string reason)
        => new(status, null, null, null, null, null, null, null, null, reason);

    /// <summary>
    /// A market capitalisation an earlier stage already computed and sealed, reconstituted for reuse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A later stage that repairs the numerator of a ratio must not also recompute the denominator,
    /// or it quietly acquires the power to move both sides at once and no before-and-after bridge
    /// means anything. This factory exists so a sealed amount can be fed to the comparison exactly as
    /// written.
    /// </para>
    /// <para>
    /// The share count, price and dates are deliberately absent rather than invented: this object
    /// knows an amount and a currency, and says so. <see cref="ShareCountAgeDays"/> is null here
    /// because no share count is being asserted, which is why the age statistics of a reusing stage
    /// must come from its own inputs and not from this.
    /// </para>
    /// </remarks>
    public static KnownShareCountMarketCapitalisation FromSealedAmount(decimal amount, string currency)
    {
        if (amount <= 0m)
        {
            return Refuse(
                MarketCapitalisationStatus.OtherExplicitReason,
                "a sealed market capitalisation of zero or below is not a usable denominator");
        }

        if (string.IsNullOrWhiteSpace(currency))
        {
            return Refuse(
                MarketCapitalisationStatus.CurrencyUnknown,
                "a market capitalisation with no currency cannot be compared with a debt figure");
        }

        return new KnownShareCountMarketCapitalisation(
            MarketCapitalisationStatus.Ready,
            amount,
            currency.Trim().ToUpperInvariant(),
            null,
            null,
            null,
            null,
            null,
            null,
            "a market capitalisation sealed by an earlier stage, reused without recomputation");
    }

    /// <summary>
    /// A single-class computation from inputs the caller has already proved admissible.
    /// </summary>
    /// <param name="shares">The latest share count knowable at the cutoff, split-adjusted if needed.</param>
    /// <param name="price">The latest close knowable at the cutoff.</param>
    public static KnownShareCountMarketCapitalisation Compute(
        decimal shares,
        DateOnly shareCountAsOf,
        DateTime shareCountPublishedAtUtc,
        decimal price,
        DateOnly priceSessionDate,
        string? currency)
    {
        if (shares <= 0m)
        {
            return Refuse(
                MarketCapitalisationStatus.InvalidShareCount,
                "a share count of zero or below is not a usable denominator input");
        }

        if (price <= 0m)
        {
            return Refuse(
                MarketCapitalisationStatus.InvalidPrice,
                "a price of zero or below is not a usable denominator input");
        }

        if (string.IsNullOrWhiteSpace(currency))
        {
            return Refuse(
                MarketCapitalisationStatus.CurrencyUnknown,
                "a market capitalisation with no currency cannot be compared with a debt figure");
        }

        if (shareCountPublishedAtUtc.Kind != DateTimeKind.Utc)
        {
            return Refuse(
                MarketCapitalisationStatus.OtherExplicitReason,
                "the share-count publication instant is not UTC");
        }

        return new KnownShareCountMarketCapitalisation(
            MarketCapitalisationStatus.Ready,
            shares * price,
            currency.Trim().ToUpperInvariant(),
            shares,
            shareCountAsOf,
            shareCountPublishedAtUtc,
            priceSessionDate,
            price,
            priceSessionDate.DayNumber - shareCountAsOf.DayNumber,
            "latest share count knowable at the cutoff, multiplied by the latest knowable close");
    }

    /// <summary>The semantic identity of this result.</summary>
    public string Digest() => SemanticDigest.Of("shar-data-1b-r-marketcap@1", new List<string>
    {
        $"calculation={CalculationId}",
        $"status={Status}",
        $"amount={Amount?.ToString(CultureInfo.InvariantCulture) ?? "-"}",
        $"currency={Currency ?? "-"}",
        $"shares={Shares?.ToString(CultureInfo.InvariantCulture) ?? "-"}",
        $"shareCountAsOf={ShareCountAsOf?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}",
        $"priceSession={PriceSessionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}",
        $"price={Price?.ToString(CultureInfo.InvariantCulture) ?? "-"}",
    });

    public override string ToString() => IsReady
        ? string.Create(CultureInfo.InvariantCulture, $"{Amount} {Currency}")
        : $"refused: {Status}";
}

/// <summary>Whether clause 3/4/2 could be evaluated, and if so what it said.</summary>
public enum RuleThreeFourTwoOutcome
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Debt over market capitalisation is at or below the sealed threshold.</summary>
    Pass = 1,

    /// <summary>It exceeds the threshold.</summary>
    Fail = 2,

    /// <summary>The market capitalisation was not available.</summary>
    MarketCapNotReady = 3,

    /// <summary>No debt figure was knowable at the cutoff.</summary>
    DebtMissing = 4,

    /// <summary>The debt figure is not point-in-time admissible.</summary>
    DebtEvidenceNotPitReady = 5,

    /// <summary>Debt and market capitalisation are in different currencies.</summary>
    DebtCurrencyMismatch = 6,

    /// <summary>A conversion would be needed and no point-in-time rate is held.</summary>
    FxRequired = 7,
}

/// <summary>
/// The sealed clause 3/4/2 comparison, evaluated only on point-in-time admissible inputs.
/// </summary>
/// <remarks>
/// <strong>A pass is not a religious verdict.</strong> It means one financial screen of one
/// transcription of one clause was satisfied on this evidence. Nothing here says a company is
/// permissible, compliant or investable, and the research interpretation this runs under is
/// owner-adopted rather than scholar-approved.
/// </remarks>
public sealed record RuleThreeFourTwoResult(
    RuleThreeFourTwoOutcome Outcome, decimal? Ratio, string Reason)
{
    /// <summary>Evaluates the sealed comparison. The threshold and operator are supplied, never assumed.</summary>
    public static RuleThreeFourTwoResult Evaluate(
        KnownShareCountMarketCapitalisation marketCap,
        decimal? debt,
        string? debtCurrency,
        decimal threshold,
        int resultScale)
    {
        ArgumentNullException.ThrowIfNull(marketCap);

        if (!marketCap.IsReady)
        {
            return new RuleThreeFourTwoResult(
                RuleThreeFourTwoOutcome.MarketCapNotReady, null,
                $"the denominator is {marketCap.Status}");
        }

        if (debt is not { } amount)
        {
            return new RuleThreeFourTwoResult(
                RuleThreeFourTwoOutcome.DebtMissing, null,
                "no interest-bearing debt figure was knowable at this cutoff");
        }

        if (string.IsNullOrWhiteSpace(debtCurrency)
            || !string.Equals(debtCurrency.Trim(), marketCap.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return new RuleThreeFourTwoResult(
                RuleThreeFourTwoOutcome.FxRequired, null,
                "debt and market capitalisation are not in the same currency, and no point-in-time "
                + "rate is held; comparing them numerically would be a fabricated conversion");
        }

        var ratio = Math.Round(amount / marketCap.Amount!.Value, resultScale, MidpointRounding.ToEven);

        // The sealed comparison is at-or-below: a value exactly equal does not exceed the threshold.
        return new RuleThreeFourTwoResult(
            ratio <= threshold ? RuleThreeFourTwoOutcome.Pass : RuleThreeFourTwoOutcome.Fail,
            ratio,
            "evaluated against the sealed threshold and at-or-below operator");
    }
}
