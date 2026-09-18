namespace AI.Investment.Api.Tests;

/// <summary>
/// Which landed corporate-action set a shadow comparison judges, and where it runs.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The only thing that changes between DOM-4E and DOM-4G.</strong> Everything a mode
/// difference could otherwise come from - the prices, the members, the sessions, the evaluation
/// window, the knowledge instant, the composition and its precedence rule - is the same code running
/// the same way. That is what makes the two runs comparable to each other rather than merely similar:
/// the corporate-action coverage moved from 65 to 68 and nothing else did.
/// </para>
/// <para>
/// <strong>Each scope takes its own disposable target.</strong> Two runs that landed different numbers
/// of actions into one database would each assert the count the other had just changed, so the
/// environment variables are separate and each run refuses a target that is not fresh.
/// </para>
/// </remarks>
/// <param name="Stage">The stage this scope belongs to, for messages and the artifact.</param>
/// <param name="IncludeDom4f">Whether the cumulative identity includes what DOM-4F proved.</param>
/// <param name="ExpectedLandings">How many corpus candidates must resolve and land.</param>
/// <param name="ExpectedDeterminations">How many distinct Securities those actions fall across.</param>
/// <param name="GateVariable">The environment variable that switches this comparison on.</param>
/// <param name="ConnectionStringVariable">The environment variable naming its disposable target.</param>
/// <param name="ArtifactName">The comparison artifact this run writes under <c>artifacts/verify</c>.</param>
internal sealed record Gate6ShadowScope(
    string Stage,
    bool IncludeDom4f,
    int ExpectedLandings,
    int ExpectedDeterminations,
    string GateVariable,
    string ConnectionStringVariable,
    string ArtifactName)
{
    /// <summary>DOM-4E: 65 landed actions across 53 securities, identity through DOM-4C.</summary>
    internal static Gate6ShadowScope Dom4e { get; } = new(
        "DOM-4E",
        IncludeDom4f: false,
        ExpectedLandings: 65,
        ExpectedDeterminations: 53,
        Gate6ShadowTarget.Dom4eGateVariable,
        Gate6ShadowTarget.Dom4eConnectionStringVariable,
        "dom-4e-gate6-shadow-comparison.md");

    /// <summary>
    /// DOM-4G: 68 landed actions across 55 securities, identity through DOM-4F.
    /// </summary>
    /// <remarks>
    /// The three additions are HIPO.US once and AIMD.US twice. AIMD's two fall on one Security, so the
    /// determination count rises by two rather than three - which is measured by the run, not assumed
    /// by this record: <c>ExpectedDeterminations</c> is asserted against what the landing produces.
    /// </remarks>
    internal static Gate6ShadowScope Dom4g { get; } = new(
        "DOM-4G",
        IncludeDom4f: true,
        ExpectedLandings: 68,
        ExpectedDeterminations: 55,
        Gate6ShadowTarget.Dom4gGateVariable,
        Gate6ShadowTarget.Dom4gConnectionStringVariable,
        "dom-4g-gate6-shadow-comparison.md");

    /// <summary>
    /// DOM-5A: the same 68, rehearsed against a production-shaped clone rather than a shadow copy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Same scope, different starting state, and that is the point.</strong> DOM-4G measured
    /// the 68 against a copy of the evidence base; DOM-5A measures them against a copy of production
    /// with the CorporateActions migration applied and nothing else. If the two runs agree, the
    /// rehearsal has shown that what a future production deployment would produce is what the shadow
    /// already measured - and if they disagree, the disagreement is about production's starting state,
    /// which is exactly what a rehearsal exists to find.
    /// </para>
    /// <para>
    /// Production and the evidence base happen to hold the same observations today, so the two
    /// starting states differ only in provenance. That is a fact about this moment rather than a
    /// property of the design, so the rehearsal is run rather than reasoned about.
    /// </para>
    /// </remarks>
    internal static Gate6ShadowScope Dom5a { get; } = new(
        "DOM-5A",
        IncludeDom4f: true,
        ExpectedLandings: 68,
        ExpectedDeterminations: 55,
        Gate6ShadowTarget.Dom5aGateVariable,
        Gate6ShadowTarget.Dom5aConnectionStringVariable,
        "dom-5a-gate6-rehearsal-comparison.md");

    /// <summary>
    /// DOM-5B: the same 68 again, on a clone that also carries the referential-integrity migration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The constraint is the only difference, which is the whole point.</strong> DOM-5B added
    /// a foreign key from <c>corporate_actions.security_id</c> to <c>securities.id</c>. A constraint
    /// that changed what the landing produced would be a constraint that had been mis-specified, so
    /// the rehearsal is run again and the three content digests are required to be the ones DOM-5A
    /// sealed - not similar, identical.
    /// </para>
    /// <para>
    /// It also proves the ordering works. The identity prerequisites are materialised before any
    /// action is landed, so every one of the 68 finds its <c>securities</c> row already present; if
    /// the deployment sequence had them the other way round, this run would fail at the first insert
    /// rather than at some later audit.
    /// </para>
    /// </remarks>
    internal static Gate6ShadowScope Dom5b { get; } = new(
        "DOM-5B",
        IncludeDom4f: true,
        ExpectedLandings: 68,
        ExpectedDeterminations: 55,
        Gate6ShadowTarget.Dom5bGateVariable,
        Gate6ShadowTarget.Dom5bConnectionStringVariable,
        "dom-5b-gate6-rehearsal-comparison.md");
}
