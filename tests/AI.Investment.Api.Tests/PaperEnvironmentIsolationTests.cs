using System.Net;
using System.Text.Json;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// PAPER-ENV-1: a ControlledPaperEnvironment host takes its database only from PaperEnvironment:DatabaseConnection and
/// refuses to start rather than fall back to Database:ConnectionString - which on this machine's user-secrets names
/// Production. Failure injections A-D and F-H. No environment is created; a disposable clone stands in for it.
/// </summary>
public sealed class PaperEnvironmentIsolationTests : IClassFixture<ApiFactory>
{
    private static readonly string? Base = Environment.GetEnvironmentVariable("AIINV_TEST_POSTGRES");

    private const string Paper = "Host=localhost;Port=5433;Database=ai_investment_paper;Username=paper_runtime";

    private readonly ApiFactory _factory;

    public PaperEnvironmentIsolationTests(ApiFactory factory) => _factory = factory;

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(params (string Key, string? Value)[] values) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))));

    // ---- the pure guard ----------------------------------------------------------------------------------------

    /// <summary>A: a paper class without a paper connection never resolves to Database:ConnectionString.</summary>
    [Fact]
    public void A_missing_paper_configuration_never_falls_back_to_the_production_connection()
    {
        var config = Config(
            (PaperEnvironmentOptions.ClassKey, nameof(EnvironmentClass.ControlledPaperEnvironment)),
            ("Database:ConnectionString", "Host=localhost;Port=5432;Database=ai_investment;Username=postgres"));

        var refused = Assert.Throws<PaperEnvironmentRefusedException>(() => PaperEnvironmentGuard.ResolveDatabaseConnection(config));

        Assert.Contains(PaperEnvironmentGuard.PaperEnvironmentUnavailable, refused.Refusals);
        Assert.DoesNotContain("Host=", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("postgres", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_undeclared_environment_keeps_the_existing_connection_behaviour()
    {
        var config = Config(("Database:ConnectionString", "Host=localhost;Database=ai_investment_tests"));

        Assert.Equal(EnvironmentClass.Unknown, PaperEnvironmentGuard.Classify(config));
        Assert.Equal("Host=localhost;Database=ai_investment_tests", PaperEnvironmentGuard.ResolveDatabaseConnection(config));
    }

    [Fact]
    public void A_correct_paper_configuration_resolves_to_the_paper_database_only()
    {
        var config = Config(
            (PaperEnvironmentOptions.ClassKey, nameof(EnvironmentClass.ControlledPaperEnvironment)),
            ("Database:ConnectionString", "Host=localhost;Port=5432;Database=ai_investment"),
            ("PaperEnvironment:DatabaseConnection", Paper));

        Assert.Equal(Paper, PaperEnvironmentGuard.ResolveDatabaseConnection(config));
    }

    [Theory]
    [InlineData("B", "Host=localhost;Port=5433;Database=ai_investment", PaperEnvironmentGuard.ProductionDatabaseName)]
    [InlineData("B-other", "Host=localhost;Port=5433;Database=ai_investment_tests", PaperEnvironmentGuard.UnexpectedPaperDatabase)]
    [InlineData("C", "Host=127.0.0.1;Port=5432;Database=ai_investment_paper", PaperEnvironmentGuard.ProductionIdentity)]
    public void B_C_a_paper_target_that_is_or_resolves_to_production_refuses(string injection, string paperConnection, string refusal)
    {
        _ = injection;
        var production = refusal == PaperEnvironmentGuard.ProductionIdentity
            ? "Host=localhost;Port=5432;Database=ai_investment_paper"
            : "Host=localhost;Port=5432;Database=ai_investment";

        Assert.Contains(refusal, PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment,
            new PaperEnvironmentOptions { DatabaseConnection = paperConnection }, production));
    }

    [Fact]
    public void D_paper_settings_on_a_production_host_refuse()
    {
        Assert.Contains(PaperEnvironmentGuard.PaperSettingsOnProductionHost,
            PaperEnvironmentGuard.Evaluate(EnvironmentClass.Production, new PaperEnvironmentOptions { DatabaseConnection = Paper }, null));
        Assert.Empty(PaperEnvironmentGuard.Evaluate(EnvironmentClass.Production, new PaperEnvironmentOptions(), null));
    }

    /// <summary>F / G / H: no setting can switch execution on; every non-default value refuses.</summary>
    [Theory]
    [InlineData("ExecutionMode", PaperEnvironmentGuard.ExecutionNotDisabled)]
    [InlineData("Writer", PaperEnvironmentGuard.RuntimeWriterEnabled)]
    [InlineData("Live", PaperEnvironmentGuard.LiveVenueEnabled)]
    [InlineData("RealSecurity", PaperEnvironmentGuard.RealSecurityPaperEnabled)]
    public void F_G_H_an_enablement_flag_refuses(string flag, string refusal)
    {
        var options = new PaperEnvironmentOptions { DatabaseConnection = Paper };

        switch (flag)
        {
            case "ExecutionMode": options.ExecutionMode = "Paper"; break;
            case "Writer": options.PaperRuntimeWriterEnabled = true; break;
            case "Live": options.LiveVenueEnabled = true; break;
            default: options.RealSecurityPaperEnabled = true; break;
        }

        Assert.Contains(refusal, PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment, options, null));
        Assert.Empty(PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment, new PaperEnvironmentOptions { DatabaseConnection = Paper }, null));
    }

    [Fact]
    public void The_configuration_defaults_are_the_safe_values()
    {
        var defaults = new PaperEnvironmentOptions();

        Assert.Equal(("Disabled", false, false, false, "ai_investment_paper", (string?)null),
            (defaults.ExecutionMode, defaults.PaperRuntimeWriterEnabled, defaults.LiveVenueEnabled, defaults.RealSecurityPaperEnabled, defaults.ExpectedDatabaseName, defaults.DatabaseConnection));
    }

    /// <summary>C at the server: a database that identifies as ai_investment, or as anything unexpected, refuses.</summary>
    [Fact]
    public void C_the_server_reported_identity_must_be_the_expected_paper_database()
    {
        Assert.Equal([PaperEnvironmentGuard.ServerReportsProduction], PaperEnvironmentGuard.Identity("ai_investment", "ai_investment_paper"));
        Assert.Equal([PaperEnvironmentGuard.ServerReportsUnexpectedDatabase], PaperEnvironmentGuard.Identity("ai_investment_tests", "ai_investment_paper"));
        Assert.Empty(PaperEnvironmentGuard.Identity("ai_investment_paper", "ai_investment_paper"));
    }

    // ---- the real host --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("D")]
    [InlineData("Writer")]
    public void A_B_D_the_host_refuses_to_start_rather_than_reach_production(string injection)
    {
        (string, string?)[] settings = injection switch
        {
            "A" => [(PaperEnvironmentOptions.ClassKey, "ControlledPaperEnvironment")],
            "B" => [(PaperEnvironmentOptions.ClassKey, "ControlledPaperEnvironment"), ("PaperEnvironment:DatabaseConnection", "Host=localhost;Port=5433;Database=ai_investment")],
            "D" => [(PaperEnvironmentOptions.ClassKey, "Production"), ("PaperEnvironment:DatabaseConnection", Paper)],
            _ => [(PaperEnvironmentOptions.ClassKey, "ControlledPaperEnvironment"), ("PaperEnvironment:DatabaseConnection", Paper), ("PaperEnvironment:PaperRuntimeWriterEnabled", "true")],
        };

        // The host does not start. (WebApplicationFactory reports a failed start as a disposed host; the cause is logged.)
        Assert.ThrowsAny<Exception>(() => Host(settings).CreateClient());

        // The cause, through the same composition the host uses: start-up validation refuses with the guard's code ...
        var configuration = Config([("Database:ConnectionString", "Host=localhost;Port=5432;Database=ai_investment;Username=postgres"), .. settings]);
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        AI.Investment.Infrastructure.DependencyInjection.AddInfrastructure(services, configuration);

        using var provider = services.BuildServiceProvider();
        var refused = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<DatabaseOptions>>().Value);

        Assert.Contains("Environment configuration refused", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host=", refused.Message, StringComparison.Ordinal);

        // ... and a database context cannot even be built, so nothing can reach Database:ConnectionString (Production).
        if (injection != "D")
        {
            using var scope = provider.CreateScope();
            var context = Assert.ThrowsAny<Exception>(() => scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString());
            Assert.Contains("refused", context.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// A disposable clone standing in for the paper database: the host starts, every database context points at the
    /// clone - not at Database:ConnectionString - and the dashboard reports the paper class with execution disabled.
    /// Nothing is migrated by starting.
    /// </summary>
    [SkippableFact]
    public async Task A_paper_host_uses_only_its_paper_database_and_enables_nothing()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var clone = await PaperApplicationCompatibilityTests.Clone.CreateAsync("20260918135130_DOM5BCorporateActionSecurityFk", "penv1");

        using var host = Host(
            (PaperEnvironmentOptions.ClassKey, "ControlledPaperEnvironment"),
            ("PaperEnvironment:DatabaseConnection", clone.ConnectionString),
            ("PaperEnvironment:ExpectedDatabaseName", clone.Name));

        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Operator-Key", ApiFactory.OperatorKey);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(clone.Name, new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).Database);
        }

        using var response = await client.GetAsync(new Uri("/api/observability/status", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var status = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var environment = status.GetProperty("environment");

        Assert.Equal("ControlledPaperEnvironment", environment.GetProperty("environmentClass").GetString());
        Assert.Equal("Migration16NotApplied", environment.GetProperty("migrationState").GetString());
        Assert.Equal("NotWired", environment.GetProperty("paperRuntimeWriter").GetString());
        Assert.Equal("Disabled", status.GetProperty("executionMode").GetString());
        Assert.Equal("Blocked", status.GetProperty("realSecurityPaperEligibility").GetString());
        Assert.Equal("Blocked", status.GetProperty("liveReadiness").GetString());
        Assert.False(status.GetProperty("readyToTrade").GetBoolean());

        Assert.Equal("15", await clone.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));
    }
}
