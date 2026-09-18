using AI.Investment.Application;
using AI.Investment.Application.Ingestion;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Ingestion.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// When the SEC connector's configuration has to be in place, and what happens if it is late.
/// </summary>
/// <remarks>
/// <para>
/// <strong>M1, pinned.</strong> <c>AddSecEdgar</c> reads <c>Providers:SecEdgar:Enabled</c> while
/// the container is being composed - before any options instance can exist, and deliberately so,
/// because the decision is whether to register a connector at all. Configuration layered on after
/// that point cannot change it, and the symptom is not an error: the connector is simply absent
/// and every request is refused by <c>ingestion.provider-available@1</c>, which reads like a
/// policy decision and is really composition order.
/// </para>
/// <para>
/// INT-1C′ lost its first canary attempt to exactly this - 24 targets, 24 refusals, 0 dispatches -
/// and the same latent defect sits in <c>SecBackfillApiFactory</c>, which supplies
/// <c>Enabled=true</c> through a <c>WebApplicationFactory</c>'s in-memory source. That harness is
/// in the permanently-skipped set, so nothing has been exercising it.
/// </para>
/// <para>
/// These tests compose containers directly rather than through a web host. That is the point: the
/// behaviour belongs to <c>AddInfrastructure</c> and the configuration handed to it, not to any
/// hosting model, and proving it here means the operational tool's composition is covered by the
/// same assertions as anything else.
/// </para>
/// </remarks>
public sealed class ConnectorCompositionTimingTests
{
    private static ServiceProvider Compose(Action<ConfigurationBuilder>? configure = null)
    {
        var builder = new ConfigurationBuilder();

        builder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Unreachable on purpose. Nothing here opens a connection, and a composition that
            // could would be a test that can touch a database by accident.
            ["Database:ConnectionString"] =
                "Host=127.0.0.1;Port=1;Database=composition_no_database;Username=none;Password=none;Timeout=1;Pooling=false",

            ["Providers:Eodhd:Enabled"] = "false",
        });

        configure?.Invoke(builder);

        var configuration = builder.Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new CompositionEnvironment());
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.None));
        services.AddApplication();
        services.AddInfrastructure(configuration);

        return services.BuildServiceProvider();
    }

    private static bool ConnectorRegistered(ServiceProvider provider) =>
        provider.GetServices<IDataProvider>().Any(candidate => candidate.SourceId == SecEdgarProvider.Id);

    private static Dictionary<string, string?> Enabled() => new(StringComparer.Ordinal)
    {
        ["Providers:SecEdgar:Enabled"] = "true",
        ["Providers:SecEdgar:ApplicationName"] = "AI-Investment-Analyst",
        ["Providers:SecEdgar:ContactEmail"] = "operator@example.invalid",
    };

    // ---- A: configured before composition ------------------------------------------------------

    /// <summary>Enabled before the container is built: the connector is registered.</summary>
    [Fact]
    public void A_connector_enabled_before_composition_is_registered()
    {
        using var provider = Compose(builder => builder.AddInMemoryCollection(Enabled()));

        Assert.True(ConnectorRegistered(provider));
    }

    // ---- B: fail closed ------------------------------------------------------------------------

    /// <summary>
    /// Absent configuration leaves the connector unregistered, which is the correct default.
    /// </summary>
    /// <remarks>
    /// The shipped <c>appsettings.json</c> has <c>Enabled: false</c>, and nothing in this repair
    /// changed that. A connector that registered itself unless told otherwise would make an
    /// accidental network call the default behaviour.
    /// </remarks>
    [Fact]
    public void B_a_connector_that_was_never_enabled_is_absent()
    {
        using var provider = Compose();

        Assert.False(ConnectorRegistered(provider));
    }

    [Fact]
    public void B_a_connector_explicitly_disabled_is_absent()
    {
        using var provider = Compose(builder => builder.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Providers:SecEdgar:Enabled"] = "false",
            }));

        Assert.False(ConnectorRegistered(provider));
    }

    // ---- C: the defect itself -------------------------------------------------------------------

    /// <summary>
    /// Enabling after composition does nothing, and does it silently.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The behaviour M1 describes, asserted so nobody has to rediscover it from a refusal message.
    /// The configuration genuinely reports <c>true</c> afterwards - the value is really there - and
    /// the connector is still absent, because the registration decision was taken and is not
    /// revisited.
    /// </para>
    /// <para>
    /// Nothing operational may depend on this working. The tool therefore builds one
    /// <c>IConfiguration</c> and hands that same instance to <c>AddInfrastructure</c>.
    /// </para>
    /// </remarks>
    [Fact]
    public void C_enabling_the_connector_after_composition_has_no_effect()
    {
        var source = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Providers:SecEdgar:Enabled"] = "false",
        };

        var builder = new ConfigurationBuilder();

        builder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] =
                "Host=127.0.0.1;Port=1;Database=composition_no_database;Username=none;Password=none;Timeout=1;Pooling=false",
            ["Providers:Eodhd:Enabled"] = "false",
        });

        var memory = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = source,
        };

        builder.Add(memory);

        var configuration = builder.Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new CompositionEnvironment());
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.None));
        services.AddApplication();
        services.AddInfrastructure(configuration);

        // After AddInfrastructure has already read it.
        configuration["Providers:SecEdgar:Enabled"] = "true";

        using var provider = services.BuildServiceProvider();

        Assert.Equal("true", configuration["Providers:SecEdgar:Enabled"]);

        Assert.False(
            ConnectorRegistered(provider),
            "Enabling the connector after AddInfrastructure appeared to work - the configuration "
            + "reports true - and the connector is absent. Nothing operational may rely on this.");
    }

    // ---- D: the operational shape ------------------------------------------------------------------

    /// <summary>
    /// The tool's composition shape - one configuration, built first, handed to the container.
    /// </summary>
    /// <remarks>
    /// The same ordering <c>tools/int1c-acquisition</c> uses, asserted here so the shape is covered
    /// by the suite rather than only by the tool running successfully.
    /// </remarks>
    [Fact]
    public void D_the_operational_composition_shape_registers_the_connector()
    {
        var settings = Enabled();

        settings["Database:ConnectionString"] =
            "Host=127.0.0.1;Port=1;Database=composition_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

        settings["Providers:Eodhd:Enabled"] = "false";

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new CompositionEnvironment());
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.None));
        services.AddApplication();
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.True(ConnectorRegistered(provider));

        // And the EODHD connector stays out, so an operational SEC run cannot reach a second vendor.
        Assert.DoesNotContain(
            provider.GetServices<IDataProvider>(),
            candidate => candidate.SourceId.Value.StartsWith("eodhd", StringComparison.Ordinal));
    }

    private sealed class CompositionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "composition-timing";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
