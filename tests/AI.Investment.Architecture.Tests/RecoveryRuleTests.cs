using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep a recovery probe a probe: bounded, additive, and unable to rewrite history.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The danger in recovering evidence is not failing - it is succeeding untidily.</strong> A
/// tool that can fetch a document that looks like a lost one is a tool that can quietly replace the
/// record of the loss with the record of a download. DOM-3E's answer is that SHA-256 equality is the
/// only thing that closes anything, that everything else is stored as new evidence under its own
/// address, and that the loss ledger is never edited at all.
/// </para>
/// <para>
/// These assert the shape of the tool that did it. It lives outside the solution and is read as
/// source, which is crude and proportionate: what is forbidden is a way of writing the code.
/// </para>
/// </remarks>
public sealed class RecoveryRuleTests
{
    private const string ToolRelativePath = "tools/dom3e-recovery/Program.cs";

    private static string ToolSource()
    {
        var path = Path.Combine(
            RawArchiveRoot.Anchor(),
            ToolRelativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), ToolRelativePath);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// The probe cannot write to a database, so it cannot rewrite quarantine history or normalise.
    /// </summary>
    /// <remarks>
    /// Structural rather than procedural: the tool composes the real services against a deliberately
    /// unreachable connection string. A store it cannot open is a store it cannot damage, and that
    /// holds however the code above it changes.
    /// </remarks>
    [Fact]
    public void The_recovery_probe_cannot_reach_a_database()
    {
        var source = ToolSource();

        Assert.Contains("UnreachableDatabase", source, StringComparison.Ordinal);
        Assert.Contains("dom3e_no_database", source, StringComparison.Ordinal);

        // The acquisition contract writes an ingestion run and then normalises. The probe must not
        // use it: it answers "can we get the bytes back", and a fresh download must not become a fact.
        Assert.DoesNotContain("IDataAcquisition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("INormalizationPipeline", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IngestionGateway", source, StringComparison.Ordinal);
    }

    /// <summary>The probe never deletes or rewrites an archived object.</summary>
    [Fact]
    public void The_recovery_probe_never_deletes_or_overwrites_evidence()
    {
        var source = ToolSource();

        Assert.DoesNotContain("DeleteAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Delete", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Move", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllBytes", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Bytes reach the durable archive before anything reads their content.
    /// </summary>
    /// <remarks>
    /// DOM-3D's ordering, applied to a tool that acquires: the archive root is the durable one, the
    /// store is the DOM-3D writer, and no synthetic-fixture escape hatch is declared - so a root that
    /// a build regenerates would be refused rather than used.
    /// </remarks>
    [Fact]
    public void The_recovery_probe_stores_durably_before_it_compares()
    {
        var source = ToolSource();

        Assert.Contains("DurableEvidenceRoot.RepositoryRelativePath", source, StringComparison.Ordinal);
        Assert.Contains("archive.StoreAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.RetrieveAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SyntheticFixtureArchive", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Byte equality is the only thing that can be called a recovery.
    /// </summary>
    /// <remarks>
    /// The outcome is decided by comparing the expected hash to the stored hash and by nothing else.
    /// No length, no record count, no date range and no similarity score appears in that decision;
    /// semantic comparison is recorded beside the outcome, never inside it.
    /// </remarks>
    [Fact]
    public void Only_a_hash_comparison_can_produce_an_exact_recovery()
    {
        var source = ToolSource();

        Assert.Contains("target.ExpectedSha256, stored.Value, StringComparison.Ordinal", source, StringComparison.Ordinal);
        Assert.Contains("exact ? \"ExactRecovery\" : \"NewEvidenceDifferentBytes\"", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// The scope is a constant, not something the tool can talk itself into widening.
    /// </summary>
    /// <remarks>
    /// The authorised count and the dispatch ceiling are literals compared against what the target
    /// manifest holds, and the manifest's digest is re-verified before any of it is believed. There
    /// is no path from "43 recovered" to "now do the other 1,526": nothing in the tool reads the
    /// loss ledger at all.
    /// </remarks>
    [Fact]
    public void The_recovery_probe_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedTargets = 43", source, StringComparison.Ordinal);
        Assert.Contains("MaxDispatches = 43", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedTargets", source, StringComparison.Ordinal);
        Assert.Contains("dispatches.Count > MaxDispatches", source, StringComparison.Ordinal);

        // It reads a sealed target manifest, never the ledger, so it cannot enumerate the 1,569.
        Assert.DoesNotContain("raw-evidence-loss-ledger", source, StringComparison.Ordinal);
        Assert.DoesNotContain("1569", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// A failed request is recorded, never repeated.
    /// </summary>
    /// <remarks>
    /// Waiting for a rate-limit permit is deliberately not a retry - no request has been sent - and
    /// it is the only loop the dispatch path contains that can run more than once per target.
    /// </remarks>
    [Fact]
    public void The_recovery_probe_never_retries_a_request()
    {
        var source = ToolSource();

        Assert.Contains("Recorded, never repeated.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Polly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RetryAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("maxRetries", source, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A provider message that could carry a credential is withheld rather than recorded.</summary>
    [Fact]
    public void The_recovery_probe_cannot_record_a_credential()
    {
        var source = ToolSource();

        Assert.Contains("message withheld: it contains a credential", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey =", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ContactEmail\"] =", source, StringComparison.Ordinal);
    }
}
