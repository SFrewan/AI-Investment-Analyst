using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep a bulk recovery bounded: scope it cannot widen, requests it cannot repeat.
/// </summary>
/// <remarks>
/// <para>
/// <strong>377 requests is where a probe becomes an operation.</strong> DOM-3E sent 25 and could be
/// read line by line; this sent 377 and cannot. What makes it reviewable is that the ceiling, the
/// allowlist and the absence of retry are properties of the code rather than of the run, and that is
/// what these assert.
/// </para>
/// <para>
/// The tool lives outside the solution, so it is read as source. Crude, and proportionate: what is
/// forbidden is a way of writing the code.
/// </para>
/// </remarks>
public sealed class BulkRecoveryRuleTests
{
    private const string ToolRelativePath = "tools/dom3g-recovery/Program.cs";

    private static string ToolSource()
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), ToolRelativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), ToolRelativePath);

        return File.ReadAllText(path);
    }

    /// <summary>The scope is a literal the tool compares against, not something it can talk itself into.</summary>
    [Fact]
    public void The_bulk_recovery_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedTargets = 377", source, StringComparison.Ordinal);
        Assert.Contains("MaxDispatches = 377", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedTargets", source, StringComparison.Ordinal);
        Assert.Contains("sent >= MaxDispatches", source, StringComparison.Ordinal);

        // It reads a sealed candidate declaration, never the loss ledger, so it cannot enumerate the
        // other 1,170 still-missing originals even if something asked it to.
        Assert.DoesNotContain("raw-evidence-loss-ledger", source, StringComparison.Ordinal);
    }

    /// <summary>Only EODHD market prices are in scope, and a foreign target is a refusal.</summary>
    [Fact]
    public void A_non_eodhd_target_is_refused_rather_than_skipped()
    {
        var source = ToolSource();

        Assert.Contains("target.Source != \"eodhd-eod\" || target.Category != \"MarketPrices\"", source, StringComparison.Ordinal);
        Assert.Contains("DOM-3G does not authorise", source, StringComparison.Ordinal);

        // And the SEC connector is not registered at all, so a SEC request has nowhere to go.
        Assert.Contains("[\"Providers:SecEdgar:Enabled\"] = \"false\"", source, StringComparison.Ordinal);
        Assert.Contains("A SEC connector is registered and DOM-3G authorises no SEC request", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing retries, and no transport middleware can retry behind the tool's back.
    /// </summary>
    /// <remarks>
    /// The second half matters as much as the first. A resilience handler on the client would turn one
    /// authorised dispatch into several actual requests without the tool ever knowing, so the absence
    /// of retry middleware is asserted across the whole infrastructure, not just here.
    /// </remarks>
    [Fact]
    public void Nothing_retries_a_request()
    {
        var source = ToolSource();

        Assert.Contains("Recorded, never repeated.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Polly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RetryAsync", source, StringComparison.Ordinal);

        var infrastructure = Path.Combine(
            RawArchiveRoot.Anchor(),
            "src",
            "AI.Investment.Infrastructure",
            "DependencyInjection.cs");

        var registration = File.ReadAllText(infrastructure);

        foreach (var forbidden in new[]
        {
            "AddPolicyHandler",
            "AddStandardResilienceHandler",
            "AddResilienceHandler",
            "AddTransientHttpErrorPolicy",
        })
        {
            Assert.DoesNotContain(forbidden, registration, StringComparison.Ordinal);
        }
    }

    /// <summary>Every outbound request is counted, on every client.</summary>
    /// <remarks>
    /// Installed with <c>ConfigureHttpClientDefaults</c> rather than on the one client the tool means
    /// to use, so a request made by something else is still seen. That is what makes the dispatch
    /// count in the declaration a measurement.
    /// </remarks>
    [Fact]
    public void Every_outbound_request_is_counted()
    {
        var source = ToolSource();

        Assert.Contains("ConfigureHttpClientDefaults", source, StringComparison.Ordinal);
        Assert.Contains("DispatchCounterHandler", source, StringComparison.Ordinal);
        Assert.Contains("HttpRequestCount", source, StringComparison.Ordinal);
    }

    /// <summary>The storage preflight runs before any provider is dispatched.</summary>
    [Fact]
    public void Storage_is_proved_before_the_first_request()
    {
        var source = ToolSource();

        var preflight = source.IndexOf("preflight.RunAsync(OperationByteCeiling)", StringComparison.Ordinal);
        var fetch = source.IndexOf("provider.FetchAsync(request)", StringComparison.Ordinal);

        Assert.True(preflight > 0, "the tool must run the storage preflight");
        Assert.True(fetch > 0, "the tool must fetch");
        Assert.True(preflight < fetch, "the preflight must appear before the first fetch");

        Assert.Contains("Bytes acquired now could not be durably kept, so none are fetched", source, StringComparison.Ordinal);
    }

    /// <summary>Bytes go to the external store, and nothing is normalised or written to a database.</summary>
    [Fact]
    public void Bytes_are_stored_externally_and_nothing_is_normalised()
    {
        var source = ToolSource();

        Assert.Contains("nameof(RawEvidenceStorageClass.ExternalDurable)", source, StringComparison.Ordinal);
        Assert.Contains("archive.WriteAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.ReadAsync", source, StringComparison.Ordinal);
        Assert.Contains("dom3g_no_database", source, StringComparison.Ordinal);

        Assert.DoesNotContain("IDataAcquisition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("INormalizationPipeline", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IngestionGateway", source, StringComparison.Ordinal);
    }

    /// <summary>Byte equality is the only thing that can be called a recovery.</summary>
    [Fact]
    public void Only_a_hash_comparison_can_produce_an_exact_recovery()
    {
        var source = ToolSource();

        Assert.Contains(
            "target.ExpectedSha256, stored.Address.ContentHash.Value, StringComparison.Ordinal",
            source,
            StringComparison.Ordinal);

        Assert.Contains("isExact ? \"ExactRecovery\" : \"NewEvidenceDifferentBytes\"", source, StringComparison.Ordinal);
    }

    /// <summary>A provider message that could carry a credential is withheld rather than recorded.</summary>
    [Fact]
    public void The_tool_cannot_record_a_credential()
    {
        var source = ToolSource();

        Assert.Contains("message withheld: it contains a credential", source, StringComparison.Ordinal);
        Assert.Contains("uri.AbsolutePath", source, StringComparison.Ordinal);

        // The query string carries EODHD's api_token, so it must never reach the record.
        Assert.DoesNotContain("uri.Query", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey =", source, StringComparison.Ordinal);
    }
}
