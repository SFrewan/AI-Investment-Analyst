using System.Net;
using System.Text.Json;
using AI.Investment.Dashboard.Localization;
using AI.Investment.Dashboard.Pages;
using AI.Investment.Dashboard.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace AI.Investment.Dashboard.Tests;

/// <summary>
/// DASHBOARD-OPS-1: the operations pages render what the platform reported, never a green state it did not
/// report, and never a control. Failure injections H to Q are exercised here against fixtures.
/// </summary>
public sealed class OperationsDashboardTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly Guid SecurityA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid SecurityB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid Order1 = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Order2 = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTime T0 = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    // ---- fixtures ---------------------------------------------------------------------------------------

    /// <summary>The platform's current status, as OperationsObservatory answers it with the shipping sources.</summary>
    internal static OperationalStatusDto Status(string killSwitch = "Disengaged", string finalCode = "PendingExternalReview", bool finalEligible = false) => new(
        T0, "ResearchAndObservation", "Disabled", "NotConfigured", killSwitch, "Blocked", "Blocked", "Blocked", finalCode,
        "GreenAtLastSeal", "ReadyAnalysisOnly", "NoCriticalOrHigh", "None", "NotConfigured", ReadyToTrade: false,
        new ResearchOverviewDto(true, 400, 308, 282, "research.opportunity-score", "1.0", "ResearchOrderingUnvalidatedWeights",
            new DateTime(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc), 57, "SignalObservedNotValidated",
            ["ResearchOrderingNotRecommendation", "WeightsUnvalidated"], "artifacts/verify/int-1d-historical-ranking-validation.md"),
        new ShariahStatusDto(
            [
                new("BusinessActivity", "SealedResearchOnly", "owner-activity", null, null, null, "2cd8d039", "declarations/x.json"),
                new("Rule342", "ResearchPolicyResult", "TotalDebtV3", 794, 554, 728, "778e6430", "declarations/x.json"),
                new("Rule344", "ResearchPolicyResult", "Rule344V2", 0, 55, 4525, "241dd8e1", "declarations/x.json"),
                new("OwnershipNpiAuthority", "PendingQualifiedExternalReview", "package", null, null, null, "75d25e5a", "declarations/x.json"),
                new("FinalExecutionEligibility", finalCode == "PendingExternalReview" ? "Blocked" : finalCode, "FinalShariahExecutionEligibilityGate", null, null, null, string.Empty, "src"),
            ],
            finalEligible, finalCode, "BlockedFinalShariahExecutionEligibilityUnresolved"),
        new SystemHealthDto("GreenAtLastSeal", "REPRO-SEAL-1", [new("Rule344V2", "241dd8e1")], false, 0, 0, ["AngleSharp"],
            "dotnet list package --vulnerable --include-transitive", "400/350/108/109/102/5/0", "UnchangedAtLastVerification", "NotConfigured", "None",
            "RecordedBySealedStages", ["OwnershipShariahReviewPending"]),
        [
            new("MarketSnapshot", "NotConfigured", null, "none"),
            new("LatestResearchCutoff", "Recorded", new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc), "int-1d"),
            new("LastSemanticReplay", "RecordedAtSeal", null, "REPRO-SEAL-1"),
            new("LastRiskEvaluation", "NotConfigured", null, "RK-1"),
        ],
        [
            new("OwnershipShariahReviewPending", "d", "s"),
            new("FinalShariahExecutionGateBlocked", "d", "s"),
            new("RealSecurityPaperEligibilityBlocked", "d", "s"),
            new("PaperPersistenceDeferred", "d", "s"),
            new("StrategyCapValuesOwnerDecisionPending", "d", "s"),
            new("ProjectContactDeploymentValuePending", "d", "s"),
        ]);

    internal static PaperOperationsDto PaperNotConfigured(string killSwitch = "Disengaged") => new(
        T0, "NotConfigured", false, "Disabled", "NotConfigured", killSwitch, null, [], [], [], [],
        new PaperReconciliationDto("NotConfigured", false, 0, null, []), [], null, null);

    private static PaperOrderDto Order(Guid id, Guid security, string ticker, string state, decimal qty, decimal filled, string reconciliation, int fills) => new(
        id, Guid.NewGuid(), security, ticker, "Buy", qty, filled, qty - filled, "Market", null, "Day", state, T0,
        Guid.Parse("33333333-3333-4333-8333-333333333333"), Guid.Parse("44444444-4444-4444-8444-444444444444"), "Paper", "sha256:0123456789abcdef",
        reconciliation, fills, [new(1, "Created", "RiskAccepted", T0, "risk")]);

    private static PaperFillDto Fill(string fillId, Guid order, Guid security, decimal qty, int sequence) => new(
        fillId, order, security, "Buy", qty, null, 100.1m, "FixedBasisPointsSlippageV1(10bp)", 0m, "ZeroFeeSimulationV1", T0, sequence, "PaperFillPolicyV1", "digest");

    /// <summary>A configured book: one ticker on two securities, a legacy event, a two-fill order and an ambiguous order.</summary>
    internal static PaperOperationsDto PaperConfigured(bool duplicateFillRow = false) => new(
        T0, "InMemoryReadModel", true, "Paper", "Normal", "Disengaged",
        new PaperAccountDto("acct", "USD", 89990m, 0m, 10010m, 100000m, 0m, 0m, 0m, "Normal", true),
        [
            Order(Order1, SecurityA, "SAME", "Filled", 100m, 100m, "NotReconciled", 2),
            Order(Order2, SecurityB, "SAME", "ReconciliationRequired", 10m, 0m, "Ambiguous", 0),
        ],
        [
            new(SecurityA, "SAME", 100m, 100.1m, 10010m, 0m, null, "Resolved"),
            new(SecurityB, "SAME", 5m, 100m, 500m, 0m, null, "Resolved"),
        ],
        [new("SAME", "Acquired", 7m, T0, "IdentityUnresolved")],
        duplicateFillRow
            ? [Fill("fill-1", Order1, SecurityA, 40m, 1), Fill("fill-2", Order1, SecurityA, 60m, 2), Fill("fill-2", Order1, SecurityA, 60m, 2)]
            : [Fill("fill-1", Order1, SecurityA, 40m, 1), Fill("fill-2", Order1, SecurityA, 60m, 2)],
        new PaperReconciliationDto("ReconciliationRequired", true, 1, T0, [new("order:" + Order2, "Ambiguous"), new("cash", "Matched")]),
        [new(1, T0, "Funded", "acct", "cash=USD:100000")],
        "state-digest-0123456789abcdef", "audit-digest-0123456789abcdef");

    private static RiskPanelDto RiskAccepted() => new("Available", false,
    [
        new(Guid.Parse("55555555-5555-4555-8555-555555555555"), Guid.Parse("66666666-6666-4666-8666-666666666666"), SecurityA, T0, "Accepted",
            "rk-1-policy@1", "policy-digest-0123456789", "assessment-digest-0123456789", "input", "portfolio", "market",
            [
                new("MaxPositionSize", "Pass", 10010m, 50000m, "USD", "None"),
                new("MaxMarketDataAge", "Unknown", null, 300m, "seconds", "MissingMarketDataTime"),
            ],
            new RiskSizingDto("Analysis", "Sized", 499m, 49949.9m, "USD", "MaxPositionSize", "None")),
    ]);

    private static TestHost Host(Language? language = null)
    {
        var host = new TestHost();

        host.SignIn("ViewPortfolio");

        if (language is not null)
        {
            host.Localization.Set(language);
        }

        return host;
    }

    private static IRenderedFragment RenderPage(TestHost host, Type pageType) => host.Render(builder =>
    {
        builder.OpenComponent(0, pageType);
        builder.CloseComponent();
    });

    private static void Serve<T>(TestHost host, string path, T body) => host.Handler.When(path, JsonSerializer.Serialize(body, Web));

    private static string CodeOf(IRenderedFragment page, string panel, string code) =>
        page.Find($"[data-panel='{panel}'] [data-code='{code}']").ClassName ?? string.Empty;

    // ---- §2 status header ---------------------------------------------------------------------------------

    [Fact]
    public void Header_states_the_current_values_and_never_ready_to_trade()
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status());

        var page = host.RenderComponent<Overview>();
        var header = page.Find("[data-panel='status-header']");

        foreach (var code in new[] { "Disabled", "Blocked", "PendingExternalReview", "NotConfigured", "None", "GreenAtLastSeal" })
        {
            Assert.NotNull(header.QuerySelector($"[data-code='{code}']"));
        }

        Assert.Contains("bad", CodeOf(page, "status-header", "ReadyToTrade"), StringComparison.Ordinal);
        Assert.Contains(host.Localization["ops.readyToTradeNo"], header.TextContent, StringComparison.Ordinal);
        Assert.All(header.QuerySelectorAll("[data-code='Blocked'], [data-code='PendingExternalReview']"), chip => Assert.DoesNotContain("ok", chip.ClassName!.Split(' ')));
        Assert.DoesNotContain("ready to trade", page.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Every_current_blocker_is_visible()
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status());

        var page = host.RenderComponent<Overview>();

        foreach (var code in new[] { "OwnershipShariahReviewPending", "FinalShariahExecutionGateBlocked", "RealSecurityPaperEligibilityBlocked", "PaperPersistenceDeferred", "StrategyCapValuesOwnerDecisionPending", "ProjectContactDeploymentValuePending" })
        {
            var blocker = page.Find($"[data-blocker='{code}']");
            Assert.DoesNotContain("«", blocker.TextContent, StringComparison.Ordinal);
        }
    }

    // ---- H: Shari'ah ----------------------------------------------------------------------------------------

    [Fact]
    public void H_unresolved_shariah_is_never_shown_as_eligible()
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status());

        var page = host.RenderComponent<Shariah>();

        Assert.NotNull(page.Find("[data-panel='final-eligibility'] [data-code='PendingExternalReview']"));
        Assert.NotNull(page.Find("[data-dimension='FinalExecutionEligibility'] [data-code='Blocked']"));
        Assert.Empty(page.FindAll("[data-code='Eligible']"));
        Assert.NotNull(page.Find("[data-dimension='Rule344'] [data-code='ResearchPolicyResult']"));
        Assert.NotNull(page.Find("[data-dimension='OwnershipNpiAuthority'] [data-code='PendingQualifiedExternalReview']"));
        Assert.NotNull(page.Find("[data-dimension='BusinessActivity'] [data-code='SealedResearchOnly']"));

        foreach (var forbidden in new[] { "halal", "compliant", "investable" })
        {
            Assert.DoesNotContain(forbidden, page.Markup, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(false, "Eligible")]
    [InlineData(true, "Unknown")]
    [InlineData(false, "")]
    [InlineData(true, "Compliant")]
    public void H_a_contradictory_or_unknown_final_answer_renders_unresolved(bool eligible, string code)
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status(finalCode: code, finalEligible: eligible));

        var page = host.RenderComponent<Shariah>();

        Assert.NotNull(page.Find("[data-panel='final-eligibility'] [data-code='Unresolved']"));
        Assert.Empty(page.FindAll("[data-code='Eligible']"));
    }

    [Fact]
    public void H_arabic_shariah_page_makes_no_permissibility_claim()
    {
        using var host = Host(Language.Arabic);
        Serve(host, "api/observability/status", Status());

        var page = host.RenderComponent<Shariah>();

        Assert.Equal("rtl", page.Find("[data-page='shariah']").GetAttribute("dir"));
        Assert.DoesNotContain("حلال", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("متوافق", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("«", page.Markup, StringComparison.Ordinal);
    }

    // ---- I and N: risk ----------------------------------------------------------------------------------------

    [Fact]
    public void I_risk_acceptance_is_never_execution_approval()
    {
        using var host = Host();
        host.Handler.When("api/portfolio", Fixtures.EmptyPortfolio);
        Serve(host, "api/observability/risk", RiskAccepted());

        var page = host.RenderComponent<Risk>();
        var panel = page.Find("[data-panel='rk1']");

        Assert.Contains(host.Localization["risk.sizingDoesNotAuthorize"], panel.TextContent, StringComparison.Ordinal);
        Assert.Equal("Risk sizing does not authorize execution.", host.Localization["risk.sizingDoesNotAuthorize"]);
        Assert.Contains(host.Localization["code.Accepted"], panel.TextContent, StringComparison.Ordinal);
        Assert.NotNull(panel.QuerySelector("[data-sizing] [data-code='Analysis']"));
        Assert.DoesNotContain("approved", panel.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("executable quantity:", panel.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(panel.QuerySelectorAll("button, form, input"));
        Assert.DoesNotContain("ok", panel.QuerySelector("[data-code='Accepted']")!.ClassName!.Split(' '));
    }

    [Fact]
    public void N_an_unknown_limit_status_renders_not_evaluable_never_pass()
    {
        using var host = Host();
        host.Handler.When("api/portfolio", Fixtures.EmptyPortfolio);
        Serve(host, "api/observability/risk", RiskAccepted());

        var page = host.RenderComponent<Risk>();

        Assert.NotNull(page.Find("[data-limit='MaxMarketDataAge'] [data-code='NotEvaluable']"));
        Assert.Empty(page.FindAll("[data-limit='MaxMarketDataAge'] [data-code='Pass']"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.OK)]
    public void N_a_missing_risk_result_is_unavailable_not_pass(HttpStatusCode status)
    {
        using var host = Host();
        host.Handler.When("api/portfolio", Fixtures.EmptyPortfolio);

        if (status == HttpStatusCode.OK)
        {
            Serve(host, "api/observability/risk", new RiskPanelDto("Unavailable", false, []));
        }
        else
        {
            host.Handler.When("api/observability/risk", "{}", status);
        }

        var page = host.RenderComponent<Risk>();
        var panel = page.Find("[data-panel='rk1']");

        Assert.Empty(panel.QuerySelectorAll("[data-code='Pass'], .chip.ok"));
        Assert.NotNull(panel.QuerySelector("[data-code='Unavailable']"));
    }

    // ---- J, M, P, Q: paper ---------------------------------------------------------------------------------------

    [Fact]
    public void J_positions_are_keyed_by_security_id_and_never_merged_by_ticker()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperConfigured());

        var page = host.RenderComponent<Paper>();

        Assert.Equal(2, page.FindAll("[data-position]").Count);
        Assert.NotNull(page.Find($"[data-position='{SecurityA}']"));
        Assert.NotNull(page.Find($"[data-position='{SecurityB}']"));
        Assert.Contains(SecurityA.ToString(), page.Find($"[data-position='{SecurityA}']").TextContent, StringComparison.Ordinal);
        Assert.NotNull(page.Find("[data-unresolved='SAME'] [data-code='IdentityUnresolved']"));
    }

    [Fact]
    public void M_absent_paper_persistence_is_stated_and_no_history_is_shown()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperNotConfigured());

        var page = host.RenderComponent<Paper>();

        Assert.Contains(host.Localization["paper.notConfigured"], page.Markup, StringComparison.Ordinal);
        Assert.NotNull(page.Find("[data-state='NotConfigured']"));
        Assert.Empty(page.FindAll("[data-order], [data-fill], [data-position], table"));
        Assert.NotNull(page.Find("[data-panel='reconciliation'] [data-code='NotConfigured']"));
    }

    [Fact]
    public void P_an_ambiguous_order_shows_reconciliation_required()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperConfigured());

        var page = host.RenderComponent<Paper>();

        Assert.NotNull(page.Find($"[data-order='{Order2}'] [data-code='Ambiguous']"));
        Assert.NotNull(page.Find($"[data-order='{Order2}'] [data-code='ReconciliationRequired']"));
        Assert.NotNull(page.Find("[data-panel='reconciliation'] .panel-head [data-code='ReconciliationRequired']"));
        Assert.Empty(page.Find("[data-panel='reconciliation']").QuerySelectorAll("button, form"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Q_fills_are_rows_by_fill_id_and_nothing_is_summed(bool duplicateRow)
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperConfigured(duplicateRow));

        var page = host.RenderComponent<Paper>();
        var rows = page.FindAll($"[data-fill]");

        Assert.Equal(duplicateRow ? 3 : 2, rows.Count);
        Assert.Equal(2, rows.Select(r => r.GetAttribute("data-fill")).Distinct(StringComparer.Ordinal).Count());

        // The order's filled quantity is the platform's figure, not a client-side sum of the rows.
        var order = page.Find($"[data-order='{Order1}']");
        Assert.Contains(host.Localization.Number(100m, 4), order.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Localization.Number(160m, 4), order.TextContent, StringComparison.Ordinal);
        Assert.Contains(host.Localization["paper.notRecorded"], rows[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Order_lifecycle_shows_every_required_field_and_no_raw_idempotency_key()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperConfigured());

        var page = host.RenderComponent<Paper>();
        var row = page.Find($"[data-order='{Order1}']");

        Assert.Contains("sha256:0123456789abcdef", row.InnerHtml, StringComparison.Ordinal);
        Assert.Contains("33333333-3333-4333-8333-333333333333", row.InnerHtml, StringComparison.Ordinal);
        Assert.Contains("44444444-4444-4444-8444-444444444444", row.InnerHtml, StringComparison.Ordinal);
        Assert.NotNull(row.QuerySelector("[data-code='Paper']"));
        Assert.NotNull(page.Find($"[data-order-detail='{Order1}']"));
    }

    // ---- §11 account safety and kill switch ----------------------------------------------------------------------

    [Theory]
    [InlineData("Engaged")]
    [InlineData("Unknown")]
    public void An_active_kill_switch_is_high_visibility_and_has_no_control(string state)
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status(killSwitch: state));
        Serve(host, "api/observability/paper", PaperNotConfigured(state));

        var overview = host.RenderComponent<Overview>();
        var paper = host.RenderComponent<Paper>();

        foreach (var page in new IRenderedFragment[] { overview, paper })
        {
            var banner = page.Find("[data-panel='kill-switch']");
            Assert.Equal("alert", banner.GetAttribute("role"));
            Assert.Empty(banner.QuerySelectorAll("button, form, input, a"));
        }
    }

    [Theory]
    [InlineData("Normal")]
    [InlineData("NoNewPositions")]
    [InlineData("CloseOnly")]
    [InlineData("Killed")]
    [InlineData("NotConfigured")]
    public void Every_account_state_is_explained(string state)
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperNotConfigured() with { ExecutionAccountState = state });

        var page = host.RenderComponent<Paper>();
        var explanation = page.Find($"[data-explain='{state}']").TextContent;

        Assert.Equal(host.Localization[$"accountStateNote.{state}"], explanation);
        Assert.DoesNotContain("«", explanation, StringComparison.Ordinal);
    }

    // ---- K and L: shadow ---------------------------------------------------------------------------------------

    [Fact]
    public void K_L_the_shadow_page_renders_no_order_and_no_fill()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperConfigured());
        host.Handler.When("api/operations/shadow",
            """[{"shadowDecisionId":"77777777-7777-4777-8777-777777777777","cycleId":null,"proposalId":"66666666-6666-4666-8666-666666666666","capability":"Research","actionType":"Rank","riskTier":"Low","exposure":0,"currency":"USD","actualMode":"L3","actualOutcome":"Prepared","shadowMode":"L4","shadowOutcome":"WouldProceed","wouldHaveExecuted":true,"agreed":false,"recordedAtUtc":"2026-11-03T12:00:00Z"}]""");

        var page = host.RenderComponent<Shadow>();

        Assert.Single(page.FindAll("[data-shadow]"));
        Assert.Empty(page.FindAll("[data-order], [data-fill], [data-position]"));
        Assert.DoesNotContain(Order1.ToString(), page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("fill-1", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Handler.Requested, path => path.StartsWith("api/observability/paper", StringComparison.Ordinal));
        Assert.Equal("api/operations/shadow", Assert.Single(host.Handler.Requested));
    }

    // ---- O: freshness ------------------------------------------------------------------------------------------

    [Fact]
    public void O_a_stale_source_is_visibly_stale()
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status());
        Serve(host, "api/observability/risk", new RiskPanelDto("Unavailable", false, []));
        Serve(host, "api/observability/paper", PaperNotConfigured());
        host.Handler.When("api/data-plane/freshness",
            """[{"sourceId":"eodhd","name":"EODHD","cadence":"Daily","isActive":true,"state":"Overdue","ruleId":"r","lastRefreshedAtUtc":"2026-10-01T00:00:00Z","elapsedSeconds":100000,"needsRefresh":true}]""");

        var page = host.RenderComponent<Health>();
        var stale = page.Find("[data-freshness='eodhd'] [data-code='Overdue']");

        Assert.Contains("bad", stale.ClassName!, StringComparison.Ordinal);
        Assert.Equal(host.Localization["code.Overdue"], stale.TextContent);
        Assert.NotNull(page.Find("[data-freshness='MarketSnapshot'] [data-code='NotConfigured']"));
        Assert.All(host.Handler.Methods, m => Assert.Equal(HttpMethod.Get, m));
    }

    // ---- §22 error and empty states --------------------------------------------------------------------------

    public static TheoryData<Type> OperationsPages() => new() { typeof(Overview), typeof(Research), typeof(Shariah), typeof(Risk), typeof(Paper), typeof(Shadow), typeof(Health) };

    [Theory]
    [MemberData(nameof(OperationsPages))]
    public void Every_page_survives_every_failure_without_a_green_state(Type pageType)
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError, HttpStatusCode.OK })
        {
            using var host = Host();

            // OK with an empty object: a broken contract, which must not read as data.
            host.Handler.WhenAll(status);

            var page = RenderPage(host, pageType);

            Assert.Empty(page.FindAll(".chip.ok"));
        }
    }

    [Theory]
    [MemberData(nameof(OperationsPages))]
    public void Operations_pages_render_no_control_and_read_only_by_get(Type pageType)
    {
        using var host = Host();
        Serve(host, "api/observability/status", Status());
        Serve(host, "api/observability/risk", RiskAccepted());
        Serve(host, "api/observability/paper", PaperConfigured());
        host.Handler.When("api/portfolio", Fixtures.EmptyPortfolio);
        host.Handler.When("api/opportunities", Fixtures.NoOpportunities);
        host.Handler.When("api/operations/escalations", Fixtures.NoEscalations);
        host.Handler.When("api/data-plane/freshness", Fixtures.NoFreshness);
        host.Handler.When("api/operations/shadow", "[]");

        var page = RenderPage(host, pageType);

        Assert.Empty(page.FindAll("button, form, input, select, textarea"));
        Assert.NotEmpty(host.Handler.Requested);
        Assert.All(host.Handler.Methods, m => Assert.Equal(HttpMethod.Get, m));
        Assert.All(host.Handler.Hosts, h => Assert.Equal("platform.test", h));
        Assert.All(host.Handler.Requested, path => Assert.True(
            path.StartsWith("api/", StringComparison.Ordinal) || path.StartsWith("health/", StringComparison.Ordinal), path));
        Assert.DoesNotContain(host.Handler.Requested, path => path.StartsWith("api/operator/", StringComparison.Ordinal));
        Assert.DoesNotContain("«", page.Markup, StringComparison.Ordinal);
    }

    // ---- §17 bilingual foundation -------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(OperationsPages))]
    public void Operations_pages_render_in_arabic_right_to_left_with_no_missing_key(Type pageType)
    {
        using var host = Host(Language.Arabic);
        Serve(host, "api/observability/status", Status());
        Serve(host, "api/observability/risk", RiskAccepted());
        Serve(host, "api/observability/paper", PaperConfigured());
        host.Handler.When("api/portfolio", Fixtures.EmptyPortfolio);
        host.Handler.When("api/opportunities", Fixtures.NoOpportunities);
        host.Handler.When("api/operations/escalations", Fixtures.NoEscalations);
        host.Handler.When("api/data-plane/freshness", Fixtures.NoFreshness);
        host.Handler.When("api/operations/shadow", "[]");

        var page = RenderPage(host, pageType);

        Assert.DoesNotContain("«", page.Markup, StringComparison.Ordinal);

        if (pageType != typeof(Overview))
        {
            Assert.Equal("rtl", page.Find("[dir]").GetAttribute("dir"));
        }

        // Stored codes travel unchanged; only their labels are Arabic.
        Assert.All(page.FindAll("[data-code]"), chip => Assert.DoesNotContain(chip.GetAttribute("data-code")!, chip.TextContent, StringComparison.Ordinal));

        // Identifiers stay left-to-right inside Arabic text.
        Assert.All(page.FindAll("bdi"), id => Assert.Equal("ltr", id.GetAttribute("dir")));
    }

    [Fact]
    public void English_pages_are_left_to_right()
    {
        using var host = Host();
        Serve(host, "api/observability/paper", PaperNotConfigured());

        var page = host.RenderComponent<Paper>();

        Assert.Equal("ltr", page.Find("[data-page='paper']").GetAttribute("dir"));
    }

    [Fact]
    public void Every_platform_code_the_observatory_emits_has_a_label_in_both_languages()
    {
        var codes = new[]
        {
            "ResearchAndObservation", "Disabled", "Shadow", "Paper", "Live", "NotConfigured", "Unknown", "Normal", "NoNewPositions", "CloseOnly", "Killed",
            "Engaged", "Disengaged", "Blocked", "Unresolved", "PendingExternalReview", "GreenAtLastSeal", "ReadyAnalysisOnly", "NoCriticalOrHigh",
            "AttentionRequired", "None", "InMemoryReadModel", "ResearchOrderingUnvalidatedWeights", "SignalObservedNotValidated", "SealedResearchOnly",
            "ResearchPolicyResult", "PendingQualifiedExternalReview", "UnchangedAtLastVerification", "Recorded", "RecordedAtSeal", "NotRecorded", "Current",
            "Overdue", "NeverIngested", "NotScheduled", "Unavailable", "NoAssessmentsRecorded", "Available", "Accepted", "Refused", "NotEvaluable", "Pass",
            "Fail", "Sized", "Buy", "Sell", "Created", "RiskAccepted", "PolicyAccepted", "Submitted", "PartiallyFilled", "Filled", "Cancelled", "Rejected",
            "Expired", "Ambiguous", "ReconciliationRequired", "Matched", "MissingInternal", "MissingExternal", "QuantityMismatch", "CashMismatch",
            "NotReconciled", "Resolved", "IdentityUnresolved", "Reachable", "Persisted", "SchemaNotDeployed", "NoAccount", "TooLargeToProject", "ControlledPaperEnvironment", "Production", "Test", "Development", "Migration16Applied", "Migration16NotApplied", "NotChecked", "NotWired", "Enabled", "DeclaredControlledInstrumentsOnly",
        };

        foreach (var language in Language.All)
        {
            var l = new LocalizationState();
            l.Set(language);

            Assert.All(codes, code => Assert.DoesNotContain("«", l.Label("code", code), StringComparison.Ordinal));
        }
    }
}
