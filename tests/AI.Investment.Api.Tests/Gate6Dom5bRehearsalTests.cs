using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-5B: the 68-action backfill again, on a clone carrying the referential-integrity migration.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Adding a constraint must change nothing.</strong> DOM-5B gave
/// <c>corporate_actions.security_id</c> a foreign key to <c>securities.id</c>. If the landing path
/// was already producing references that resolve - which DOM-5A measured, 0 dangling out of 68 - then
/// the constraint is a statement of what was already true and the run must reproduce DOM-5A's content
/// digests exactly. Anything else would mean the constraint had changed behaviour, and a constraint
/// that changes behaviour is a constraint that was mis-specified.
/// </para>
/// <para>
/// <strong>It also proves the deployment's ordering.</strong> Identity is materialised before the
/// first action is landed. With the foreign key in place that ordering is now enforced rather than
/// merely intended: a sequence that landed actions first would fail at the first insert.
/// </para>
/// <para>
/// <strong>Off unless asked for.</strong> Skipped unless <c>AIINV_GATE6_REHEARSAL_DOM5B=1</c>, because
/// it needs its own fresh 520 MB production clone with both migrations applied.
/// </para>
/// </remarks>
public sealed class Gate6Dom5bRehearsalTests
{
    private readonly ITestOutputHelper _output;

    public Gate6Dom5bRehearsalTests(ITestOutputHelper output) => _output = output;

    /// <summary>DOM-5B: the sixty-eight, on a clone with the foreign key in place.</summary>
    [SkippableFact]
    public Task The_backfill_reproduces_itself_with_referential_integrity_enforced() =>
        Gate6Dom4eShadowTests.RunAsync(Gate6ShadowScope.Dom5b, _output);
}
