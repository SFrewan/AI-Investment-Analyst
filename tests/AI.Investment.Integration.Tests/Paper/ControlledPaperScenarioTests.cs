using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Tests.PaperScenario;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-ENABLEMENT-1 in the full suite: the whole controlled synthetic scenario - three lifecycles, each a fresh
/// composition over the persisted state - against the migrated test database, through the real runtime, stores, policy
/// engine, RK-1, fill policy and simulated venue. Run twice from empty: the outcome is semantically identical.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class ControlledPaperScenarioTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ControlledPaperScenarioTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    internal static string DeclarationPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root not found."), "declarations", "deployment", "paper-enablement-1-controlled-paper.json");
    }

    /// <summary>The runtime composed by hand over the test database: everything real except the operator kill switch, which is a flag.</summary>
    private sealed class TestDatabaseHost(string connectionString) : IControlledPaperScenarioHost
    {
        private readonly ControlledPaperDeclaration _declaration = ControlledPaperDeclaration.Load(DeclarationPath());

        private bool _killSwitch;

        public async Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, authorization);

            var options = new ControlledPaperRuntimeOptions
            {
                Mode = Domain.Execution.ExecutionMode.Paper,
                AccountId = _declaration.AccountId,
                Currency = _declaration.Currency,
                InitialFunding = _declaration.InitialFunding,
                RiskPolicy = _declaration.RiskPolicy,
                FillPolicy = _declaration.FillPolicy,
            };

            var venue = new SimulatedVenue(Options.Create(new SimulatedVenueOptions { AmbiguousIdempotencyKeys = [ControlledPaperScenario.AmbiguousKey] }), new FixedClock());
            var runtime = new ControlledPaperRuntime(options, new EfPaperAccountStore(db), authorization, new PolicyEngine(),
                new Policy(() => _killSwitch), new Switch(() => _killSwitch), new ControlledPaperInstrumentEligibility(_declaration), venue, new ControlledPaperMarketData(_declaration));

            return await action(runtime);
        }

        public async Task<long> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);

            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public void SetKillSwitch(bool engaged) => _killSwitch = engaged;
    }

    private sealed class Policy(Func<bool> killed) : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(PolicyContext.Create(
            "ControlledPaperScenario", killed() ? KillSwitchState.Engaged : KillSwitchState.Disengaged,
            [CapabilityPolicy.Create(Capability.SimulatedExecution, enabled: true, RiskTier.Medium)]));
    }

    private sealed class Switch(Func<bool> killed) : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(killed() ? KillSwitchState.Engaged : KillSwitchState.Disengaged);
    }

    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow => new(2026, 11, 23, 14, 0, 0, DateTimeKind.Utc);
    }

    private async Task<ControlledPaperCheckpoint> RunAllAsync()
    {
        var host = new TestDatabaseHost(_fixture.ConnectionString!);
        ControlledPaperCheckpoint? checkpoint = null;

        for (var phase = 1; phase <= 3; phase++)
        {
            checkpoint = await ControlledPaperScenario.RunPhaseAsync(phase, host, checkpoint, _output.WriteLine);
            _output.WriteLine($"checkpoint P{phase}: sequence {checkpoint.Sequence} state {checkpoint.StateDigest} audit {checkpoint.AuditDigest} semantic {checkpoint.SemanticDigest}");
        }

        return checkpoint!;
    }

    [SkippableFact]
    public async Task The_controlled_synthetic_scenario_runs_across_three_lifecycles_and_replays_semantically_identically()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var first = await RunAllAsync();

        await _fixture.ResetAsync();
        var second = await RunAllAsync();

        Assert.Equal(first.StateDigest, second.StateDigest);
        Assert.Equal(first.SemanticDigest, second.SemanticDigest);
        Assert.Equal((first.Sequence, first.Cash, first.Fills, first.LedgerRows, first.PositionRows), (second.Sequence, second.Cash, second.Fills, second.LedgerRows, second.PositionRows));
        Assert.Equal(94_379.503m, first.Cash);
    }

    [SkippableFact]
    public async Task Outside_paper_mode_the_runtime_writes_nothing_at_all()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).Options, authorization);
        var declaration = ControlledPaperDeclaration.Load(DeclarationPath());

        // The composition every non-paper host gets: Disabled, the blocking gate, no market data.
        var runtime = new ControlledPaperRuntime(new ControlledPaperRuntimeOptions(), new EfPaperAccountStore(db), authorization, new PolicyEngine(),
            new Policy(() => false), new Switch(() => false), new Domain.Execution.FinalShariahExecutionEligibilityGate(),
            new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), new FixedClock()), new NoControlledPaperMarketData());

        Assert.Equal(Domain.Execution.PaperRefusalCode.ExecutionDisabled, (await runtime.BootstrapAsync(new DateTime(2026, 11, 23, 14, 0, 0, DateTimeKind.Utc))).Refusal);
        Assert.Equal(Domain.Execution.PaperRefusalCode.ExecutionDisabled, (await runtime.SubmitAsync(new ControlledPaperOrderCommand("k", ControlledPaperScenario.Cpa, "CPA",
            Domain.Risk.RiskSide.Buy, 1m, 1, new DateTime(2026, 11, 23, 14, 1, 0, DateTimeKind.Utc)))).Refusal);
        Assert.Equal(0L, await new TestDatabaseHost(_fixture.ConnectionString!).ScalarAsync("SELECT (SELECT count(*) FROM paper_accounts) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM risk_assessments)"));
        _ = declaration;
    }
}

/// <summary>
/// PAPER-ENABLEMENT-1 §5: every real security - every SecurityId in Production's security master, read in a read-only
/// session - is blocked by the controlled-paper eligibility source exactly as by the final Shari'ah gate, and none carries a
/// reserved controlled-paper identity. Gated on <c>AIINV_PRODUCTION_READONLY_DB</c>; reads only.
/// </summary>
public sealed class ControlledPaperRealSecurityWallTests
{
    private static readonly string? Production = Environment.GetEnvironmentVariable("AIINV_PRODUCTION_READONLY_DB");

    [SkippableFact]
    public async Task Every_real_security_in_the_production_master_is_refused_even_with_the_paper_writer_enabled()
    {
        Skip.If(string.IsNullOrWhiteSpace(Production), "AIINV_PRODUCTION_READONLY_DB is not set");

        var target = new NpgsqlConnectionStringBuilder(Production);
        Assert.Equal(("ai_investment", 5432), (target.Database, target.Port));
        Assert.Contains("default_transaction_read_only=on", target.Options ?? string.Empty, StringComparison.Ordinal);

        var ids = new List<Domain.Securities.SecurityId>();

        await using (var connection = new NpgsqlConnection(Production))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT id FROM securities ORDER BY id", connection);
            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                ids.Add(new Domain.Securities.SecurityId(reader.GetGuid(0)));
            }
        }

        Assert.NotEmpty(ids);

        var eligibility = new ControlledPaperInstrumentEligibility(ControlledPaperDeclaration.Load(ControlledPaperScenarioTests.DeclarationPath()));
        var gate = new Domain.Execution.FinalShariahExecutionEligibilityGate();

        foreach (var id in ids)
        {
            Assert.False(Domain.Execution.ControlledPaperInstrument.IsReservedIdentity(id));
            Assert.False(eligibility.Evaluate(id).Eligible);
            Assert.Equal(gate.Evaluate(id), eligibility.Evaluate(id));

            // PAPER-REAL-READINESS-1: the future AND-gate refuses it too, with the Shari'ah gate failing on its own line -
            // even granting it every other fact (in the master, listed, fresh data, risk accepted, switches set).
            var breakdown = RealSecurityEligibilityEvaluator.Evaluate(new RealSecurityEligibilityFacts(
                id, DateTime.UtcNow, true, "SecurityMaster", true, Domain.Securities.ListingStatus.Listed,
                new RealSecurityMarketData(Domain.ValueObjects.Money.Create(1m, Domain.ValueObjects.Currency.Create("USD")), DateTime.UtcNow.AddMinutes(-1), "evidence", true), TimeSpan.FromMinutes(15),
                Domain.Risk.RiskDecision.Accepted, Domain.Risk.RiskDecision.Accepted, AccountExecutionState.Normal, false, eligibility.Evaluate(id), true, false, Domain.Enums.KillSwitchState.Disengaged));
            Assert.Equal(RealSecurityEligibilityDecision.Refused, breakdown.Decision);
            Assert.Equal(("Fail", "QualifiedExternalShariahApprovalPending"), breakdown.Gates.Single(g => g.Gate == RealSecurityGate.Shariah) is var s ? (s.Status.ToString(), s.Reason) : default);
        }

        Console.WriteLine($"real securities checked: {ids.Count}, eligible: 0, real-security breakdown refused: {ids.Count}");
    }
}