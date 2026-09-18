using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-5A: the 68-action backfill and the three-mode comparison, rehearsed on a production clone.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A rehearsal is the same code against a different starting state.</strong> DOM-4G measured
/// the 68 against a copy of the evidence base. This runs DOM-4E's driver again, unchanged, against a
/// copy of <em>production</em> with the CorporateActions migration applied and nothing else - so what
/// it measures is what a future deployment would produce, rather than what a test database happens to
/// contain.
/// </para>
/// <para>
/// <strong>Production is never the target.</strong> The existing guard refuses a protected database
/// and any name without the disposable suffix, and the driver additionally refuses a target that
/// already holds securities or corporate actions. A clone that had been used once is not a clone.
/// </para>
/// <para>
/// <strong>Nothing about Gate 6 moves.</strong> The rehearsal proves that adding identity rows, the
/// corporate-actions schema and 68 actions leaves CurrentLegacy reproducing production's canonical
/// digest exactly. NewOnly and HybridShadow are evaluated beside it for comparison and decide nothing.
/// </para>
/// <para>
/// <strong>Off unless asked for.</strong> Skipped unless <c>AIINV_GATE6_REHEARSAL_DOM5A=1</c>, because
/// it needs a fresh 520 MB production clone the suite cannot create for itself.
/// </para>
/// </remarks>
public sealed class Gate6Dom5aRehearsalTests
{
    private readonly ITestOutputHelper _output;

    public Gate6Dom5aRehearsalTests(ITestOutputHelper output) => _output = output;

    /// <summary>DOM-5A: the sixty-eight, on a production-shaped clone.</summary>
    [SkippableFact]
    public Task The_backfill_and_the_three_modes_are_rehearsed_on_a_production_clone() =>
        Gate6Dom4eShadowTests.RunAsync(Gate6ShadowScope.Dom5a, _output);
}
