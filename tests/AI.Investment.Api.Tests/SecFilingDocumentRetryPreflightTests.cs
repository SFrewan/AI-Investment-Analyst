using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The two live checks the read-only gate could not make, taken before a unit is at risk.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why this exists at all.</strong> The runner charges the authorisation at its consumption
/// boundary and dispatches afterwards, so everything below that line has been paid for - including
/// the kill switch, which is read by the policy engine inside the acquisition path. An engaged
/// switch therefore refuses the act correctly but only after a unit has been spent. With twenty
/// units left and one target worth asking about, the switch is worth reading first.
/// </para>
/// <para>
/// <strong>Read-only, and it cannot dispatch.</strong> It resolves services and asks the ledger
/// questions. No request is built, no provider is called, no authorisation is loaded or consumed,
/// and no batch approval is read or written. Its gate is the existing filing-document door
/// variable, because arming that door is what points this host at the durable archive - and arming
/// it alone dispatches nothing, since dispatch additionally requires the batch to be approved.
/// </para>
/// </remarks>
public sealed class SecFilingDocumentRetryPreflightTests : IClassFixture<UniverseApiFactory>
{
    /// <summary>The unresolved target's request fingerprint, as attempt 2 recorded it.</summary>
    private const string UnresolvedFingerprint =
        "7a8b7a13a7dc713aef6a808cc34834b3075d8fcf52c74b599b9555afe4e1c6a4";

    /// <summary>The four that succeeded, by the fingerprints attempt 2 recorded.</summary>
    private static readonly (string Target, string Fingerprint)[] Acquired =
    [
        ("0000892482|0001493152-23-003970|form8-k.htm",
            "64fcd152058f9c33a1030ce7a87eb9fe0059af34bca2e790c2cacd02bda00698"),
        ("0000892482|0001493152-23-002750|form8-k.htm",
            "ff0fa2162e4f124262277fbece0fe92c709639b275b049dbce48a48e60e85bda"),
        ("0000892482|0001493152-22-035853|form8-k.htm",
            "875e0b6e47d1562738cd02c641ba604a7aa388814c228e98a37d7ec66fb5299b"),
        ("0000892482|0000892482-22-000086|qumu-20221027.htm",
            "2b5ffa16c36e26c6c94d4b6afc8439f402a895b9d80e7d7278d2844d3ceeeba4"),
    ];

    private readonly UniverseApiFactory _factory;
    private readonly ITestOutputHelper _output;

    public SecFilingDocumentRetryPreflightTests(UniverseApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    /// <summary>
    /// Asks the ledger, target by target, which of the sealed thirty have actually been acquired.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Completion is a fingerprint question, not a batch-number one.</strong> A batch that
    /// ran is not a batch that succeeded - batch 1 ran twice and left one document unacquired - so
    /// counting approvals or attempt artefacts would answer the wrong question. Each target's
    /// request is rebuilt through the runner's own <c>BuildRequest</c> and its fingerprint put to
    /// <c>HasCompletedAsync</c>, which is the same question the runner asks before it charges a
    /// unit.
    /// </para>
    /// <para>
    /// The fingerprint identifies the request rather than the act: the three recorded attempts
    /// produced the same fingerprint for the same target despite different correlations and
    /// different clocks. The six already recorded are re-derived here and compared, so a builder
    /// that had drifted would be caught rather than quietly producing wrong answers.
    /// </para>
    /// <para>
    /// <strong>Read-only.</strong> Requests are built and discarded; nothing is dispatched,
    /// consumed, archived or written.
    /// </para>
    /// </remarks>
    [SkippableFact]
    public async Task The_ledger_says_which_of_the_sealed_thirty_are_acquired()
    {
        Skip.IfNot(
            SecFilingDocumentBatchDoor.IsOpen(Environment.GetEnvironmentVariable),
            $"The filing-document census is off. Set {SecFilingDocumentBatchDoor.GateVariable}=1 "
                + "to run it. It builds requests and discards them; nothing is dispatched.");

        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        var runs = services.GetRequiredService<IIngestionRunStore>();

        var runner = new SecFilingDocumentBatchRunner(
            services.GetRequiredService<IDataAcquisition>(),
            runs,
            services.GetRequiredService<IRawResponseArchive>(),
            services.GetRequiredService<IClock>());

        using var declaration = JsonDocument.Parse(
            File.ReadAllText(Universe.RepositoryPath(
                SecEdgarFilingDocumentPartition.PilotDeclarationPath.Split('/'))));

        var targets = declaration.RootElement.GetProperty("Targets").EnumerateArray().ToList();

        Assert.Equal(SecEdgarFilingDocumentPartition.PlannedRequests, targets.Count);

        var recorded = Acquired.ToDictionary(a => a.Target, a => a.Fingerprint, StringComparer.Ordinal);
        var acquired = 0;

        _output.WriteLine("position|batch|cik|accession|document|fingerprint|completed");

        for (var i = 0; i < targets.Count; i++)
        {
            var identifier = targets[i].GetProperty("SubjectIdentifier").GetString()!;
            var parts = identifier.Split('|');
            var batch = (i / SecEdgarFilingDocumentPartition.PerBatch) + 1;

            var fingerprint = runner.BuildRequest(identifier, "census").Fingerprint();
            var completed = await runs.HasCompletedAsync(fingerprint);

            if (completed)
            {
                acquired++;
            }

            _output.WriteLine(Universe.Inv(
                $"{i + 1}|{batch}|{parts[0]}|{parts[1]}|{parts[2]}|{fingerprint}|{completed}"));

            // Where an attempt already recorded a fingerprint, the rebuilt one must agree.
            if (recorded.TryGetValue(identifier, out var expected))
            {
                Assert.Equal(expected, fingerprint);
            }
        }

        _output.WriteLine(Universe.Inv($"acquired={acquired} outstanding={targets.Count - acquired}"));

        // The retried document's fingerprint was recorded by attempt 2 and must still rebuild the
        // same way, and the ledger must now report it acquired.
        Assert.Equal(
            UnresolvedFingerprint,
            runner.BuildRequest("0000892482|0001493152-23-002992|form8-k.htm", "census").Fingerprint());
        Assert.True(await runs.HasCompletedAsync(UnresolvedFingerprint));
    }

    [SkippableFact]
    public async Task The_live_state_permits_one_more_dispatch_and_nothing_is_spent_finding_out()
    {
        Skip.IfNot(
            SecFilingDocumentBatchDoor.IsOpen(Environment.GetEnvironmentVariable),
            $"The filing-document pre-flight is off. Set {SecFilingDocumentBatchDoor.GateVariable}=1 "
                + "to run it. It reads only: no request is built and no authorisation is loaded.");

        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        // ---- the archive this host would write to -------------------------------------------------
        //
        // Read first, because a successful request whose bytes land in build output is the outcome
        // this whole sequence of stages existed to prevent.
        var root = RawArchiveRoot.Resolve(
            services.GetRequiredService<IOptions<RawArchiveOptions>>().Value.RootPath);

        _output.WriteLine("archive root : " + root);

        Assert.EndsWith(
            Path.Combine("src", "AI.Investment.Api", "archive"), root, StringComparison.Ordinal);
        Assert.DoesNotContain(
            root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            segment => string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase));

        // ---- the kill switch ----------------------------------------------------------------------
        var state = await services.GetRequiredService<IKillSwitch>().ReadAsync();

        _output.WriteLine("kill switch  : " + state);

        Assert.Equal(KillSwitchState.Disengaged, state);

        // ---- the ledger -----------------------------------------------------------------------------
        var runs = services.GetRequiredService<IIngestionRunStore>();

        // Before F6o this asserted the opposite: the target had to be *incomplete*, or the retry
        // would have been suppressed rather than asked. Attempt 3 answered it, so the standing
        // check is now that the ledger holds the completed run - which is also what makes a fourth
        // request impossible to spend a unit on.
        var unresolvedCompleted = await runs.HasCompletedAsync(UnresolvedFingerprint);

        _output.WriteLine("retried target completed : " + unresolvedCompleted);

        Assert.True(
            unresolvedCompleted,
            "the retried target was acquired in F6o, so the ledger must report it completed.");

        foreach (var (target, fingerprint) in Acquired)
        {
            var completed = await runs.HasCompletedAsync(fingerprint);

            _output.WriteLine($"already completed : {completed,-5} {target}");

            Assert.True(
                completed,
                $"`{target}` succeeded in attempt 2 but the ledger does not report it completed. "
                    + "The exclusion that makes an acquired document free rests on this answer.");
        }
    }
}
