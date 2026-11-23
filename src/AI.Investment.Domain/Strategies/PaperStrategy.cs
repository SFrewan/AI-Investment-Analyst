using System.Globalization;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Strategies;

/// <summary>
/// PAPER-REAL-READINESS-1: the stable identity of an execution strategy. A GUID declared once in the strategy registry.
/// It is never derived from a display name, a strategy key, a ticker or an order description, and it is immutable for an
/// order intent once the intent exists.
/// </summary>
public readonly record struct StrategyId(Guid Value)
{
    public static StrategyId Create(Guid value) => value == Guid.Empty
        ? throw new DomainValidationException(nameof(value), "A strategy id may not be the empty GUID.")
        : new StrategyId(value);

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// The strategy's own risk limits, in the strategy's currency. A null limit is not configured: it is never read as
/// unlimited. The four core limits are required for any order; net notional and liquidity participation are evaluated
/// only when configured.
/// </summary>
public sealed record StrategyLimits(
    decimal? MaxGrossNotional,
    decimal? MaxNetNotional,
    int? MaxOpenPositions,
    decimal? MaxSingleSecurityExposure,
    decimal? MaxDailyNewNotional,
    decimal? MaxLiquidityParticipation)
{
    public static StrategyLimits None { get; } = new(null, null, null, null, null, null);

    internal void Validate()
    {
        if (MaxGrossNotional < 0m || MaxNetNotional < 0m || MaxOpenPositions < 0 || MaxSingleSecurityExposure < 0m || MaxDailyNewNotional < 0m
            || MaxLiquidityParticipation is < 0m or > 1m)
        {
            throw new DomainValidationException(nameof(StrategyLimits),
                "Strategy limits are non-negative, and a liquidity participation cap is a fraction between 0 and 1.");
        }
    }

    /// <summary>The limit lines that enter the strategy-risk digest, in a fixed order.</summary>
    internal IEnumerable<string> Lines() =>
    [
        "maxGross=" + Text(MaxGrossNotional),
        "maxNet=" + Text(MaxNetNotional),
        "maxOpenPositions=" + (MaxOpenPositions?.ToString(CultureInfo.InvariantCulture) ?? "unconfigured"),
        "maxSingleSecurity=" + Text(MaxSingleSecurityExposure),
        "maxDailyNew=" + Text(MaxDailyNewNotional),
        "maxLiquidityParticipation=" + Text(MaxLiquidityParticipation),
    ];

    private static string Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unconfigured";
}

/// <summary>
/// One registered strategy. The registry - not the order, not a display name - is the authority on whether a strategy
/// exists, is enabled and may place paper orders. <see cref="LiveEligible"/> can never be true.
/// </summary>
public sealed partial record StrategyDefinition
{
    private StrategyDefinition(
        StrategyId strategyId, string strategyKey, int version, string displayNameKey, bool enabled, bool paperEligible,
        string riskPolicyReference, Currency currency, StrategyLimits limits)
    {
        StrategyId = strategyId;
        StrategyKey = strategyKey;
        Version = version;
        DisplayNameKey = displayNameKey;
        Enabled = enabled;
        PaperEligible = paperEligible;
        RiskPolicyReference = riskPolicyReference;
        Currency = currency;
        Limits = limits;
    }

    public StrategyId StrategyId { get; }

    /// <summary>A stable machine key (lower-case slug). Metadata only: risk and identity never read it.</summary>
    public string StrategyKey { get; }

    public int Version { get; }

    /// <summary>A localization key for the display name. Display only.</summary>
    public string DisplayNameKey { get; }

    public bool Enabled { get; }

    public bool PaperEligible { get; }

    /// <summary>Always false: no strategy is live-eligible, and the registry refuses to declare one.</summary>
    public bool LiveEligible { get; }

    public string RiskPolicyReference { get; }

    public Currency Currency { get; }

    public StrategyLimits Limits { get; }

    public static StrategyDefinition Create(
        StrategyId strategyId, string strategyKey, int version, string displayNameKey, bool enabled, bool paperEligible, bool liveEligible,
        string riskPolicyReference, Currency currency, StrategyLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (liveEligible)
        {
            throw new DomainRuleViolationException("Strategy.LiveNeverEligible", "No strategy may be declared live-eligible.");
        }

        if (strategyId.Value == Guid.Empty || string.IsNullOrWhiteSpace(strategyKey) || !Key().IsMatch(strategyKey) || version < 1
            || string.IsNullOrWhiteSpace(displayNameKey) || string.IsNullOrWhiteSpace(riskPolicyReference))
        {
            throw new DomainValidationException(nameof(strategyKey),
                "A strategy needs a non-empty id, a lower-case key, a version of at least 1, a display-name key and a risk policy reference.");
        }

        limits.Validate();

        return new StrategyDefinition(strategyId, strategyKey, version, displayNameKey.Trim(), enabled, paperEligible, riskPolicyReference.Trim(), currency, limits);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Key();
}

/// <summary>Why a strategy may or may not place a paper order.</summary>
public enum StrategyResolutionStatus
{
    Unknown = 0,
    Accepted = 1,

    /// <summary>The request named no strategy; a new order always names one.</summary>
    StrategyRequired = 2,

    /// <summary>The id is not in the registry.</summary>
    StrategyUnknown = 3,

    StrategyDisabled = 4,

    StrategyNotPaperEligible = 5,
}

public sealed record StrategyResolution(StrategyResolutionStatus Status, StrategyDefinition? Strategy)
{
    public bool Accepted => Status == StrategyResolutionStatus.Accepted && Strategy is not null;
}

/// <summary>The registered strategies. Lookup is by <see cref="StrategyId"/> only.</summary>
public sealed class PaperStrategyRegistry
{
    private readonly IReadOnlyDictionary<StrategyId, StrategyDefinition> _strategies;

    private PaperStrategyRegistry(IReadOnlyDictionary<StrategyId, StrategyDefinition> strategies) => _strategies = strategies;

    public static PaperStrategyRegistry Empty { get; } = new(new Dictionary<StrategyId, StrategyDefinition>());

    public IReadOnlyCollection<StrategyDefinition> Strategies => [.. _strategies.Values.OrderBy(s => s.StrategyId.Value)];

    public static PaperStrategyRegistry Create(IEnumerable<StrategyDefinition> strategies)
    {
        ArgumentNullException.ThrowIfNull(strategies);
        var byId = new Dictionary<StrategyId, StrategyDefinition>();
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var s in strategies)
        {
            if (!byId.TryAdd(s.StrategyId, s) || !keys.Add(s.StrategyKey + "@" + s.Version.ToString(CultureInfo.InvariantCulture)))
            {
                throw new DomainValidationException(nameof(strategies), "A strategy id, and a strategy key and version, may each be registered once.");
            }
        }

        return new PaperStrategyRegistry(byId);
    }

    public StrategyDefinition? Find(StrategyId strategyId) => _strategies.TryGetValue(strategyId, out var s) ? s : null;

    /// <summary>Whether <paramref name="strategyId"/> may place a paper order now. Nothing is inferred from anything but the id.</summary>
    public StrategyResolution Resolve(StrategyId? strategyId)
    {
        if (strategyId is not { } id)
        {
            return new(StrategyResolutionStatus.StrategyRequired, null);
        }

        if (Find(id) is not { } strategy)
        {
            return new(StrategyResolutionStatus.StrategyUnknown, null);
        }

        return !strategy.Enabled ? new(StrategyResolutionStatus.StrategyDisabled, strategy)
            : !strategy.PaperEligible ? new(StrategyResolutionStatus.StrategyNotPaperEligible, strategy)
            : new(StrategyResolutionStatus.Accepted, strategy);
    }
}
