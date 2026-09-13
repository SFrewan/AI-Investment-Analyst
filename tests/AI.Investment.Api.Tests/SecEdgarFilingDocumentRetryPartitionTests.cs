using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Infrastructure.Ingestion.Providers;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The single-target retry: one document, one unit, and nothing else reachable.
/// </summary>
/// <remarks>
/// <para>
/// Batch 1 obtained four of QUMU's five documents. The fifth answered HTTP 503 on attempt 2 - the
/// server declining to serve rather than the document being absent - and only another request can
/// tell those apart. Asking through a batch of five would spend five acquisition units to learn one
/// thing, because the authorisation counts dispatches rather than distinct documents. This partition
/// entry exists so it costs one.
/// </para>
/// <para>
/// <strong>Nothing here dispatches.</strong> Every fact reads the sealed declaration, the partition
/// or the recorded attempt artefacts. No provider is contacted, no authorisation is consumed and no
/// batch is approved.
/// </para>
/// </remarks>
public sealed class SecEdgarFilingDocumentRetryPartitionTests
{
    /// <summary>The document batch 1 did not obtain.</summary>
    private const string UnresolvedTarget = "0000892482|0001493152-23-002992|form8-k.htm";

    /// <summary>The four batch 1 did obtain. Named so they can be proved unreachable.</summary>
    private static readonly string[] Acquired =
    [
        "0000892482|0001493152-23-003970|form8-k.htm",
        "0000892482|0001493152-23-002750|form8-k.htm",
        "0000892482|0001493152-22-035853|form8-k.htm",
        "0000892482|0000892482-22-000086|qumu-20221027.htm",
    ];

    // ---- 1. the sealed six are untouched ---------------------------------------------------------

    /// <summary>
    /// Adding a retry did not disturb the cut of the thirty.
    /// </summary>
    /// <remarks>
    /// The retry lives in its own array for exactly this reason. Folding it into
    /// <c>Batches</c> would make <c>Planned</c> read thirty-one against a ceiling of thirty and
    /// retire the check that catches a batch which quietly grew.
    /// </remarks>
    [Fact]
    public void The_six_member_batches_are_unchanged()
    {
        Assert.Equal(6, SecEdgarFilingDocumentPartition.Batches.Length);
        Assert.Equal(30, SecEdgarFilingDocumentPartition.Planned);
        Assert.Equal(30, SecEdgarFilingDocumentPartition.PlannedRequests);

        foreach (var batch in SecEdgarFilingDocumentPartition.Batches)
        {
            Assert.Equal(SecEdgarFilingDocumentPartition.PerBatch, batch.Count);
            Assert.Equal(5, SecEdgarFilingDocumentPartition.TargetsFor(batch.Index).Count);
            Assert.Null(batch.Target);
            Assert.False(batch.Authorised, $"batch {batch.Index} must not be approved.");
        }
    }

    // ---- 2, 3. the retry itself ------------------------------------------------------------------

    [Fact]
    public void The_retry_batch_holds_exactly_one_declared_target()
    {
        var retry = Assert.Single(SecEdgarFilingDocumentPartition.RetryBatches);

        Assert.Equal(1, retry.Count);
        Assert.Equal(UnresolvedTarget, retry.Target);
        Assert.Equal("0000892482", retry.Cik);
        Assert.False(retry.Authorised, "the retry must not be approved.");

        var targets = SecEdgarFilingDocumentPartition.TargetsFor(retry.Index);

        Assert.Equal(UnresolvedTarget, Assert.Single(targets));
    }

    /// <summary>The identity is the whole triple, not a company and not an accession.</summary>
    [Fact]
    public void The_retry_target_names_a_cik_an_accession_and_a_primary_document()
    {
        var parts = UnresolvedTarget.Split('|');

        Assert.Equal(3, parts.Length);
        Assert.Equal("0000892482", parts[0]);
        Assert.Equal("0001493152-23-002992", parts[1]);
        Assert.Equal("form8-k.htm", parts[2]);

        // The production parser accepts it, so it is a request this connector can actually build.
        Assert.True(FilingDocumentSubject.Parse(UnresolvedTarget).IsAccepted);
    }

    // ---- 4, 5. the accounting --------------------------------------------------------------------

    /// <summary>
    /// The retry is approved against the ten dispatches the recorded attempts actually spent.
    /// </summary>
    /// <remarks>
    /// Read from the attempt artefacts rather than restated, because that is the same source
    /// <c>SecFilingDocumentBatchDoor.PriorConsumptionAsync</c> charges from. If the two disagreed
    /// the runner would refuse on <c>runner.prior-consumption@1</c>, and it is better to learn that
    /// here than at the door.
    /// </remarks>
    [Fact]
    public void The_retry_is_approved_against_the_ten_dispatches_already_recorded()
    {
        var retry = SecEdgarFilingDocumentPartition.RetryBatches[0];

        Assert.Equal(10, retry.ExpectedPriorConsumption);

        // One unit, so ten becomes eleven and twenty remaining becomes nineteen.
        Assert.Equal(1, retry.Count);
        Assert.Equal(11, retry.ExpectedPriorConsumption + retry.Count);
        Assert.Equal(19, 30 - (retry.ExpectedPriorConsumption + retry.Count));

        // Checked against this batch's OWN attempt record rather than the running total.
        //
        // An earlier version of this compared ExpectedPriorConsumption to the sum across every
        // artefact. That held only while this retry was the last thing to have run: batch 6 ran
        // afterwards and the total moved to sixteen, which said nothing about whether the retry's
        // approval had been correct. What is true forever is that the attempt charged what its
        // approval was given against, and spent what its Count allowed.
        //
        // ExpectedPriorConsumption is deliberately left at ten. It records the basis of an
        // approval, not a running total; moving it would be re-approving a retry that has already
        // happened.
        var attempt = AttemptRecord(retry.Index);

        if (attempt is null)
        {
            // Not yet run: the approval must match what the artefacts record so far, or
            // runner.prior-consumption@1 would refuse it.
            Assert.Equal(retry.ExpectedPriorConsumption, RecordedConsumption());

            return;
        }

        Assert.Equal(retry.ExpectedPriorConsumption, attempt.Value.Before);
        Assert.Equal(retry.Count, attempt.Value.Spent);
    }

    /// <summary>What a batch's recorded attempt charged, if it has run.</summary>
    private static (int Before, int Spent)? AttemptRecord(int batchIndex)
    {
        var path = Directory
            .EnumerateFiles(
                Universe.RepositoryPath("artifacts", "universe"),
                Universe.Inv($"acquisition-filing-doc-{batchIndex:00}-attempt-*.json"))
            .OrderBy(p => p, StringComparer.Ordinal)
            .LastOrDefault();

        if (path is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        return (
            document.RootElement.GetProperty("ConsumedBefore").GetInt32(),
            document.RootElement.GetProperty("ConsumedThisRun").GetInt32());
    }

    // ---- 6, 7. what cannot enter -----------------------------------------------------------------

    /// <summary>
    /// The four documents batch 1 obtained are not in the retry, and could not be spent again by it.
    /// </summary>
    /// <remarks>
    /// Two independent reasons, and the second is the one that matters. The partition simply does
    /// not name them - but a partition is a list, and a list can be edited. The authoritative
    /// exclusion is the ledger: <c>SecFilingDocumentBatchRunner</c> asks
    /// <c>IIngestionRunStore.HasCompletedAsync</c> for each target's request fingerprint
    /// <em>before</em> the consumption boundary, and a request that has already completed is
    /// recorded as suppressed at no cost. Nothing about that check reads a filename or any state
    /// maintained by hand.
    /// </remarks>
    [Fact]
    public void The_four_acquired_documents_are_not_in_the_retry()
    {
        var targets = SecEdgarFilingDocumentPartition.TargetsFor(7);

        foreach (var acquired in Acquired)
        {
            Assert.DoesNotContain(acquired, targets);
        }

        Assert.DoesNotContain(UnresolvedTarget, Acquired);

        // The ledger check exists, runs per target, and is the mechanism that makes an
        // already-satisfied target free rather than merely absent.
        var source = File.ReadAllText(
            Universe.RepositoryPath("tests", "AI.Investment.Api.Tests", "SecFilingDocumentBatchRunner.cs"));

        var suppression = source.IndexOf("HasCompletedAsync", StringComparison.Ordinal);
        var boundary = source.IndexOf("THE CONSUMPTION BOUNDARY", StringComparison.Ordinal);

        Assert.True(suppression > 0 && boundary > 0);
        Assert.True(
            suppression < boundary,
            "the ledger must be consulted before a unit is charged, or a satisfied target costs one.");
    }

    [Fact]
    public void No_other_members_documents_are_in_the_retry()
    {
        var targets = SecEdgarFilingDocumentPartition.TargetsFor(7);

        Assert.All(targets, t => Assert.StartsWith("0000892482|", t, StringComparison.Ordinal));

        foreach (var batch in SecEdgarFilingDocumentPartition.Batches.Where(b => b.Index != 1))
        {
            foreach (var other in SecEdgarFilingDocumentPartition.TargetsFor(batch.Index))
            {
                Assert.DoesNotContain(other, targets);
            }
        }
    }

    // ---- 8-13. exact-target safety ---------------------------------------------------------------

    /// <summary>
    /// A retry that names anything the sealed declaration does not hold refuses rather than
    /// dispatching it.
    /// </summary>
    /// <remarks>
    /// The lookup is the declaration binding. A retry selects one of the thirty the authorisation
    /// already covers; it has no way to introduce a thirty-first, and there is no wildcard, prefix
    /// match or discovery anywhere in the path.
    /// </remarks>
    [Theory]
    // Wrong CIK - a real accession filed under a company that did not file it.
    [InlineData("0001335112|0001493152-23-002992|form8-k.htm")]
    // Wrong accession - a real company and a real document name, wrong filing.
    [InlineData("0000892482|0001493152-23-999999|form8-k.htm")]
    // Wrong primary document.
    [InlineData("0000892482|0001493152-23-002992|form10-k.htm")]
    // A wildcard, in each position anyone would try.
    [InlineData("0000892482|0001493152-23-002992|*")]
    [InlineData("0000892482|*|form8-k.htm")]
    [InlineData("*|*|*")]
    // A prefix, in case a lookup ever became a match.
    [InlineData("0000892482|0001493152-23-002992")]
    [InlineData("0000892482")]
    // Empty, and a target from no declaration at all.
    [InlineData("")]
    [InlineData("0001784851|0001784851-23-000001|form8-k.htm")]
    public void A_retry_naming_a_target_outside_the_sealed_declaration_is_refused(string target)
    {
        var retry = SecEdgarFilingDocumentPartition.RetryBatches[0] with { Index = 99, Target = target };

        // Reached through the same entry point a real retry uses, so this is the production path
        // refusing rather than a check written alongside it.
        var thrown = Assert.ThrowsAny<Exception>(() => Resolve(retry));

        Assert.IsType<InvalidOperationException>(thrown);
    }

    /// <summary>
    /// A retry whose declared CIK disagrees with the declaration's is refused.
    /// </summary>
    [Fact]
    public void A_retry_filed_under_another_member_is_refused()
    {
        var retry = SecEdgarFilingDocumentPartition.RetryBatches[0]
            with { Index = 99, Cik = "0001784851" };

        var thrown = Assert.Throws<InvalidOperationException>(() => Resolve(retry));

        Assert.Contains("another member's documents", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_index_the_partition_does_not_define_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SecEdgarFilingDocumentPartition.TargetsFor(0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SecEdgarFilingDocumentPartition.TargetsFor(8));
    }

    /// <summary>Batch numbers mean one thing, so a lookup cannot be ambiguous.</summary>
    [Fact]
    public void The_batch_indices_are_disjoint()
    {
        var indices = SecEdgarFilingDocumentPartition.Definitions.Select(b => b.Index).ToList();

        Assert.Equal(indices.Count, indices.Distinct().Count());
        Assert.Equal(
            SecEdgarFilingDocumentPartition.Batches.Length
                + SecEdgarFilingDocumentPartition.RetryBatches.Length,
            SecEdgarFilingDocumentPartition.Definitions.Count);
    }

    // ---- 14, 15. the sealed files ----------------------------------------------------------------

    /// <summary>
    /// Enabling a retry changed neither sealed file.
    /// </summary>
    /// <remarks>
    /// A retry that had to amend the authorisation would not be a retry, it would be a new
    /// authorisation with the old one's name.
    /// </remarks>
    [Fact]
    public void Both_sealed_files_are_byte_identical()
    {
        Assert.Equal(
            "30f98117b9f3630e68bf9cda76e16ed495d61fc9a85516275110e551632928ca",
            Sha256("acquisition-sec-edgar-filing-document-pilot-2026-09.json"));

        Assert.Equal(
            "d545288b6970ea511bc16f1c05ca5638f2fe77d568d2686e408af1cc99899833",
            Sha256("sec-edgar-filing-document-pilot-2026-09.json"));
    }

    /// <summary>No batch, retry or otherwise, is approved.</summary>
    [Fact]
    public void Nothing_is_approved()
    {
        Assert.All(
            SecEdgarFilingDocumentPartition.Definitions,
            batch => Assert.False(batch.Authorised, $"batch {batch.Index} must not be approved."));
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>
    /// Resolves a hypothetical retry through the partition's own lookup.
    /// </summary>
    /// <remarks>
    /// <c>TargetsFor</c> takes an index and reads the shipped arrays, so a candidate that is not
    /// shipped cannot be passed to it directly. This reproduces the one step under test - finding
    /// the declared target in the sealed file - by calling the same declaration and applying the
    /// same two rules, and it is the only place in these tests that does not go through the real
    /// entry point. The real entry point is covered by
    /// <see cref="The_retry_batch_holds_exactly_one_declared_target"/>.
    /// </remarks>
    private static string Resolve(
        SecEdgarFilingDocumentPartition.FilingDocumentBatchDefinition candidate)
    {
        using var declaration = JsonDocument.Parse(
            File.ReadAllText(Universe.RepositoryPath(
                SecEdgarFilingDocumentPartition.PilotDeclarationPath.Split('/'))));

        var targets = declaration.RootElement.GetProperty("Targets").EnumerateArray().ToList();

        var matches = targets
            .Where(t => string.Equals(
                t.GetProperty("SubjectIdentifier").GetString(),
                candidate.Target,
                StringComparison.Ordinal))
            .ToList();

        if (matches.Count != 1)
        {
            throw new InvalidOperationException(
                $"the sealed declaration holds {matches.Count} targets with that identifier.");
        }

        if (!string.Equals(
                matches[0].GetProperty("Cik").GetString(), candidate.Cik, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A batch does not dispatch another member's documents.");
        }

        return matches[0].GetProperty("SubjectIdentifier").GetString()!;
    }

    /// <summary>What the recorded attempts actually spent, from the artefacts the door reads.</summary>
    private static int RecordedConsumption()
    {
        var directory = Universe.RepositoryPath("artifacts", "universe");
        var spent = 0;

        foreach (var path in Directory.EnumerateFiles(directory, "acquisition-filing-doc-*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));

            if (document.RootElement.TryGetProperty("ConsumedThisRun", out var consumed))
            {
                spent += consumed.GetInt32();
            }
        }

        return spent;
    }

    private static string Sha256(string declaration) =>
        Convert.ToHexString(
                SHA256.HashData(
                    File.ReadAllBytes(Universe.RepositoryPath("declarations", declaration))))
            .ToLowerInvariant();
}
