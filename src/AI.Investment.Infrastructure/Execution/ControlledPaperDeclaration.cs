using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Infrastructure.Execution;

/// <summary>
/// PAPER-ENABLEMENT-1: the tracked controlled-paper declaration - the account, the declared instruments, the RK-1 and
/// fill policies, and the local market script. Loaded only for a ControlledPaperEnvironment whose writer guard passed;
/// anything malformed refuses to load rather than being repaired.
/// </summary>
public sealed class ControlledPaperDeclaration
{
    public const string Schema = "controlled-paper-declaration@1";

    private ControlledPaperDeclaration(
        string accountId, Currency currency, decimal initialFunding, IReadOnlyDictionary<SecurityId, ControlledPaperInstrument> instruments,
        RiskPolicy riskPolicy, PaperFillPolicyV1 fillPolicy, IReadOnlyDictionary<long, PaperMarketSnapshot> snapshots, string sha256, PaperStrategyRegistry strategies)
    {
        AccountId = accountId;
        Currency = currency;
        InitialFunding = initialFunding;
        Instruments = instruments;
        RiskPolicy = riskPolicy;
        FillPolicy = fillPolicy;
        Snapshots = snapshots;
        Sha256 = sha256;
        Strategies = strategies;
    }

    public string AccountId { get; }

    public Currency Currency { get; }

    public decimal InitialFunding { get; }

    public IReadOnlyDictionary<SecurityId, ControlledPaperInstrument> Instruments { get; }

    public RiskPolicy RiskPolicy { get; }

    public PaperFillPolicyV1 FillPolicy { get; }

    public IReadOnlyDictionary<long, PaperMarketSnapshot> Snapshots { get; }

    /// <summary>SHA-256 of the file's UTF-8 bytes with CRLF normalised to LF.</summary>
    public string Sha256 { get; }

    /// <summary>
    /// PAPER-REAL-READINESS-1: the strategies this environment may execute for. Empty when the declaration names none - then
    /// every new order is refused (StrategyRequired / StrategyUnknown). No strategy is ever live-eligible.
    /// </summary>
    public PaperStrategyRegistry Strategies { get; }

    public static ControlledPaperDeclaration Load(string path) =>
        Parse(File.ReadAllText(path ?? throw new ArgumentNullException(nameof(path)), Encoding.UTF8), requireDigests: true);

    /// <summary>The snapshot digests the declaration must pin, computed from its own entries.</summary>
    public static IReadOnlyDictionary<long, string> ComputeSnapshotDigests(string json) =>
        Parse(json, requireDigests: false).Snapshots.ToDictionary(p => p.Key, p => p.Value.Digest());

    public static ControlledPaperDeclaration Parse(string json, bool requireDigests)
    {
        ArgumentNullException.ThrowIfNull(json);

        var normalised = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        using var document = JsonDocument.Parse(normalised);
        var root = document.RootElement;

        Require(root.GetProperty("Schema").GetString() == Schema, "schema");
        Require(root.GetProperty("EnvironmentClass").GetString() == nameof(EnvironmentClass.ControlledPaperEnvironment), "environment class");
        Require(root.GetProperty("SyntheticOnly").GetBoolean(), "SyntheticOnly must be true");

        var account = root.GetProperty("Account");
        Require(account.GetProperty("SyntheticCapital").GetBoolean() && !account.GetProperty("RealMoney").GetBoolean() && !account.GetProperty("Margin").GetBoolean(),
            "the account must be synthetic capital, no real money, no margin");

        var currency = Currency.Create(account.GetProperty(nameof(Currency)).GetString()!);
        var funding = account.GetProperty(nameof(InitialFunding)).GetDecimal();
        Require(funding > 0m, "initial funding must be positive");

        var instruments = new Dictionary<SecurityId, ControlledPaperInstrument>();

        foreach (var i in root.GetProperty(nameof(Instruments)).EnumerateArray())
        {
            var instrument = ControlledPaperInstrument.Declare(new SecurityId(Guid.Parse(i.GetProperty("SecurityId").GetString()!)),
                i.GetProperty("DisplaySymbol").GetString()!, i.GetProperty("DisplayName").GetString()!);
            Require(instruments.TryAdd(instrument.SecurityId, instrument), "duplicate instrument");
        }

        Require(instruments.Count is >= 1 and <= 8, "between one and eight instruments");

        var risk = root.GetProperty(nameof(RiskPolicy));
        Require(risk.GetProperty(nameof(Currency)).GetString() == currency.Code, "risk policy currency");
        var riskPolicy = RiskPolicy.Create(
            risk.GetProperty("Version").GetString()!,
            currency,
            LimitSet.Create(
            [
                Limit.OfMoney(LimitKind.MaxPositionSize, Money.Create(risk.GetProperty("MaxPositionSize").GetDecimal(), currency)),
                Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromMinutes(risk.GetProperty("MaxMarketDataAgeMinutes").GetInt32())),
            ]),
            [LimitKind.MaxPositionSize, LimitKind.MaxMarketDataAge],
            risk.GetProperty("QuantityIncrement").GetDecimal());

        var fill = root.GetProperty(nameof(FillPolicy));
        var fillPolicy = PaperFillPolicyV1.Create(fill.GetProperty("SlippageBasisPoints").GetDecimal(), fill.GetProperty("PriceDecimals").GetInt32(),
            TimeSpan.FromMinutes(fill.GetProperty("MaxSnapshotAgeMinutes").GetInt32()));

        var snapshots = new SortedDictionary<long, PaperMarketSnapshot>();

        foreach (var s in root.GetProperty("MarketSnapshots").EnumerateArray())
        {
            var observed = DateTime.Parse(s.GetProperty("ObservedAtUtc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            var snapshot = new PaperMarketSnapshot(new SecurityId(Guid.Parse(s.GetProperty("SecurityId").GetString()!)),
                Money.Create(s.GetProperty("Price").GetDecimal(), currency), DateTime.SpecifyKind(observed, DateTimeKind.Utc), s.GetProperty("AvailableQuantity").GetDecimal());

            Require(snapshots.TryAdd(s.GetProperty("Sequence").GetInt64(), snapshot), "duplicate snapshot sequence");

            // A snapshot for an undeclared identity must say it is a refusal probe.
            Require(instruments.ContainsKey(snapshot.SecurityId) || s.TryGetProperty("Probe", out _), "a snapshot for an undeclared identity that is not marked as a refusal probe");
        }

        if (requireDigests)
        {
            var pinned = root.GetProperty("MarketSnapshotDigests");

            foreach (var (sequence, snapshot) in snapshots)
            {
                Require(pinned.TryGetProperty(sequence.ToString(CultureInfo.InvariantCulture), out var digest) && digest.GetString() == snapshot.Digest(),
                    "snapshot " + sequence + " does not reproduce its pinned digest");
            }

            Require(pinned.EnumerateObject().Count() == snapshots.Count, "pinned digests name a snapshot that does not exist");
        }

        Require(root.GetProperty("Secrets").GetString() == "none", "Secrets must be none");

        var strategies = new List<StrategyDefinition>();

        if (root.TryGetProperty(nameof(Strategies), out var declared))
        {
            foreach (var s in declared.EnumerateArray())
            {
                var limits = s.GetProperty("Limits");
                strategies.Add(StrategyDefinition.Create(
                    StrategyId.Create(Guid.Parse(s.GetProperty("StrategyId").GetString()!)),
                    s.GetProperty("StrategyKey").GetString()!,
                    s.GetProperty("Version").GetInt32(),
                    s.GetProperty("DisplayNameKey").GetString()!,
                    s.GetProperty("Enabled").GetBoolean(),
                    s.GetProperty("PaperEligible").GetBoolean(),
                    s.GetProperty("LiveEligible").GetBoolean(),
                    s.GetProperty("RiskPolicyReference").GetString()!,
                    currency,
                    new StrategyLimits(
                        Optional(limits, "MaxGrossNotional"), Optional(limits, "MaxNetNotional"),
                        Optional(limits, "MaxOpenPositions") is { } open ? (int)open : null,
                        Optional(limits, "MaxSingleSecurityExposure"), Optional(limits, "MaxDailyNewNotional"),
                        Optional(limits, "MaxLiquidityParticipation"))));
            }
        }

        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised))).ToLowerInvariant();

        return new ControlledPaperDeclaration(account.GetProperty(nameof(AccountId)).GetString()!, currency, funding, instruments, riskPolicy, fillPolicy, snapshots, sha,
            PaperStrategyRegistry.Create(strategies));
    }

    /// <summary>A limit the declaration states, or null when it is absent or null (never read as unlimited).</summary>
    private static decimal? Optional(JsonElement limits, string name) =>
        limits.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetDecimal() : null;

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("The controlled-paper declaration is refused: " + what + ".");
        }
    }
}

/// <summary>
/// PAPER-ENABLEMENT-1: paper eligibility in the ControlledPaperEnvironment. A declared controlled-paper instrument is
/// eligible for paper mechanics; every other identity - every real security, every undeclared reserved identity, every
/// caller-supplied GUID - gets exactly the answer of <see cref="FinalShariahExecutionEligibilityGate"/>: blocked.
/// </summary>
public sealed class ControlledPaperInstrumentEligibility : IPaperExecutionEligibility
{
    private static readonly FinalShariahExecutionEligibilityGate Gate = new();

    private readonly IReadOnlyDictionary<SecurityId, ControlledPaperInstrument> _instruments;

    public ControlledPaperInstrumentEligibility(ControlledPaperDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        _instruments = declaration.Instruments;
    }

    public PaperExecutionEligibility Evaluate(SecurityId securityId) =>
        ControlledPaperInstrument.IsReservedIdentity(securityId) && _instruments.TryGetValue(securityId, out var instrument)
            ? PaperExecutionEligibility.DeclaredControlledPaperInstrument(instrument)
            : Gate.Evaluate(securityId);
}

/// <summary>PAPER-ENABLEMENT-1: the declared local market script. Nothing is fetched.</summary>
public sealed class ControlledPaperMarketData : IControlledPaperMarketData
{
    private readonly IReadOnlyDictionary<long, PaperMarketSnapshot> _snapshots;

    public ControlledPaperMarketData(ControlledPaperDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        _snapshots = declaration.Snapshots;
    }

    public PaperMarketSnapshot? Snapshot(long sequence) => _snapshots.GetValueOrDefault(sequence);
}

/// <summary>Everywhere but an enabled ControlledPaperEnvironment: no market data exists.</summary>
public sealed class NoControlledPaperMarketData : IControlledPaperMarketData
{
    public PaperMarketSnapshot? Snapshot(long sequence) => null;
}

/// <summary>
/// PAPER-ENABLEMENT-1: the writer's composition, decided once, lazily, from the host's final configuration - so a value a
/// test host or a later configuration source adds is the one decided on. Disabled unless
/// <see cref="PaperEnvironmentGuard.WriterEnabled"/>.
/// </summary>
public sealed class ControlledPaperComposition
{
    private ControlledPaperComposition(ControlledPaperRuntimeOptions options, IPaperExecutionEligibility eligibility, IControlledPaperMarketData market, ControlledPaperDeclaration? declaration)
    {
        Options = options;
        Eligibility = eligibility;
        Market = market;
        Declaration = declaration;
    }

    public ControlledPaperRuntimeOptions Options { get; }

    public IPaperExecutionEligibility Eligibility { get; }

    public IControlledPaperMarketData Market { get; }

    public ControlledPaperDeclaration? Declaration { get; }

    public bool WriterEnabled => Declaration is not null;

    public static ControlledPaperComposition From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!PaperEnvironmentGuard.WriterEnabled(configuration))
        {
            return new(new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(), new NoControlledPaperMarketData(), null);
        }

        var declaration = ControlledPaperDeclaration.Load(PaperEnvironmentGuard.Bind(configuration).ControlledPaperDeclarationPath!);

        return new(
            new ControlledPaperRuntimeOptions
            {
                Mode = Domain.Execution.ExecutionMode.Paper,
                AccountId = declaration.AccountId,
                Currency = declaration.Currency,
                InitialFunding = declaration.InitialFunding,
                RiskPolicy = declaration.RiskPolicy,
                FillPolicy = declaration.FillPolicy,
                Strategies = declaration.Strategies,
            },
            new ControlledPaperInstrumentEligibility(declaration),
            new ControlledPaperMarketData(declaration),
            declaration);
    }
}
