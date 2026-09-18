using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-4G: the same three-mode comparison, with 68 landed CorporateActions instead of 65.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is DOM-4E's harness, run again with three more actions.</strong> Not a second
/// comparator and not a copy: the driver, the composition, the precedence rule, the point-in-time
/// determination path, the input-equivalence gate and the safeguards are the same code, selected by a
/// <see cref="Gate6ShadowScope"/>. The corporate-action coverage is the only input that moves, which is
/// the whole reason the two results can be set beside each other.
/// </para>
/// <para>
/// <strong>What it is testing is a claim DOM-4F made.</strong> DOM-4E measured NewOnly at
/// 109 / 110 / 103 against production's 108 / 109 / 102, and the single verdict change was HIPO.US -
/// whose split had no CorporateAction because its identity was unproven. DOM-4F proved it. If that
/// account is right, NewOnly should now return to production's fault counts with 23 sealed-universe
/// split events still missing, which is a statement about which missing events matter rather than
/// about how many there are.
/// </para>
/// <para>
/// <strong>Off unless asked for.</strong> Skipped unless <c>AIINV_GATE6_SHADOW_DOM4G=1</c>, because it
/// needs its own fresh 520 MB disposable copy - DOM-4E's would already hold 65 actions, and a target
/// that is not fresh is a measurement of the wrong thing.
/// </para>
/// </remarks>
public sealed class Gate6Dom4gShadowTests
{
    private readonly ITestOutputHelper _output;

    public Gate6Dom4gShadowTests(ITestOutputHelper output) => _output = output;

    /// <summary>DOM-4G: the sixty-eight, with the identity of DOM-3A, DOM-4A, DOM-4B, DOM-4C and DOM-4F.</summary>
    [SkippableFact]
    public Task The_three_modes_are_compared_against_the_sixty_eight_landed_actions() =>
        Gate6Dom4eShadowTests.RunAsync(Gate6ShadowScope.Dom4g, _output);
}
