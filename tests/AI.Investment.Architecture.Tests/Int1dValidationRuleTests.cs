using System.Reflection;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.Research.Validation;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// INT-1D's rules: the predictor cannot see the future, and the future cannot change the predictor.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The purity guards are inherited.</strong> <see cref="Int1aResearchRuleTests"/> matches
/// the research namespace by prefix, so <c>Domain.Research.Validation</c> is already covered by
/// its bans on databases, clocks, HTTP clients, providers and models. What is added here is the
/// one rule this stage introduces: a structural barrier between the layer that builds a score and
/// the layer that measures what happened next.
/// </para>
/// <para>
/// <strong>Corporate actions are the exception, and deliberately so.</strong> INT-1A forbids the
/// research namespace from consuming them, because a split-sensitive feature computed without
/// them is wrong by the split ratio. The outcome labeller is the opposite case: it consumes them
/// precisely so it can refuse a window it cannot adjust. That exception is narrowed to the
/// validation namespace and asserted, so it cannot leak back into feature or ranking code.
/// </para>
/// </remarks>
public sealed class Int1dValidationRuleTests
{
    internal const string ValidationNamespace = "AI.Investment.Domain.Research.Validation";

    private static List<Type> ValidationTypes() => Int1aResearchRuleTests.ResearchTypes()
        .Where(type => string.Equals(type.Namespace, ValidationNamespace, StringComparison.Ordinal))
        .ToList();

    private static List<Type> PredictorTypes() => Int1aResearchRuleTests.ResearchTypes()
        .Where(type => type.Namespace is "AI.Investment.Domain.Research.Features"
            or "AI.Investment.Domain.Research.Ranking"
            or "AI.Investment.Domain.Research")
        .ToList();

    // ---- the leakage barrier ------------------------------------------------------------------

    /// <summary>
    /// Nothing that builds a score can name anything that measures an outcome.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The structural half of the point-in-time contract. A feature, a score definition, a
    /// ranking engine or a confidence classifier that could reach an
    /// <see cref="OutcomeLabelResult"/> would be one edit away from conditioning a predictor on
    /// the thing it is meant to predict - and a backtest built on it would look excellent for
    /// exactly as long as nobody checked.
    /// </para>
    /// <para>
    /// Asserted by reflection over real members, so a forward return reached through a generic
    /// argument or a private field cannot slip past.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_predictor_type_can_reach_a_forward_outcome()
    {
        var validation = ValidationTypes().ToHashSet();

        var offenders = PredictorTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => validation.Contains(x.referenced))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A type that builds the score reached a type that measures the outcome. The ranking "
            + "must be a completed value before any future price is visible to anything. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// The join happens only after both halves are finished values.
    /// </summary>
    /// <remarks>
    /// <see cref="SealedRankingWithOutcomes"/> is the single place a rank and a return meet, and
    /// it can only be constructed from a completed <see cref="ResearchRanking"/> and a completed
    /// set of labels. There is no partially-built object either side could mutate while the other
    /// was still being computed.
    /// </remarks>
    [Fact]
    public void A_rank_and_a_return_can_only_meet_after_both_are_sealed()
    {
        var parameters = typeof(SealedRankingWithOutcomes)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .ToList();

        Assert.Contains(parameters, parameter => parameter.ParameterType == typeof(ResearchRanking));

        // And the ranking engine's own entry point cannot be handed one: its only inputs are a
        // feature run and a denominator.
        var rank = typeof(ResearchRankingEngine)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(method => method.ReturnType == typeof(ResearchRanking));

        Assert.All(
            rank.GetParameters(),
            parameter => Assert.NotEqual(ValidationNamespace, parameter.ParameterType.Namespace));

        Assert.Equal(2, rank.GetParameters().Length);
    }

    /// <summary>The validation engine consumes rankings and cannot build or alter one.</summary>
    /// <remarks>
    /// If a poor result could be improved from inside the engine that measured it, the measurement
    /// would not be evidence of anything. The engine names no feature, no score definition and no
    /// weight.
    /// </remarks>
    [Fact]
    public void The_validation_engine_cannot_build_or_alter_a_score()
    {
        var banned = new[]
        {
            typeof(ResearchScoreDefinition), typeof(ResearchScoreComponent),
            typeof(FeatureEngine), typeof(FeatureDefinition), typeof(ResearchRankingEngine),
        };

        var offenders = Int1aResearchRuleTests.Referenced(typeof(HistoricalValidationEngine))
            .Where(referenced => banned.Contains(referenced))
            .Select(referenced => referenced.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    // ---- corporate actions: consumed here, and only here ----------------------------------------

    /// <summary>
    /// The outcome labeller may read corporate actions. Nothing that builds a score may.
    /// </summary>
    /// <remarks>
    /// The narrow exception to INT-1A's ban, stated in one place. The labeller reads splits in
    /// order to <em>refuse</em> a window it cannot adjust, which is the opposite of the failure
    /// INT-1A's rule prevents.
    /// </remarks>
    [Fact]
    public void Only_the_outcome_labeller_consumes_corporate_actions()
    {
        const string corporateActions = "AI.Investment.Domain.CorporateActions";

        var consumers = ValidationTypes()
            // Compiler-generated closures carry their enclosing method's captures and are named
            // after nothing a reviewer would recognise, so the assertion is over written types.
            .Where(type => !type.Name.StartsWith('<'))
            .Where(type => Int1aResearchRuleTests.Referenced(type)
                .Any(referenced => string.Equals(referenced.Namespace, corporateActions, StringComparison.Ordinal)))
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        // Exactly one type. The labeller reads splits so it can refuse a window it cannot adjust;
        // the label definition only names the rule and its version, which is a string.
        Assert.Equal<string>(["ForwardPriceLabeller"], consumers);

        // And nothing in the predictor half touches them, which is INT-1A's rule still holding.
        var predictorOffenders = PredictorTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => string.Equals(x.referenced.Namespace, corporateActions, StringComparison.Ordinal))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .ToList();

        Assert.True(predictorOffenders.Count == 0, "Found: " + string.Join(", ", predictorOffenders));
    }

    /// <summary>The split arithmetic is deferred, never reimplemented.</summary>
    /// <remarks>
    /// A second formula for what a split does to a price is a second opinion, and the two would
    /// disagree eventually. The label names the rule and its version and calls the existing
    /// adjuster.
    /// </remarks>
    [Fact]
    public void The_label_defers_to_the_existing_split_adjustment_rule()
    {
        Assert.Equal(SplitAdjustmentPlan.RuleId, OutcomeLabelDefinition.SplitRuleId);
        Assert.Equal(SplitAdjustmentPlan.RuleVersion, OutcomeLabelDefinition.SplitRuleVersion);

        Assert.Contains(
            OutcomeLabelDefinition.PreRegistered[0].Canonical(),
            line => line == $"split-rule={SplitAdjustmentPlan.RuleId}@{SplitAdjustmentPlan.RuleVersion}");
    }

    // ---- what a label refuses to be ---------------------------------------------------------------

    /// <summary>A raw-close return and a total return are nameable, and neither is permitted.</summary>
    [Fact]
    public void Only_a_split_adjusted_price_only_return_may_be_computed()
    {
        Assert.Contains(OutcomeReturnKind.RawCloseOnly, Enum.GetValues<OutcomeReturnKind>());
        Assert.Contains(OutcomeReturnKind.TotalShareholderReturn, Enum.GetValues<OutcomeReturnKind>());

        Assert.All(
            OutcomeLabelDefinition.PreRegistered,
            label => Assert.Equal(OutcomeReturnKind.SplitAdjustedPriceOnly, label.ReturnKind));

        // And every shipped label says so in words a reader of the output will see.
        Assert.All(
            OutcomeLabelDefinition.PreRegistered,
            label =>
            {
                Assert.Contains("excludes dividends", label.Statement, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("not a total shareholder return", label.Statement, StringComparison.OrdinalIgnoreCase);
            });
    }

    /// <summary>Assuming no split occurred is nameable and refused.</summary>
    [Fact]
    public void A_window_with_an_unaccounted_split_cannot_be_assumed_safe()
    {
        Assert.Contains(UnresolvedActionPolicy.AssumeNoSplit, Enum.GetValues<UnresolvedActionPolicy>());

        Assert.All(
            OutcomeLabelDefinition.PreRegistered,
            label => Assert.Equal(UnresolvedActionPolicy.RefuseWindow, label.UnresolvedActions));
    }

    /// <summary>A missing price is never a zero return.</summary>
    [Fact]
    public void A_missing_price_cannot_become_a_flat_window()
    {
        Assert.Contains(MissingPricePolicy.SubstituteZeroReturn, Enum.GetValues<MissingPricePolicy>());
        Assert.Contains(MissingPricePolicy.CarryForward, Enum.GetValues<MissingPricePolicy>());

        Assert.All(
            OutcomeLabelDefinition.PreRegistered,
            label => Assert.Equal(MissingPricePolicy.RefuseAndReport, label.MissingPrices));

        // Structurally: the return is nullable and there is no factory taking a bare number.
        var forwardReturn = typeof(OutcomeLabelResult)
            .GetProperty(nameof(OutcomeLabelResult.ForwardReturn))!;

        Assert.Equal(typeof(decimal?), forwardReturn.PropertyType);
        Assert.Null(forwardReturn.SetMethod);

        Assert.Empty(typeof(OutcomeLabelResult).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
    }

    /// <summary>The window opens after the cutoff, and the alternative is nameable and refused.</summary>
    [Fact]
    public void The_window_cannot_open_on_a_price_the_cutoff_had_already_seen()
    {
        Assert.Contains(StartPriceRule.LastCloseKnowableAtCutoff, Enum.GetValues<StartPriceRule>());

        Assert.All(
            OutcomeLabelDefinition.PreRegistered,
            label => Assert.Equal(
                StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff, label.StartRule));
    }

    // ---- pre-registration -------------------------------------------------------------------------

    /// <summary>Exactly two horizons ship, and they are the pre-registered ones.</summary>
    /// <remarks>
    /// A horizon added after the outcomes were seen would be the outcome selecting its own test.
    /// Two is what was registered and two is what exists.
    /// </remarks>
    [Fact]
    public void The_horizons_are_the_two_that_were_pre_registered()
    {
        Assert.Equal<int>([20, 60], ForwardHorizon.PreRegistered.Select(h => h.Sessions).ToList());
        Assert.Equal(2, OutcomeLabelDefinition.PreRegistered.Count);

        // And changing one moves the label's identity, so a silently different horizon cannot
        // claim to be the same measurement.
        Assert.NotEqual(
            OutcomeLabelDefinition.PreRegistered[0].Digest(),
            OutcomeLabelDefinition.PreRegistered[1].Digest());
    }

    /// <summary>The partition shares are constants, fixed before any outcome existed.</summary>
    [Fact]
    public void The_chronological_partition_shares_are_fixed()
    {
        Assert.Equal(0.60m, BacktestSchedule.DevelopmentShare);
        Assert.Equal(0.20m, BacktestSchedule.ValidationShare);

        Assert.Contains("last calendar day", BacktestSchedule.CalendarRule, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No trading calendar", BacktestSchedule.CalendarRule, StringComparison.OrdinalIgnoreCase);
    }

    // ---- no capital, no execution, no recommendation --------------------------------------------------

    /// <summary>
    /// Nothing in the validation layer simulates a portfolio or an order.
    /// </summary>
    /// <remarks>
    /// This stage measures association between a rank and what followed it. Position sizes,
    /// rebalancing, costs, slippage and drawdown belong to a stage that has predictive evidence to
    /// justify them, and naming any of them here would be the first step to reporting one.
    /// </remarks>
    [Fact]
    public void The_validation_layer_simulates_no_capital_and_produces_no_order()
    {
        var banned = new[]
        {
            "Portfolio", "Position", "Order", "Trade", "Buy", "Sell", "Capital", "Allocation",
            "Slippage", "Commission", "Cost", "Drawdown", "Leverage", "StopLoss", "TakeProfit",
            "Pnl", "Profit", "Equity",
        };

        var names = ValidationTypes()
            .SelectMany(type => type
                .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}")
                .Append(type.Name))
            .Concat(ValidationTypes()
                .Where(type => type.IsEnum)
                .SelectMany(type => Enum.GetNames(type).Select(name => $"{type.Name}.{name}")))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var offenders = names
            .Where(name => banned.Any(word => name.Split('.').Last().Contains(word, StringComparison.Ordinal)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "INT-1D validates rank/outcome association only. Found: " + string.Join(", ", offenders));
    }

    /// <summary>Nothing a validation hashes can be a surrogate key or an execution instant.</summary>
    [Fact]
    public void No_validation_type_binds_a_surrogate_key_or_an_execution_instant()
    {
        var banned = new[] { "Guid", "ClaimId", "ObservationId", "RunId", "CorrelationId", "IClock" };

        var offenders = ValidationTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => string.Equals(x.referenced.Name, name, StringComparison.Ordinal)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    /// <summary>The validation layer is in the research bounded context, not a delivery project.</summary>
    [Fact]
    public void The_validation_layer_is_where_the_architecture_placed_it()
    {
        Assert.NotEmpty(ValidationTypes());

        Assert.All(
            new[]
            {
                typeof(OutcomeLabelDefinition), typeof(ForwardPriceLabeller), typeof(BacktestSchedule),
                typeof(CrossSectionalEvaluation), typeof(HistoricalValidationEngine),
                typeof(HistoricalValidationResult), typeof(OutcomeCoverageBiasAssessment),
            },
            type => Assert.Equal(ValidationNamespace, type.Namespace));

        Assert.All(
            new[] { typeof(ForwardPriceLabeller), typeof(HistoricalValidationEngine) },
            type => Assert.Equal("AI.Investment.Domain", type.Assembly.GetName().Name));
    }
}
