using System.Runtime.CompilerServices;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Host defaults every in-process API host in this assembly shares.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Configuration reload is off for test hosts.</strong> <c>WebApplication.CreateBuilder</c>
/// adds <c>appsettings*.json</c> with reload-on-change, which starts file-system watchers on the
/// content root. xUnit disposes class fixtures in parallel, and disposing those watchers
/// concurrently can throw a <see cref="NullReferenceException"/> from
/// <c>FileSystemWatcher.StopRaisingEvents</c> inside <c>WebApplicationFactory.Dispose</c>. SHAR-DATA-1D's
/// flake gate caught it as a class-cleanup failure of <c>PortfolioReadModelTests</c> in one of five
/// runs.
/// </para>
/// <para>
/// No test here depends on configuration changing under a running host - every host receives its
/// settings in memory at construction - so reload is switched off through the documented host
/// setting, before any host is built. With no reload there are no watchers, and nothing to race on
/// teardown. <c>TestHostConfigurationTests</c> holds every file source of a real test host to it.
/// </para>
/// </remarks>
internal static class TestHostConfiguration
{
    /// <summary>The documented host setting, in its environment-variable form.</summary>
    internal const string ReloadVariable = "DOTNET_hostBuilder__reloadConfigOnChange";

    [ModuleInitializer]
    internal static void DisableConfigurationReload() =>
        Environment.SetEnvironmentVariable(ReloadVariable, "false");
}
