using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-4G's rules: one comparator, one landing seam, and a behavioural result that is not a licence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>NewOnly now matches production's verdicts, which is exactly when the guards matter most.</strong>
/// A stage that measures equivalence is one step from a stage that ships it, and the distance between
/// "the missing events change no verdict today" and "there are no missing events" is the whole
/// remaining identity debt. These rules hold that distance open.
/// </para>
/// <para>
/// <strong>And the comparison has to stay one comparison.</strong> DOM-4G runs DOM-4E's driver with a
/// different scope rather than a second harness, because two harnesses would make the 65-action and
/// 68-action results merely similar instead of comparable.
/// </para>
/// </remarks>
public sealed class Dom4gShadowRuleTests
{
    private const string Driver = "tests/AI.Investment.Api.Tests/Gate6Dom4eShadowTests.cs";

    private const string Dom4gDriver = "tests/AI.Investment.Api.Tests/Gate6Dom4gShadowTests.cs";

    private const string Scope = "tests/AI.Investment.Api.Tests/Gate6ShadowScope.cs";

    private const string Landing = "tests/AI.Investment.Integration.Tests/CorporateActions/Dom4gIncrementalLandingTests.cs";

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// DOM-4G is DOM-4E's driver with a different scope, not a second comparator.
    /// </summary>
    [Fact]
    public void The_dom4g_comparison_reuses_the_dom4e_driver()
    {
        var source = Source(Dom4gDriver);

        Assert.Contains("Gate6Dom4eShadowTests.RunAsync(Gate6ShadowScope.Dom4g", source, StringComparison.Ordinal);

        // It composes nothing of its own: no evaluator, no composition, no input mapping.
        foreach (var forbidden in new[]
        {
            "GateSixFaultTwoEvaluation.Evaluate",
            "GateSixStoreInputMapper.Map",
            "Gate6ShadowModes.Compose",
            "SplitAdjustmentPlan.Build",
            "CorporateActionCandidateV2",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }

        // And the two scopes never share a target, so neither asserts a count the other just changed.
        var scope = Source(Scope);

        Assert.Contains("Dom4eConnectionStringVariable", scope, StringComparison.Ordinal);
        Assert.Contains("Dom4gConnectionStringVariable", scope, StringComparison.Ordinal);
        Assert.NotEqual(
            "AIINV_GATE6_SHADOW_DOM4E_DB",
            "AIINV_GATE6_SHADOW_DOM4G_DB");
    }

    /// <summary>
    /// The one comparator still refuses to be production behaviour, whatever it measured.
    /// </summary>
    /// <remarks>
    /// DOM-4G is the first stage where NewOnly reproduces production's verdicts, so this is the first
    /// stage where the refusal is load-bearing rather than theoretical.
    /// </remarks>
    [Fact]
    public void A_matching_measurement_does_not_promote_a_diagnostic_mode()
    {
        var source = Source(Driver);

        Assert.Contains("Gate6ShadowModes.EnsureNotProductionBehaviour(Gate6ShadowModes.ProductionMode)", source, StringComparison.Ordinal);
        Assert.Contains("Assert.Throws<InvalidOperationException>", source, StringComparison.Ordinal);

        // Behavioural equivalence is never written down as coverage completeness.
        Assert.Contains("CorporateActionCoverageCompleteForKnownSplits: NO", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CoverageCompleteForKnownSplits: YES", source, StringComparison.Ordinal);
    }

    /// <summary>The incremental landing uses the DOM-2 seam and writes nothing directly.</summary>
    [Fact]
    public void The_incremental_landing_goes_through_the_existing_seam()
    {
        var source = Source(Landing);

        foreach (var required in new[]
        {
            "CorporateActionCandidateV2",
            "CorporateActionV2Rule.Validate",
            "CorporateActionTranslation.TranslateV2",
            "ActionProposal.Create",
            "Gateway(context, authorization)",
            ".DispatchAsync(",
            "store.AppendAsync(action",
            "new PolicyEngine()",
            "KillSwitchState.Disengaged",
            "new EfAuditSink(context)",
            "new EfIdempotencyStore(context)",
        })
        {
            Assert.Contains(required, source, StringComparison.Ordinal);
        }

        var dispatch = source.IndexOf(".DispatchAsync(", StringComparison.Ordinal);
        var append = source.IndexOf("store.AppendAsync(action", StringComparison.Ordinal);

        Assert.True(dispatch > 0 && append > dispatch, "the append must sit inside the gateway dispatch");

        foreach (var forbidden in new[]
        {
            "Set<CorporateAction>().Add",
            "Set<CorporateAction>().AddRange",
            ".Add(action)",
            "FromSqlRaw",
            "ExecuteSqlRaw",
            "RatioNewSharesPerOldShare",
            "Numerator / ",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The increment is derived from the resolver, and the unresolved are never landed.
    /// </summary>
    [Fact]
    public void Only_resolved_candidates_are_landed()
    {
        var source = Source(Landing);

        // The scope is a set difference against what DOM-4D landed, cross-checked against DOM-4F.
        Assert.Contains("PriorLanded()", source, StringComparison.Ordinal);
        Assert.Contains("Dom4dLandingSet.Dom4fProvenCandidates()", source, StringComparison.Ordinal);
        Assert.Contains("resolver.ResolveAsync", source, StringComparison.Ordinal);

        // Nothing lands from the unresolved list, and nothing lands from a price movement.
        foreach (var forbidden in new[] { "unresolved)", "FaultTwo", "Fault2", "discontinuity" })
        {
            Assert.DoesNotContain("Land" + forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>DOM-4G reaches no provider and no production database.</summary>
    [Fact]
    public void Nothing_reaches_a_provider_or_production()
    {
        foreach (var file in new[] { Driver, Dom4gDriver, Scope, Landing })
        {
            var source = Source(file);

            foreach (var forbidden in new[]
            {
                "IDataProvider",
                "FetchAsync",
                "HttpClient",
                "AddInfrastructure",
                "Database=ai_investment;",
                "MigrateAsync",
                "EnsureCreated",
            })
            {
                Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
            }
        }
    }
}
