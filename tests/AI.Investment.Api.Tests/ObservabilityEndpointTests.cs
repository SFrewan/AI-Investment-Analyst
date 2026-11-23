using System.Net;
using System.Text.Json;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DASHBOARD-OPS-1: the observability query API, through the real host.
/// </summary>
/// <remarks>
/// Unlike the portfolio routes these answer 200 without a database: the status is composed from the sealed
/// baseline, the paper and risk sources answer "not configured", and the kill switch - whose store the test
/// host cannot reach - reads as Unknown, which is engaged. So these tests assert the actual body, not merely
/// "not refused".
/// </remarks>
public sealed class ObservabilityEndpointTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public ObservabilityEndpointTests(ApiFactory factory) => _factory = factory;

    public static TheoryData<string> Routes() => new() { "/api/observability/status", "/api/observability/risk", "/api/observability/paper" };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task An_anonymous_caller_is_refused(string route)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task An_operator_without_the_read_privilege_is_refused(string route)
    {
        using var client = _factory.CreateOperatorClient(ApiFactory.ObserverKey);
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>U: no write verb is routed. Each answers 405, not a handler.</summary>
    [Theory]
    [MemberData(nameof(Routes))]
    public async Task U_no_write_verb_is_accepted(string route)
    {
        using var client = _factory.CreateOperatorClient(ApiFactory.OperatorKey);

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, new Uri(route, UriKind.Relative)) { Content = new StringContent("{}") };
            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        }
    }

    [Fact]
    public async Task The_status_is_blocked_disabled_and_never_ready_to_trade()
    {
        using var body = await ReadAsync("/api/observability/status");
        var root = body.RootElement;

        Assert.Equal("Disabled", root.GetProperty("executionMode").GetString());
        Assert.Equal("Blocked", root.GetProperty("realSecurityPaperEligibility").GetString());
        Assert.Equal("Blocked", root.GetProperty("liveReadiness").GetString());
        Assert.Equal("PendingExternalReview", root.GetProperty("finalShariahExecutionEligibility").GetString());
        Assert.Equal("NotConfigured", root.GetProperty("paperPersistence").GetString());
        Assert.False(root.GetProperty("readyToTrade").GetBoolean());

        // The test host's kill-switch store is unreachable: Unknown, read as engaged, and listed as a blocker.
        Assert.Equal("Unknown", root.GetProperty("killSwitchState").GetString());

        var blockers = root.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).ToList();

        Assert.Contains("OwnershipShariahReviewPending", blockers);
        Assert.Contains("FinalShariahExecutionGateBlocked", blockers);
        Assert.Contains("RealSecurityPaperEligibilityBlocked", blockers);
        Assert.Contains("PaperPersistenceDeferred", blockers);
        Assert.Contains("StrategyCapValuesOwnerDecisionPending", blockers);
        Assert.Contains("ProjectContactDeploymentValuePending", blockers);
        Assert.DoesNotContain("PerStrategyCapIdentityPrerequisite", blockers);
        Assert.Contains("KillSwitchNotDisengaged", blockers);
    }

    [Fact]
    public async Task Paper_is_not_configured_and_risk_is_unavailable()
    {
        using var paper = await ReadAsync("/api/observability/paper");
        using var risk = await ReadAsync("/api/observability/risk");

        Assert.False(paper.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal("NotConfigured", paper.RootElement.GetProperty("persistenceState").GetString());
        Assert.Equal(0, paper.RootElement.GetProperty("orders").GetArrayLength());
        Assert.Equal(0, paper.RootElement.GetProperty("fills").GetArrayLength());

        Assert.Equal("Unavailable", risk.RootElement.GetProperty("state").GetString());
        Assert.False(risk.RootElement.GetProperty("authorizesExecution").GetBoolean());
    }

    /// <summary>R at the wire: no served body carries the host's connection string, an operator key, or a contact.</summary>
    [Theory]
    [MemberData(nameof(Routes))]
    public async Task R_no_secret_reaches_a_served_body(string route)
    {
        using var client = _factory.CreateOperatorClient(ApiFactory.OperatorKey);
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        foreach (var forbidden in new[] { "Password=", "Username=", "Host=localhost", ApiFactory.OperatorKey, ApiFactory.OperatorId, "1593fd5dc308f076", "@" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task<JsonDocument> ReadAsync(string route)
    {
        using var client = _factory.CreateOperatorClient(ApiFactory.OperatorKey);
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
