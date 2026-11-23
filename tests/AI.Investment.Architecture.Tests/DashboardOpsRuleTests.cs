using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Api.Controllers;
using AI.Investment.Api.Security;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Infrastructure.Execution;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DASHBOARD-OPS-1's server-side walls: the query facade and its controller read and cannot act, the views
/// they serve carry no domain object and no secret, and the sealed figures they report match the
/// declarations that seal them.
/// </summary>
public sealed partial class DashboardOpsRuleTests
{
    private const string Observability = "AI.Investment.Application.Observability";

    private static readonly Assembly ApplicationAssembly = typeof(OperationsObservatory).Assembly;

    private static readonly Assembly[] Shipping = [typeof(AI.Investment.Domain.Execution.PaperAccount).Assembly, ApplicationAssembly, typeof(SimulatedVenue).Assembly];

    private static string Describe(TestResult result) => "Found: " + string.Join(", ", result.FailingTypeNames ?? []);

    // ---- A, B, C, D, E, F, G, S, T, U at the server: the facade reads ------------------------------------------

    [Fact]
    public void The_observability_facade_reaches_no_command_venue_store_provider_or_network()
    {
        // A rule over an empty selection passes vacuously; this one must actually see the facade.
        Assert.Contains(typeof(OperationsObservatory), Types.InAssembly(ApplicationAssembly).That().ResideInNamespace(Observability).GetTypes());

        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace(Observability)
            .ShouldNot().HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO", "AI.Investment.Infrastructure",
                "AI.Investment.Application.Ingestion", "AI.Investment.Application.Ai",
                typeof(IActionGateway).FullName!, typeof(IUnitOfWork).FullName!, typeof(IWriteAuthorization).FullName!,
                typeof(IKillSwitchAdministration).FullName!, typeof(PaperExecutionService).FullName!, typeof(IPaperVenue).FullName!,
                typeof(IExecutionVenue).FullName!, typeof(OpportunityExecutor).FullName!)
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void The_observatory_holds_only_readers_and_exposes_only_reads()
    {
        // PAPER-HARDENING-1B: a second constructor adds only the bounded persisted paper reader; both take readers alone.
        var constructors = typeof(OperationsObservatory).GetConstructors().Select(c => c.GetParameters().Select(p => p.ParameterType).ToList()).OrderBy(p => p.Count).ToList();

        // PAPER-REAL-READINESS-1: a third adds only the readiness reader (strategy panel, eligibility breakdown).
        Assert.Equal(3, constructors.Count);
        Assert.Equal([typeof(IKillSwitch), typeof(IPaperExecutionStateSource), typeof(IRiskAssessmentSource), typeof(IClock), typeof(IRuntimeEnvironmentDescriptor)], constructors[0]);
        Assert.Equal([.. constructors[0], typeof(IPaperOperationsReadSource)], constructors[1]);
        Assert.Equal([.. constructors[1], typeof(IPaperReadinessSource)], constructors[2]);
        Assert.All(typeof(IPaperOperationsReadSource).GetMethods(), m => Assert.Matches(ReadMember(), m.Name));
        Assert.All(typeof(IPaperReadinessSource).GetMethods(), m => Assert.Matches(ReadMember(), m.Name));

        var methods = typeof(OperationsObservatory).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        // PAPER-HARDENING-1B: the two pure parsing helpers the bounded source shares are public; both only read their input.
        Assert.Equal(["Code", "KeyDigest", "OrderStatuses", "ParseReconciliation", "Project", "ReadEligibilityAsync", "ReadPaperAsync", "ReadRiskAsync", "ReadStatusAsync", "ReadStrategiesAsync"], methods);

        Assert.All(new[] { typeof(IPaperExecutionStateSource), typeof(IRiskAssessmentSource) }, source =>
            Assert.All(source.GetMethods(), m => Assert.Matches(ReadMember(), m.Name)));
    }

    /// <summary>
    /// Nothing in a shipping assembly fabricates paper state or risk results for the dashboard. PAPER-PERSISTENCE-1 adds
    /// exactly one persisted source of each, and neither can write: each reads, and reports the runtime mode (Disabled).
    /// </summary>
    [Fact]
    public async Task M_the_shipping_sources_are_the_defaults_and_the_persisted_readers()
    {
        static List<Type> Implementations(Type contract) => [.. Shipping.SelectMany(a => a.GetTypes()).Where(t => !t.IsAbstract && !t.IsInterface && contract.IsAssignableFrom(t)).OrderBy(t => t.Name, StringComparer.Ordinal)];

        Assert.Equal([typeof(AI.Investment.Infrastructure.Persistence.Paper.EfPaperExecutionStateSource), typeof(PaperExecutionStateNotConfigured)], Implementations(typeof(IPaperExecutionStateSource)));
        Assert.Equal([typeof(AI.Investment.Infrastructure.Persistence.Paper.EfRiskAssessmentSource), typeof(RiskAssessmentsNotRecorded)], Implementations(typeof(IRiskAssessmentSource)));
        Assert.Null((await new PaperExecutionStateNotConfigured().ReadAsync()).State);
        Assert.Equal(RiskRecordState.NotConfigured, (await new RiskAssessmentsNotRecorded().RecentAsync(1)).State);

        // The persisted readers call no write: neither SaveChanges, a store's SaveAsync/AppendAsync, nor Add.
        foreach (var file in new[] { "EfPaperSources.cs" })
        {
            var source = Read(Path.Combine("src", "AI.Investment.Infrastructure", "Persistence", "Paper", file));
            var readers = ReaderBodies().Matches(source).Select(m => m.Value).ToList();

            Assert.Equal(2, readers.Count);
            Assert.All(readers, body => Assert.DoesNotMatch(WriteCall(), body));
        }
    }

    [Fact]
    public void U_the_observability_controller_is_get_only_and_holds_only_the_facade()
    {
        var controller = typeof(ObservabilityController);

        Assert.Equal([typeof(OperationsObservatory)], controller.GetConstructors().Single().GetParameters().Select(p => p.ParameterType));
        Assert.Equal(OperatorPolicies.ViewPortfolio, controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

        var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        // PAPER-REAL-READINESS-1: strategies and eligibility, both GET.
        Assert.Equal(5, actions.Length);
        Assert.All(actions, action =>
        {
            var verbs = action.GetCustomAttributes<HttpMethodAttribute>(inherit: true).SelectMany(a => a.HttpMethods).ToList();

            Assert.Equal(["GET"], verbs);
        });
    }

    // ---- R: the served views carry no domain object and no secret ----------------------------------------------

    private static readonly HashSet<Type> Primitive =
    [
        typeof(string), typeof(bool), typeof(int), typeof(long), typeof(decimal), typeof(DateTime), typeof(Guid),
        typeof(int?), typeof(decimal?), typeof(DateTime?), typeof(long?),
    ];

    /// <summary>Every property type reachable from a view, or the violations it holds.</summary>
    internal static List<string> ViewViolations(Type root)
    {
        var violations = new List<string>();
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>([root]);

        while (pending.TryDequeue(out var type))
        {
            if (!seen.Add(type))
            {
                continue;
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var t = property.PropertyType;
                var element = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? t.GetGenericArguments()[0] : t;

                if (element == typeof(string) && SecretName().IsMatch(property.Name))
                {
                    violations.Add("secret-like " + type.Name + "." + property.Name);
                }

                if (Primitive.Contains(element))
                {
                    continue;
                }

                if (element.Namespace == root.Namespace && element.Name.EndsWith("View", StringComparison.Ordinal))
                {
                    pending.Enqueue(element);
                    continue;
                }

                violations.Add("non-view " + type.Name + "." + property.Name + " : " + element.FullName);
            }
        }

        return violations;
    }

    public static TheoryData<Type> ServedViews() => new() { typeof(OperationalStatusView), typeof(RiskPanelView), typeof(PaperOperationsView) };

    [Theory]
    [MemberData(nameof(ServedViews))]
    public void R_served_views_hold_only_primitives_and_no_secret(Type view)
    {
        Assert.Empty(ViewViolations(view));
    }

    // Injections for R: the same checker must catch a domain object and a secret.
    public sealed record InjectedSecretView(string ConnectionString, string ProviderApiKey, string OperatorEmail);

    public sealed record InjectedDomainView(AI.Investment.Domain.Execution.PaperAccount Account, AI.Investment.Domain.Risk.RiskAssessment Assessment);

    [Fact]
    public void R_injected_secrets_and_domain_objects_are_detected()
    {
        Assert.Equal(3, ViewViolations(typeof(InjectedSecretView)).Count(v => v.StartsWith("secret-like", StringComparison.Ordinal)));
        Assert.Equal(2, ViewViolations(typeof(InjectedDomainView)).Count(v => v.StartsWith("non-view", StringComparison.Ordinal)));
    }

    // ---- the sealed baseline matches the declarations that seal it ---------------------------------------------

    [Fact]
    public void The_sealed_baseline_matches_the_semantic_replay_declaration()
    {
        using var replay = Json(SealedObservabilityBaseline.SemanticReplayDeclaration);
        var root = replay.RootElement;
        var rule344 = root.GetProperty("Rule344");
        var v2 = rule344.GetProperty("V2");
        var debt = root.GetProperty("TotalDebt");
        var rule342 = debt.GetProperty("V3").GetProperty("Rule342");

        Assert.Equal(SealedObservabilityBaseline.MarketCapReceipt, root.GetProperty("MarketCap").GetProperty("ActualReceiptSha256").GetString());
        Assert.Equal(SealedObservabilityBaseline.DebtV1Result, debt.GetProperty("V1").GetProperty("ActualResultDigest").GetString());
        Assert.Equal(SealedObservabilityBaseline.DebtV2Result, debt.GetProperty("V2").GetProperty("ActualResultDigest").GetString());
        Assert.Equal(SealedObservabilityBaseline.DebtV3Result, debt.GetProperty("V3").GetProperty("ActualResultDigest").GetString());
        Assert.Equal(SealedObservabilityBaseline.Rule344V1Result, rule344.GetProperty("V1").GetProperty("ActualResultDigest").GetString());
        Assert.Equal(SealedObservabilityBaseline.Rule344V2Result, v2.GetProperty("ActualResultDigest").GetString());
        Assert.Equal(
            (SealedObservabilityBaseline.Rule344V2Pass, SealedObservabilityBaseline.Rule344V2Fail, SealedObservabilityBaseline.Rule344V2Refused),
            (v2.GetProperty("Pass").GetInt32(), v2.GetProperty("Fail").GetInt32(), v2.GetProperty("Refused").GetInt32()));
        Assert.Equal(
            (SealedObservabilityBaseline.Rule342Pass, SealedObservabilityBaseline.Rule342Fail, SealedObservabilityBaseline.Rule342Refused),
            (rule342.GetProperty("Pass").GetInt32(), rule342.GetProperty("Fail").GetInt32(), rule342.GetProperty("Refused").GetInt32()));
        Assert.Equal(SealedObservabilityBaseline.Rule344V3Created, rule344.GetProperty("V3Created").GetBoolean());
        Assert.Equal(SealedObservabilityBaseline.SemanticReplaySealedBy, root.GetProperty("Stage").GetString());
    }

    [Fact]
    public void The_sealed_baseline_matches_gate6_universe_shariah_and_score_sources()
    {
        Assert.Contains("\"Counts\": \"" + SealedObservabilityBaseline.Gate6Counts + "\"", Read(SealedObservabilityBaseline.Gate6Declaration), StringComparison.Ordinal);

        using var universe = Json("declarations/universe-sample400-2021-2026.json");
        Assert.Equal(SealedObservabilityBaseline.SealedUniverseMembers, universe.RootElement.GetProperty("Members").GetArrayLength());

        Assert.Contains(SealedObservabilityBaseline.ActivityInterpretationDigest, Read(SealedObservabilityBaseline.ActivityInterpretationDeclaration), StringComparison.Ordinal);
        Assert.Contains("\"OwnershipFamily\": \"ExternalQualifiedReviewRequired\"", Read(SealedObservabilityBaseline.ActivityInterpretationDeclaration), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), SealedObservabilityBaseline.OwnershipReviewPackageDeclaration)));
        Assert.Contains(SealedObservabilityBaseline.OwnershipReviewPackageDigest, Read("tests/AI.Investment.Api.Tests/NpiResidualHandoffTests.cs"), StringComparison.Ordinal);

        Assert.Equal("research.opportunity-score", ResearchScoreCatalogue.V1.Key);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative));

    private static JsonDocument Json(string relative) => JsonDocument.Parse(Read(relative));

    [GeneratedRegex(@"(?i)password|secret|token|apikey|api_key|connectionstring|credential|email|useragent|privatekey|bearer|contact")]
    private static partial Regex SecretName();

    // PAPER-HARDENING-1A: ConsistencyAsync is a read - the bounded risk projection consistency census; it repairs nothing.
    [GeneratedRegex(@"^(ReadAsync|RecentAsync|ConsistencyAsync|ReadStrategiesAsync|ReadFactsAsync|Equals|GetHashCode|GetType|ToString)$")]
    private static partial Regex ReadMember();

    /// <summary>The two reader classes, each from its declaration to the next class declaration or end of file.</summary>
    [GeneratedRegex(@"public sealed class Ef(PaperExecutionStateSource|RiskAssessmentSource)\b.*?(?=\n/// <summary>|\z)", RegexOptions.Singleline)]
    private static partial Regex ReaderBodies();

    [GeneratedRegex(@"SaveChanges|SaveAsync|AppendAsync|\.Add\(|\.Attach\(|\.Remove\(|ExecuteSql|ExecuteUpdate|ExecuteDelete")]
    private static partial Regex WriteCall();
}
