using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Risk;

/// <summary>Buy or sell. Direction is the side; quantity is always positive.</summary>
public enum RiskSide
{
    /// <summary>Never valid on a request.</summary>
    Unknown = 0,

    Buy = 1,

    Sell = 2,
}

/// <summary>The deterministic risk decision on one proposed action. There is no override state.</summary>
public enum RiskDecision
{
    /// <summary>Never valid on a completed assessment.</summary>
    Unknown = 0,

    /// <summary>Every check passed.</summary>
    Accepted = 1,

    /// <summary>At least one check failed. Final: no upper layer may overturn it.</summary>
    Refused = 2,

    /// <summary>Nothing failed, but at least one check could not be measured. Fail-closed: not accepted.</summary>
    NotEvaluable = 3,
}

/// <summary>
/// A versioned, immutable risk policy: the limit set, the base currency, the limit kinds that must be
/// configured, and the quantity increment sizing floors to.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Required kinds close the "limit nobody configured" gap.</strong> The limit engine has always
/// skipped an unconfigured kind, and that behaviour is unchanged. A risk assessment names the kinds it
/// relies on, and a required kind with no configured limit is NotEvaluable - never an implicit infinity.
/// </para>
/// <para>
/// Supplied by the application or bootstrap layer; nothing here reads configuration or the environment.
/// </para>
/// </remarks>
public sealed class RiskPolicy
{
    /// <summary>The rounding rule sizing applies, bound into the digest.</summary>
    public const string RoundingRule = "sizing-floor-to-quantity-increment; all comparisons in exact decimal";

    private static readonly string[] Semantics =
    [
        "notional=quantity*evaluation-price, exact decimal",
        "money-and-ratio-ceilings: observed<=limit passes",
        "daily-loss-and-drawdown: reaching the ceiling fails",
        "action-count: taken>=ceiling fails",
        "daily-gross-notional: buys and sells summed, never netted; UTC day",
        "market-data-age: exactly the maximum passes; future data is not evaluable",
        "currency: no conversion; a mismatch is not evaluable",
        "overall: any fail refuses; else any not-evaluable is not evaluable; else accepted",
        "identity: SecurityId; a ticker is a label only",
    ];

    private RiskPolicy(string version, Currency currency, LimitSet limits, IReadOnlyList<LimitKind> requiredKinds, decimal quantityIncrement)
    {
        Version = version;
        Currency = currency;
        Limits = limits;
        RequiredKinds = requiredKinds;
        QuantityIncrement = quantityIncrement;
    }

    public string Version { get; }

    /// <summary>The base currency. Nothing is converted into it.</summary>
    public Currency Currency { get; }

    public LimitSet Limits { get; }

    /// <summary>The limit kinds this policy requires to be configured, sorted.</summary>
    public IReadOnlyList<LimitKind> RequiredKinds { get; }

    /// <summary>The smallest tradable quantity step. Sizing floors to it.</summary>
    public decimal QuantityIncrement { get; }

    public static RiskPolicy Create(string version, Currency currency, LimitSet limits, IEnumerable<LimitKind> requiredKinds, decimal quantityIncrement)
    {
        ArgumentNullException.ThrowIfNull(currency);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(requiredKinds);

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new DomainValidationException(nameof(version), "A risk policy must be versioned.");
        }

        var required = requiredKinds.Distinct().Order().ToList();

        if (required.Count == 0)
        {
            throw new DomainValidationException(
                nameof(requiredKinds),
                "A risk policy must require at least one limit. A policy requiring nothing would accept everything by default.");
        }

        if (required.Any(k => k == LimitKind.Unknown || !Enum.IsDefined(k)))
        {
            throw new DomainValidationException(nameof(requiredKinds), "Only configurable limit kinds may be required.");
        }

        if (quantityIncrement <= 0m)
        {
            throw new DomainValidationException(nameof(quantityIncrement), "The quantity increment must be positive.");
        }

        return new RiskPolicy(version.Trim(), currency, limits, required, quantityIncrement);
    }

    /// <summary>
    /// The RiskPolicyDigest: version, currency, increment, rounding, required kinds, every limit and the
    /// allow-list, and the evaluation semantics - each sorted, so declaration order cannot change it.
    /// No path, machine or timestamp.
    /// </summary>
    public string Digest()
    {
        var lines = new List<string>
        {
            "version=" + Version,
            "currency=" + Currency,
            "quantityIncrement=" + QuantityIncrement.ToString(CultureInfo.InvariantCulture),
            "rounding=" + RoundingRule,
            "refusesEverything=" + Limits.RefusesEverything,
        };

        lines.AddRange(RequiredKinds.Select(k => "required=" + k));
        lines.AddRange(Limits.Limits.Select(LimitLine).Order(StringComparer.Ordinal));
        lines.AddRange(Limits.AllowedInstruments.Select(i => "allow=" + i.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal));
        lines.AddRange(Semantics.Select(s => "semantics=" + s));

        return SemanticDigest.Of("rk-1-risk-policy@1", lines);
    }

    private static string LimitLine(Limit limit) =>
        string.Join('|',
            "limit",
            limit.Kind.ToString(),
            limit.Capability?.ToString() ?? "*",
            limit.Amount is { } a ? "money:" + a.Currency + ":" + a.Amount.ToString(CultureInfo.InvariantCulture) : string.Empty,
            limit.Count?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            limit.Duration is { } d ? "seconds:" + ((decimal)d.TotalSeconds).ToString(CultureInfo.InvariantCulture) : string.Empty,
            limit.Ratio is { } r ? "ratio:" + r.Ratio.ToString(CultureInfo.InvariantCulture) : string.Empty);
}
