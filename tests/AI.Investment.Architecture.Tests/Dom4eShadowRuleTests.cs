using System.Reflection;
using AI.Investment.Domain.Coverage;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-4E §19 and §32: the shadow measures, and cannot become the thing it measures.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Hybrid was bit-identical to production, which is exactly why this is here.</strong> A
/// hybrid path that matches production today matches it because the 65 landed actions happen to agree
/// with the 65 stored quotients; it would go on matching while thirty known splits still have no
/// CorporateAction, and would keep matching if a later stage added actions that disagreed. An
/// equivalence measurement is not a licence to ship the path that produced it, so the rules that
/// prevent shipping it are strengthened at the moment the measurement comes out clean rather than
/// relaxed.
/// </para>
/// <para>
/// DOM-3C's <c>Gate6ShadowRuleTests</c> already keep the comparator out of every production assembly.
/// What DOM-4E adds is the other direction: Gate 6's own evaluator must not learn to read
/// CorporateActions, and the DOM-4E harness must not reach a provider, production, or a migration.
/// </para>
/// </remarks>
public sealed class Dom4eShadowRuleTests
{
    private const string ShadowHarness = "tests/AI.Investment.Api.Tests/Gate6Dom4eShadowTests.cs";

    private const string Comparator = "tests/AI.Investment.Api.Tests/Gate6ShadowModes.cs";

    private const string Scope = "tests/AI.Investment.Api.Tests/Gate6ShadowScope.cs";

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// Gate 6's production evaluator cannot see a CorporateAction.
    /// </summary>
    /// <remarks>
    /// The structural form of "no cutover": coverage evaluation and split adjustment are reachable
    /// from the corporate-action types, never the other way round. A member on either that named a
    /// <c>CorporateAction</c>, a <c>SplitAdjustmentPlan</c> or a <c>SplitAdjustmentFactor</c> would be
    /// the hybrid arriving without anybody deciding to ship it.
    /// </remarks>
    [Fact]
    public void Gate_six_coverage_cannot_consume_a_corporate_action()
    {
        string[] namespaces = ["AI.Investment.Domain.Coverage", "AI.Investment.Domain.Opportunities.Equity"];

        var offenders = typeof(CoverageEvaluation).Assembly.GetTypes()
            .Where(type => namespaces.Contains(type.Namespace, StringComparer.Ordinal))
            .SelectMany(type => type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(method => method
                    .GetParameters()
                    .Select(parameter => parameter.ParameterType)
                    .Append(method.ReturnType)
                    .Select(used => new { Type = type, Method = method, Used = used })))
            .Where(x => Names(x.Used).Any(name => name == "AI.Investment.Domain.CorporateActions"))
            .Select(x => $"{x.Type.Name}.{x.Method.Name}({x.Used.Name})")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Gate 6 judges the splits the store holds. An evaluator that could read CorporateActions is the cutover, "
            + "and the cutover needs its own stage - not a signature change. Found: " + string.Join(", ", offenders));
    }

    /// <summary>The DOM-4E harness reaches no provider, no production database and no migration.</summary>
    [Fact]
    public void The_shadow_harness_reaches_nothing_it_must_not()
    {
        var source = Source(ShadowHarness);

        foreach (var forbidden in new[]
        {
            "IDataProvider",
            "FetchAsync",
            "HttpClient",
            "AddInfrastructure",
            "Database=ai_investment;",
            "Providers:",
            "Migrate(",
            "MigrateAsync",
            "EnsureCreated",
            "AIINV_DESIGNTIME_DB",
            "AIINV_ALLOW_PRODUCTION_MIGRATIONS",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The target is chosen by the existing guard, never by a connection string the driver knows.
    /// </summary>
    /// <remarks>
    /// DOM-4G made the driver take a <c>Gate6ShadowScope</c>, so the variable names moved from the
    /// driver into the scope. The rule follows them rather than being deleted: the guard call stays in
    /// the driver, and the scope is where each stage binds its own pair of variables.
    /// </remarks>
    [Fact]
    public void The_shadow_target_goes_through_the_existing_guard()
    {
        var source = Source(ShadowHarness);

        Assert.Contains("Gate6ShadowTarget.RequireDisposableTarget", source, StringComparison.Ordinal);
        Assert.Contains("scope.ConnectionStringVariable", source, StringComparison.Ordinal);
        Assert.Contains("scope.GateVariable", source, StringComparison.Ordinal);

        var scope = Source(Scope);

        Assert.Contains("Gate6ShadowTarget.Dom4eConnectionStringVariable", scope, StringComparison.Ordinal);
        Assert.Contains("Gate6ShadowTarget.Dom4eGateVariable", scope, StringComparison.Ordinal);

        // DOM-4E has its own target so it can never share DOM-3C's, which holds a different landing.
        Assert.DoesNotContain("Gate6ShadowTarget.ConnectionStringVariable", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Gate6ShadowTarget.ConnectionStringVariable", scope, StringComparison.Ordinal);
    }

    /// <summary>
    /// The new path is point-in-time, and the comparison creates no evidence of its own.
    /// </summary>
    /// <remarks>
    /// Two specific hazards, named rather than assumed. A comparison that read the action rows
    /// directly would let a claim published after the evaluation instant decide the verdict; a
    /// comparison that appended anything would be measuring a database it had just changed.
    /// </remarks>
    [Fact]
    public void The_new_path_is_point_in_time_and_creates_nothing()
    {
        var source = Source(ShadowHarness);

        // The split evidence comes off the determination plan, at a stated instant.
        Assert.Contains("SplitAdjustmentPlan.Build", source, StringComparison.Ordinal);
        Assert.Contains("SplitAdjustmentDetermination.From", source, StringComparison.Ordinal);
        Assert.Contains("EvaluationInstant", source, StringComparison.Ordinal);

        // The comparison phase is bracketed by equality assertions on everything it could have written.
        foreach (var required in new[]
        {
            "Assert.Equal(companiesBefore, companiesAfter)",
            "Assert.Equal(securitiesBefore, securitiesAfter)",
            "Assert.Equal(identifiersBefore, identifiersAfter)",
            "Assert.Equal(listingsBefore, listingsAfter)",
            "Assert.Equal(persistedDeterminationsBefore, persistedDeterminationsAfter)",
            "Assert.Equal(scope.ExpectedLandings, actionsAfter)",
        })
        {
            Assert.Contains(required, source, StringComparison.Ordinal);
        }

        // A Fault[2] is never evidence for an action: the landing runs before any evaluation exists.
        Assert.True(
            source.IndexOf("var legacyResult = GateSixFaultTwoEvaluation.Evaluate", StringComparison.Ordinal)
                > source.IndexOf("Assert.Equal(scope.ExpectedLandings, landed)", StringComparison.Ordinal),
            "the landing must be complete before Gate 6 is evaluated, so no verdict can influence what was landed");
    }

    /// <summary>
    /// Identity precedence is by Security, with no ticker fallback anywhere in the comparator.
    /// </summary>
    [Fact]
    public void The_comparator_has_no_ticker_fallback()
    {
        var source = Source(Comparator);

        Assert.Contains("internal string IdentityKey", source, StringComparison.Ordinal);
        Assert.Contains("ComposeByIdentity", source, StringComparison.Ordinal);

        // IdentityKey throws rather than falling back, and the identity composition never reads Symbol
        // to decide whether an event applies - only to name it.
        Assert.Contains("throw new InvalidOperationException", source, StringComparison.Ordinal);

        var identity = source[source.IndexOf("ComposeByIdentity", StringComparison.Ordinal)..];

        Assert.DoesNotContain("a.Symbol, StringComparer.Ordinal)", identity, StringComparison.Ordinal);
        Assert.DoesNotContain("bySymbol", identity, StringComparison.Ordinal);
    }

    private static IEnumerable<string> Names(Type type)
    {
        if (type.Namespace is { } ns)
        {
            yield return ns;
        }

        foreach (var argument in type.IsGenericType ? type.GetGenericArguments() : [])
        {
            foreach (var name in Names(argument))
            {
                yield return name;
            }
        }
    }
}
