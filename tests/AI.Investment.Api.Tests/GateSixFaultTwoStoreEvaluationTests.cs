using System.Data.Common;
using System.Security.Cryptography;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Gate 6 V1 over the stored series, with Fault[2] reachable, written as a new timestamped result.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Off unless asked for, and only against an explicit, read-only target.</strong> The gate must be open, and
/// the process environment must supply <c>Database__ConnectionString</c> requesting
/// <c>-c default_transaction_read_only=on</c>; otherwise nothing is resolved and nothing is opened
/// (<see cref="GateSixStoreTargetGuard"/>). The connection string the context will use must be that explicit string - a
/// user secret or stored user environment can never become the target - and the opened session must itself report the
/// explicit database, the explicit server and read-only transactions before anything is read.
/// </para>
/// <para>
/// <strong>Checks first, result last.</strong> The sealed declaration and sealed record are checked against their
/// pinned identities; the store counts and membership files are re-checked after reading;
/// <see cref="GateSixFaultTwoReport.Prepare"/> runs every result check. Only then is the new
/// <c>gate6-v1-fault2-faithful-evaluation-&lt;UTC&gt;</c> pair created. No count is expected.
/// </para>
/// </remarks>
public sealed class GateSixFaultTwoStoreEvaluationTests : IClassFixture<UniverseApiFactory>
{
    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly UniverseApiFactory _factory;
    private readonly ITestOutputHelper _output;

    public GateSixFaultTwoStoreEvaluationTests(UniverseApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [SkippableFact]
    public async Task The_sealed_rule_is_evaluated_over_the_store_with_fault_two_recorded_as_a_new_result()
    {
        Skip.IfNot(
            GateSixStoreTargetGuard.IsGateOpen(Environment.GetEnvironmentVariable),
            $"The Fault[2]-faithful Gate 6 evaluation is off. Set {GateSixStoreTargetGuard.GateVariable}=1 to run it. It reads only.");

        // ---- 0. the explicit, read-only target: before any service, provider or connection exists ---------------------

        var explicitConnectionString = Environment.GetEnvironmentVariable(GateSixStoreTargetGuard.ConnectionStringVariable);

        var target = GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(
            name => name == GateSixStoreTargetGuard.ConnectionStringVariable
                ? explicitConnectionString
                : Environment.GetEnvironmentVariable(name));

        var sealedRecordPath = Universe.RepositoryPath("artifacts", "verify", GateSixFaultTwoReport.SealedRecordFileName);
        var declarationPath = Universe.RepositoryPath("declarations", GateSixFaultTwoReport.DeclarationFileName);
        var identityPath = Universe.RepositoryPath("artifacts", "universe", "identity-sample400.json");
        var manifestPath = Universe.RepositoryPath("declarations", "universe-sample400-2021-2026.json");
        var evaluatorPath = Universe.RepositoryPath("src", "AI.Investment.Domain", "Coverage", "CoverageEvaluation.cs");
        var adjusterPath = Universe.RepositoryPath("src", "AI.Investment.Domain", "Opportunities", "Equity", "SplitAdjustment.cs");

        // ---- 1. the sealed identities, before anything is read -------------------------------------------------------

        var sealedBefore = Sha256File(sealedRecordPath);
        var declarationBefore = Sha256File(declarationPath);

        Assert.Equal(GateSixFaultTwoReport.SealedRecordSha256, sealedBefore);
        Assert.Equal(GateSixFaultTwoReport.SealedDeclarationSha256, declarationBefore);

        var identityBefore = Sha256File(identityPath);
        var manifestBefore = Sha256File(manifestPath);

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        // ---- 2. the context uses the explicit target, before any connection is opened --------------------------------

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(explicitConnectionString, context.Database.GetConnectionString());

        // ---- 3. the session is the explicit target, read-only, before any evaluation read ----------------------------

        await context.Database.OpenConnectionAsync();

        var session = await ObserveSessionAsync(context.Database.GetDbConnection());
        var verifiedServer = GateSixStoreTargetGuard.VerifySession(target, session);

        // ---- 4. the store, read only ---------------------------------------------------------------------------------

        var observationsBefore = await context.Observations.AsNoTracking().LongCountAsync();
        var runsBefore = await context.IngestionRuns.AsNoTracking().LongCountAsync();
        var quarantineBefore = await context.QuarantinedPayloads.AsNoTracking().LongCountAsync();

        var rows = (await context.Observations
                .AsNoTracking()
                .Where(o => o.Attribute == ObservationDeduplication.PriceAttribute
                    || o.Attribute == ObservationDeduplication.SplitAttribute)
                .Select(o => new
                {
                    o.Subject.Identifier,
                    o.Attribute,
                    o.Value.Kind,
                    o.Value.Canonical,
                    o.Provenance.AsOfUtc,
                    o.Provenance.PublishedAtUtc,
                    o.Provenance.RetrievedAtUtc,
                })
                .ToListAsync())
            .Select(r => new GateSixStoredObservationRow(r.Identifier, r.Attribute, r.Kind, r.Canonical, r.AsOfUtc, r.PublishedAtUtc, r.RetrievedAtUtc))
            .ToList();

        var runs = (await context.IngestionRuns.AsNoTracking().ToListAsync())
            .Select(r => new GateSixIngestionRunRow(r.Request.Subject.Identifier, r.Request.Category, r.Outcome))
            .ToList();

        // ---- 5. map and evaluate, in memory --------------------------------------------------------------------------

        var mapping = GateSixStoreInputMapper.Map(members, rows, runs);
        var result = GateSixFaultTwoEvaluation.Evaluate(mapping.Inputs);

        // ---- 6. every integrity check, before any byte is written ----------------------------------------------------

        var observationsAfter = await context.Observations.AsNoTracking().LongCountAsync();
        var runsAfter = await context.IngestionRuns.AsNoTracking().LongCountAsync();
        var quarantineAfter = await context.QuarantinedPayloads.AsNoTracking().LongCountAsync();

        Assert.Equal(observationsBefore, observationsAfter);
        Assert.Equal(runsBefore, runsAfter);
        Assert.Equal(quarantineBefore, quarantineAfter);

        // The session is re-verified at the end of the reads: still the explicit target, still read-only.
        Assert.Equal(verifiedServer, GateSixStoreTargetGuard.VerifySession(target, await ObserveSessionAsync(context.Database.GetDbConnection())));

        Assert.Equal(sealedBefore, Sha256File(sealedRecordPath));
        Assert.Equal(declarationBefore, Sha256File(declarationPath));
        Assert.Equal(identityBefore, Sha256File(identityPath));
        Assert.Equal(manifestBefore, Sha256File(manifestPath));
        Assert.Equal(0, result.SilentRefusals);

        var evaluation = new GateSixEvaluationContext(
            DateTime.UtcNow,
            new GateSixEvaluationSource(
                GateSixFaultTwoReport.StoreSource,
                "security.close and security.split-ratio observations and the ingestion ledger, read-only "
                + "(explicit target, read-only session verified; no write, no replay, no provider); members from the "
                + "identity table and the sealed manifest",
                session.Database,
                verifiedServer,
                identityBefore,
                manifestBefore,
                [
                    new("observations", observationsAfter),
                    new("ingestion_runs", runsAfter),
                    new("quarantined_payloads", quarantineAfter),
                    new("price_rows", mapping.Diagnostics.PriceRows),
                    new("split_rows", mapping.Diagnostics.SplitRows),
                    new("rows_without_identifier", mapping.Diagnostics.RowsWithoutIdentifier),
                    new("non_numeric_price_rows", mapping.Diagnostics.NonNumericPriceRows),
                    new("non_numeric_split_rows", mapping.Diagnostics.NonNumericSplitRows),
                    new("price_rows_superseded_at_same_instant", mapping.Diagnostics.PriceRowsSupersededAtSameInstant),
                    new("split_rows_superseded_at_same_instant", mapping.Diagnostics.SplitRowsSupersededAtSameInstant),
                ],
                ReadOnlySessionVerified: true),
            declarationBefore,
            Sha256File(evaluatorPath),
            Sha256File(adjusterPath),
            sealedBefore);

        var prepared = GateSixFaultTwoReport.Prepare(Universe.RepositoryPath("artifacts", "verify"), result, evaluation);

        // ---- 7. only now, the new result -----------------------------------------------------------------------------

        GateSixFaultTwoReport.Commit(prepared);

        _output.WriteLine($"New result: {prepared.MarkdownPath}");
        _output.WriteLine($"New result: {prepared.JsonPath}");
        _output.WriteLine(FormattableString.Invariant(
            $"Target {session.Database} at {verifiedServer} (read-only). Fault members {result.FaultMembers}, fault events {result.FaultEvents}, Fault[2] events {result.FaultTwoEvents}, inputs digest {result.InputsDigest}, result digest {result.ResultDigest}"));
    }

    /// <summary>What the open session reports about itself. Read-only statements only.</summary>
    private static async Task<GateSixObservedSession> ObserveSessionAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT current_database(), host(inet_server_addr()), inet_server_port(), current_setting('transaction_read_only')";

        await using var reader = await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            throw new GateSixStoreTargetRefusedException("The session did not report its identity.");
        }

        return new GateSixObservedSession(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetString(3));
    }

    private static string Sha256File(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
