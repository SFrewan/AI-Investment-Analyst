using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>
/// What a forward-outcome label measures. Price only, in this build.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The distinction is not pedantic and the wrong name would be a false claim.</strong> A
/// price-only return says what the quoted price did. A total shareholder return says what an
/// investor received, and the difference is every cash distribution over the window - which this
/// platform does not hold. Reporting the first under the second's name would understate the
/// outcome for every dividend payer and overstate the rank's explanatory power for exactly the
/// subjects most likely to pay one.
/// </para>
/// <para>
/// So the kind is part of the label definition and bound into its digest, and the one this build
/// cannot compute is nameable rather than absent.
/// </para>
/// </remarks>
public enum OutcomeReturnKind
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// The change in the quoted close, restated for splits. Excludes dividends and every other
    /// cash distribution. The only kind this build permits.
    /// </summary>
    SplitAdjustedPriceOnly = 1,

    /// <summary>
    /// The raw change in quoted closes, unadjusted. Not permitted: across a split it reports the
    /// ratio as a return, and a four-for-one looks like a seventy-five per cent collapse.
    /// </summary>
    RawCloseOnly = 2,

    /// <summary>
    /// Price change plus reinvested distributions. Not permitted: this platform holds no
    /// dividend, and a total return computed without them is a price return wearing a better name.
    /// </summary>
    TotalShareholderReturn = 3,
}

/// <summary>Which session a forward window opens on.</summary>
public enum StartPriceRule
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// The first session whose close became public strictly after the knowledge cutoff. The only
    /// rule this build permits.
    /// </summary>
    FirstSessionPublishedStrictlyAfterCutoff = 1,

    /// <summary>
    /// The last close knowable at the cutoff. Not permitted: that price was already fixed while
    /// the ranking was being formed, so a rank could be "traded" against a number that had
    /// already happened.
    /// </summary>
    LastCloseKnowableAtCutoff = 2,
}

/// <summary>What a label does when a price it needs is absent.</summary>
public enum MissingPricePolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Refuse, naming which end was missing. The only policy this build permits.</summary>
    RefuseAndReport = 1,

    /// <summary>Carry the previous close forward. Not permitted: it invents a session.</summary>
    CarryForward = 2,

    /// <summary>Treat the window as flat. Not permitted: a missing outcome is not a zero return.</summary>
    SubstituteZeroReturn = 3,
}

/// <summary>What a label does when a split may have occurred inside its window.</summary>
public enum UnresolvedActionPolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Refuse the label for that window. The only policy this build permits.
    /// </summary>
    RefuseWindow = 1,

    /// <summary>
    /// Assume no split occurred because none was recorded. Not permitted: the platform holds
    /// thirty-one split candidate events with no corporate action, so silence is known to be
    /// unreliable, and a raw return across one reports the ratio as performance.
    /// </summary>
    AssumeNoSplit = 2,
}

/// <summary>A pre-registered forward horizon, in trading sessions.</summary>
/// <remarks>
/// <para>
/// Sessions rather than calendar days, because a calendar horizon lands on a different number of
/// observations depending on holidays and would make two subjects' windows incomparable.
/// </para>
/// <para>
/// <strong>Both values were fixed before any outcome was computed</strong> and neither may move
/// afterwards. A horizon chosen after seeing which one worked is the outcome selecting its own
/// test.
/// </para>
/// </remarks>
public sealed record ForwardHorizon(int Sessions)
{
    /// <summary>About one trading month.</summary>
    public static ForwardHorizon Sessions20 { get; } = new(20);

    /// <summary>About one trading quarter.</summary>
    public static ForwardHorizon Sessions60 { get; } = new(60);

    /// <summary>The two this build evaluates. Pre-registered; not a search space.</summary>
    public static IReadOnlyList<ForwardHorizon> PreRegistered { get; } = [Sessions20, Sessions60];

    public string Canonical() => $"h{Sessions.ToString(CultureInfo.InvariantCulture)}";

    public override string ToString() => $"{Sessions} sessions";
}

/// <summary>
/// A forward-outcome label, declared as versioned data.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything arguable is a field.</strong> Which session the window opens on, how long it
/// runs, how splits are handled, what happens when a price is missing or a split is unaccounted
/// for, what the number excludes, and how it is rounded. All of it is bound into
/// <see cref="Digest"/>, so a label computed under a different rule cannot claim to be the same
/// measurement.
/// </para>
/// <para>
/// <strong>The split-adjustment algorithm is named, not reimplemented.</strong> The label records
/// <see cref="SplitAdjustmentPlan.RuleId"/> and its version and defers the arithmetic to
/// <see cref="SplitAdjustment"/>, which already restates a series into one share basis and refuses
/// a series carrying a step no known split explains. A second formula here would be a second
/// opinion about what a split does to a price.
/// </para>
/// </remarks>
public sealed record OutcomeLabelDefinition
{
    /// <summary>
    /// The scale a return is rounded to, half-to-even.
    /// </summary>
    /// <remarks>
    /// Twelve places. Far finer than any difference that could matter to a rank correlation, and
    /// far coarser than the worst rounding the split arithmetic can introduce: fourteen of the
    /// sixty-eight landed ratios are non-terminating as a quotient, and dividing by one of them
    /// perturbs a price by about one part in 10^27.
    /// </remarks>
    public const int Precision = 12;

    private OutcomeLabelDefinition(
        string key,
        CalculationVersion version,
        ForwardHorizon horizon,
        OutcomeReturnKind returnKind,
        StartPriceRule startRule,
        MissingPricePolicy missingPrices,
        UnresolvedActionPolicy unresolvedActions,
        string statement)
    {
        Key = key;
        Version = version;
        Horizon = horizon;
        ReturnKind = returnKind;
        StartRule = startRule;
        MissingPrices = missingPrices;
        UnresolvedActions = unresolvedActions;
        Statement = statement;
    }

    public string Key { get; }

    public CalculationVersion Version { get; }

    public ForwardHorizon Horizon { get; }

    public OutcomeReturnKind ReturnKind { get; }

    public StartPriceRule StartRule { get; }

    public MissingPricePolicy MissingPrices { get; }

    public UnresolvedActionPolicy UnresolvedActions { get; }

    /// <summary>What the label measures and what it explicitly does not, in words.</summary>
    public string Statement { get; }

    /// <summary>The split-adjustment rule this label defers to, never reimplements.</summary>
    public static string SplitRuleId => SplitAdjustmentPlan.RuleId;

    public static string SplitRuleVersion => SplitAdjustmentPlan.RuleVersion;

    /// <summary>The unexplained-move tolerance the price path is checked against.</summary>
    public static decimal MaxUnexplainedMove => SplitAdjustment.DefaultMaxUnexplainedMove;

    public static OutcomeLabelDefinition Create(
        ForwardHorizon horizon,
        OutcomeReturnKind returnKind,
        StartPriceRule startRule,
        MissingPricePolicy missingPrices,
        UnresolvedActionPolicy unresolvedActions)
    {
        ArgumentNullException.ThrowIfNull(horizon);

        if (horizon.Sessions <= 0)
        {
            throw new DomainValidationException(
                nameof(horizon), "A forward horizon must span at least one session.");
        }

        Require(returnKind, OutcomeReturnKind.SplitAdjustedPriceOnly, nameof(returnKind));
        Require(startRule, StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff, nameof(startRule));
        Require(missingPrices, MissingPricePolicy.RefuseAndReport, nameof(missingPrices));
        Require(unresolvedActions, UnresolvedActionPolicy.RefuseWindow, nameof(unresolvedActions));

        return new OutcomeLabelDefinition(
            "research.outcome.split-safe-forward-price-return",
            CalculationVersion.Create(1, 0),
            horizon,
            returnKind,
            startRule,
            missingPrices,
            unresolvedActions,
            "The split-adjusted change in the quoted close over a fixed number of forward trading "
            + $"sessions, opening at the first session published strictly after the knowledge "
            + "cutoff. A PRICE return: it excludes dividends and every other cash distribution, so "
            + "it is not a total shareholder return and must never be reported as one. It is an "
            + "observed historical outcome, not an expected return and not a claim about any "
            + "future period.");
    }

    /// <summary>The two labels this build evaluates, one per pre-registered horizon.</summary>
    public static IReadOnlyList<OutcomeLabelDefinition> PreRegistered { get; } =
        ForwardHorizon.PreRegistered
            .Select(horizon => Create(
                horizon,
                OutcomeReturnKind.SplitAdjustedPriceOnly,
                StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff,
                MissingPricePolicy.RefuseAndReport,
                UnresolvedActionPolicy.RefuseWindow))
            .ToList();

    public IReadOnlyList<string> Canonical() =>
    [
        $"label={Key}",
        $"version={Version}",
        $"horizon={Horizon.Canonical()}",
        $"return-kind={ReturnKind}",
        $"start-rule={StartRule}",
        $"missing-prices={MissingPrices}",
        $"unresolved-actions={UnresolvedActions}",
        $"split-rule={SplitRuleId}@{SplitRuleVersion}",
        $"max-unexplained-move={FeatureNumericPolicy.Canonical(MaxUnexplainedMove)}",
        $"precision={Precision.ToString(CultureInfo.InvariantCulture)}",
        $"statement={Statement}",
    ];

    /// <summary>The semantic identity of the whole outcome rule.</summary>
    public string Digest() => ResearchDigest.Of("int1d-outcome-label@1", Canonical());

    public override string ToString() => $"{Key} {Version} ({Horizon})";

    private static void Require<T>(T declared, T permitted, string parameter)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(declared))
        {
            throw new DomainValidationException(parameter, $"'{declared}' is not a {typeof(T).Name}.");
        }

        if (!declared.Equals(permitted))
        {
            throw new DomainRuleViolationException(
                $"OutcomeLabelDefinition.{typeof(T).Name}NotPermitted",
                $"'{declared}' is nameable so that its absence is visible, but this build permits "
                + $"only {permitted}.");
        }
    }
}
