using System.Globalization;
using System.Net;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// PAPER-DEPLOY-REVIEW-1 §14 / I / J / K: the real API host against a migration-15 database and a migration-16 one.
/// On 15 it answers "schema not deployed" and creates nothing; on 16 it reads persisted paper and risk state, reports
/// Disabled, and writes no paper row. Neither start applies a migration. Disposable databases only.
/// </summary>
public sealed class PaperApplicationCompatibilityTests : IClassFixture<ApiFactory>
{
    private const string Fifteen = PaperDeploymentPreflight.ExpectedPriorMigration;

    private static readonly string? Base = Environment.GetEnvironmentVariable("AIINV_TEST_POSTGRES");

    private static readonly DateTime T0 = new(2026, 11, 3, 16, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private readonly ApiFactory _factory;

    public PaperApplicationCompatibilityTests(ApiFactory factory) => _factory = factory;

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    internal sealed class Clone : IAsyncDisposable
    {
        private Clone(string connectionString, string name)
        {
            ConnectionString = connectionString;
            Name = name;
        }

        public string ConnectionString { get; }

        public string Name { get; }

        public static async Task<Clone> CreateAsync(string? migration, string prefix = "pdr1")
        {
            var name = "ai_investment_" + prefix + "_" + Guid.NewGuid().ToString("N")[..12] + "_disposable";

            if (!PaperDeploymentPreflight.IsDisposableName(name))
            {
                throw new InvalidOperationException("refused: not a disposable clone");
            }

            await using (var connection = new NpgsqlConnection(Base))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
                await create.ExecuteNonQueryAsync();
            }

            var clone = new Clone(new NpgsqlConnectionStringBuilder(Base) { Database = name, Pooling = false }.ConnectionString, name);

            await using var context = clone.Context(new ScopedWriteAuthorization());
            await context.GetService<IMigrator>().MigrateAsync(migration);

            return clone;
        }

        public AppDbContext Context(IWriteAuthorization authorization) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options, authorization);

        public async Task<string> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);

            return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public async ValueTask DisposeAsync()
        {
            if (!PaperDeploymentPreflight.IsDisposableName(Name))
            {
                throw new InvalidOperationException("refused: not a disposable clone");
            }

            await using var connection = new NpgsqlConnection(Base);
            await connection.OpenAsync();
            // On Windows, DROP DATABASE waits for an immediate checkpoint, which first waits for any checkpoint already running.
        // Under full-suite load a scheduled checkpoint syncing thousands of files took 36 s, and the default 30 s client
        // timeout cancelled the drop (PAPER-HARDENING-1A, reproduced from the server log). Bounded, not unbounded: a drop
        // genuinely stuck for five minutes still fails.
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection) { CommandTimeout = 300 };
            await drop.ExecuteNonQueryAsync();
        }
    }

    private HttpClient Operator(Clone clone) => _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = clone.ConnectionString,
            [PaperPersistenceOptions.SectionName + ":" + nameof(PaperPersistenceOptions.ObservedAccountId)] = "pdr1-app",
        }))).CreateDefaultClientWithKey();

    private static async Task<JsonElement> GetAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static Task<string> PaperFootprintAsync(Clone clone) => clone.ScalarAsync(
        "SELECT (SELECT count(*) FROM \"__EFMigrationsHistory\")::text || '|' || " +
        "(SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND (table_name LIKE 'paper_%' OR table_name LIKE 'risk_%'))::text");

    /// <summary>I: the application on 15 expecting the paper source reports "schema not deployed", answers, and writes nothing.</summary>
    [SkippableFact]
    public async Task I_on_migration_fifteen_the_application_answers_schema_not_deployed_and_creates_nothing()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var clone = await Clone.CreateAsync(Fifteen);
        var before = await PaperFootprintAsync(clone);

        using var client = Operator(clone);

        var status = await GetAsync(client, "/api/observability/status");
        var paper = await GetAsync(client, "/api/observability/paper");
        var risk = await GetAsync(client, "/api/observability/risk");

        using (var health = await client.GetAsync(new Uri("/health/ready", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        Assert.Equal("SchemaNotDeployed", paper.GetProperty("persistenceState").GetString());
        Assert.False(paper.GetProperty("configured").GetBoolean());
        Assert.Equal("Unavailable", risk.GetProperty("state").GetString());
        Assert.Equal("Disabled", status.GetProperty("executionMode").GetString());
        Assert.Equal("Blocked", status.GetProperty("realSecurityPaperEligibility").GetString());

        Assert.Equal("15|0", before);
        Assert.Equal(before, await PaperFootprintAsync(clone));
    }

    private static async Task SeedPaperAsync(Clone clone)
    {
        var security = new SecurityId(Guid.Parse("5e5e5e5e-0000-0000-0000-000000000007"));
        var account = new PaperAccount("pdr1-app", Usd);
        account.Fund(M(10_000m), T0);

        var intent = OrderIntent.Create("pdr1-app", Guid.NewGuid(), security, "SYN7", RiskSide.Buy, 10m, PaperOrderType.Market, null, PaperTimeInForce.Day,
            T0, Guid.NewGuid(), Guid.NewGuid(), "k-app", ExecutionMode.Paper, OpportunityId.New());
        var order = account.Admit(intent, M(100.1m), false, T0).Order!;
        account.Submit(order, T0);
        var policy = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));
        account.ApplyAttempt(order, policy.Attempt(order, new PaperMarketSnapshot(security, M(100m), T0, 10m), T0), T0);

        var authorization = new ScopedWriteAuthorization();

        await using var db = clone.Context(authorization);

        // PAPER-REAL-READINESS-1: at migration 19 a paper row may carry only a registered SecurityId; the operator registers it.
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO paper_instruments (security_id, instrument_kind, master_security_id, display_symbol, registered_at_utc, registered_by) "
            + "VALUES ('5e5e5e5e-0000-0000-0000-000000000007', 'Synthetic', NULL, 'SYN7', now(), 'api-test fixture registration') ON CONFLICT DO NOTHING");

        using (authorization.Authorize(PolicyDecision.Execute(
            ActionProposal.Create(CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("test.paper-seed"), ActionTarget.Create("Test"),
                new Parameters(), ActionEconomics.NoFinancialEffect(), ProposedBy.Service("api-tests", "1.0"), Guid.NewGuid().ToString("n"), T0),
            "seed", ["test"], T0)))
        {
            Assert.Equal(PaperSaveOutcome.Saved, (await new EfPaperAccountStore(db).SaveAsync(account)).Outcome);
        }

        Assert.True(await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(
            new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), security, T0, RiskDecision.Accepted,
                [new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1001m, 50_000m, "USD", RiskReasonCode.None, "within")],
                "api@1", "p", "o", "m", "i"),
            null)));
    }

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "api compatibility seed";
    }

    /// <summary>J / K: on 16 the read sources are healthy, the mode is Disabled, and serving the dashboard writes no paper row.</summary>
    [SkippableFact]
    public async Task J_K_on_migration_sixteen_the_sources_read_persisted_state_and_nothing_writes()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var clone = await Clone.CreateAsync(null);
        await SeedPaperAsync(clone);

        const string Census = "SELECT (SELECT count(*) FROM \"__EFMigrationsHistory\")::text || '|' || (SELECT count(*) FROM paper_orders)::text || '|' || (SELECT count(*) FROM paper_fills)::text || '|' || " +
            "(SELECT count(*) FROM paper_audit_entries)::text || '|' || (SELECT count(*) FROM risk_assessments)::text || '|' || (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NOT NULL)::text";
        var before = await clone.ScalarAsync(Census);

        using var client = Operator(clone);

        var status = await GetAsync(client, "/api/observability/status");
        var paper = await GetAsync(client, "/api/observability/paper");
        var risk = await GetAsync(client, "/api/observability/risk");

        Assert.Equal("Persisted", paper.GetProperty("persistenceState").GetString());
        Assert.True(paper.GetProperty("configured").GetBoolean());
        Assert.Equal("Disabled", paper.GetProperty("executionMode").GetString());
        Assert.Equal(1, paper.GetProperty("orders").GetArrayLength());
        Assert.Equal(100m, paper.GetProperty("fills")[0].GetProperty("referencePrice").GetDecimal());
        Assert.Equal(100.1m, paper.GetProperty("fills")[0].GetProperty("fillPrice").GetDecimal());
        Assert.Equal("Available", risk.GetProperty("state").GetString());
        Assert.False(risk.GetProperty("authorizesExecution").GetBoolean());
        Assert.Equal("Disabled", status.GetProperty("executionMode").GetString());
        Assert.Equal("PendingExternalReview", status.GetProperty("finalShariahExecutionEligibility").GetString());
        Assert.False(status.GetProperty("readyToTrade").GetBoolean());

        // The clone is at the newest migration: PAPER-HARDENING-1B's 18 is the schema this build's sources read (16 + 17's
        // paper_reconciliations + 18's @2 columns, snapshots and anchors).
        // PAPER-REAL-READINESS-1: and 19 (the instrument registry and strategy columns).
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1: and 20 (the Security Master reference provenance and state).
        Assert.StartsWith("20|1|1|", before, StringComparison.Ordinal);
        Assert.Equal(before, await clone.ScalarAsync(Census));
    }
}

internal static class OperatorClientExtensions
{
    /// <summary>A client on a derived factory that presents the all-privilege operator key.</summary>
    public static HttpClient CreateDefaultClientWithKey(this Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();

        client.DefaultRequestHeaders.Add("X-Operator-Key", ApiFactory.OperatorKey);

        return client;
    }
}
