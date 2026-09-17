using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep the SEC canary a canary: 24 CIKs, one endpoint, no retry, no EODHD.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A canary is only worth running if its scope is a property of the code.</strong> The point
/// of 24 requests is to learn a size and a rate cheaply; a tool that could quietly become 762 would
/// have spent the budget the measurement was meant to inform.
/// </para>
/// <para>
/// The tool lives outside the solution, so it is read as source - the same approach DOM-3E, DOM-3F
/// and DOM-3G took, and for the same reason: what is forbidden is a way of writing the code.
/// </para>
/// </remarks>
public sealed class CanaryRuleTests
{
    private const string ToolRelativePath = "tools/dom3h-canary/Program.cs";

    /// <summary>The source with comment lines removed, so a rule reads code rather than prose.</summary>
    private static string CodeOnly(string source) =>
        string.Join(
            '\n',
            source.Split('\n').Where(line =>
            {
                var trimmed = line.TrimStart();

                return !trimmed.StartsWith("//", StringComparison.Ordinal)
                    && !trimmed.StartsWith("///", StringComparison.Ordinal)
                    && !trimmed.StartsWith('*');
            }));

    private static string ToolSource()
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), ToolRelativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), ToolRelativePath);

        return File.ReadAllText(path);
    }

    /// <summary>Twenty-four is a literal the tool checks against, not a number it derives.</summary>
    [Fact]
    public void The_canary_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedCiks = 24", source, StringComparison.Ordinal);
        Assert.Contains("MaxDispatches = 24", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedCiks", source, StringComparison.Ordinal);
        Assert.Contains("sent >= MaxDispatches", source, StringComparison.Ordinal);

        // 762 must appear nowhere: the tool reads a sealed 24-CIK declaration and cannot enumerate
        // the category even if something asked it to.
        Assert.DoesNotContain("762", source, StringComparison.Ordinal);
    }

    /// <summary>Only the submissions endpoint is reachable, and only for a ten-digit CIK.</summary>
    [Fact]
    public void Only_the_submissions_endpoint_can_be_requested()
    {
        var source = ToolSource();

        Assert.Contains("DataCategory.CompanyProfile", source, StringComparison.Ordinal);
        Assert.Contains("submissions/CIK", source, StringComparison.Ordinal);
        Assert.Contains("target.Cik.Length != 10", source, StringComparison.Ordinal);

        // Comments are stripped first. The tool's own remarks explain why DOM-3F's companyfacts
        // projection was wrong, and a rule that could not tell an explanation from a call would
        // punish the file for documenting itself.
        var code = CodeOnly(source);

        // No other SEC endpoint or category is constructible from this tool.
        Assert.DoesNotContain("companyfacts", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FinancialStatements", code, StringComparison.Ordinal);
        Assert.DoesNotContain("RegulatoryFilingDocuments", code, StringComparison.Ordinal);
        Assert.DoesNotContain("MarketWideDisclosure", code, StringComparison.Ordinal);
        Assert.DoesNotContain("frames", code, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>EODHD is not registered, so a price request has nowhere to go.</summary>
    [Fact]
    public void No_eodhd_connector_is_registered()
    {
        var source = ToolSource();

        Assert.Contains("[\"Providers:Eodhd:Enabled\"] = \"false\"", source, StringComparison.Ordinal);
        Assert.Contains("An EODHD connector is registered and DOM-3H authorises no EODHD request", source, StringComparison.Ordinal);

        // And the tool cannot construct a price request even if a connector appeared: it never names
        // the category.
        Assert.DoesNotContain("DataCategory.MarketPrices", CodeOnly(source), StringComparison.Ordinal);
        Assert.DoesNotContain("eodhd-eod", CodeOnly(source), StringComparison.Ordinal);
    }

    /// <summary>Nothing retries, and no middleware can retry behind the tool's back.</summary>
    [Fact]
    public void Nothing_retries_a_request()
    {
        var source = ToolSource();

        Assert.Contains("Recorded, never repeated.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Polly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RetryAsync", source, StringComparison.Ordinal);

        var registration = File.ReadAllText(Path.Combine(
            RawArchiveRoot.Anchor(),
            "src",
            "AI.Investment.Infrastructure",
            "DependencyInjection.cs"));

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
    [Fact]
    public void Every_outbound_request_is_counted()
    {
        var source = ToolSource();

        Assert.Contains("ConfigureHttpClientDefaults", source, StringComparison.Ordinal);
        Assert.Contains("DispatchCounterHandler", source, StringComparison.Ordinal);
    }

    /// <summary>Storage is proved before the first request, and bytes land externally.</summary>
    [Fact]
    public void Storage_is_proved_first_and_bytes_land_externally()
    {
        var source = ToolSource();

        var preflight = source.IndexOf("preflight.RunAsync(OperationByteCeiling)", StringComparison.Ordinal);
        var fetch = source.IndexOf("provider.FetchAsync(request)", StringComparison.Ordinal);

        Assert.True(preflight > 0 && fetch > 0);
        Assert.True(preflight < fetch, "the preflight must appear before the first fetch");

        Assert.Contains("nameof(RawEvidenceStorageClass.ExternalDurable)", source, StringComparison.Ordinal);
        Assert.Contains("archive.WriteAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.ReadAsync", source, StringComparison.Ordinal);
        Assert.Contains("dom3h_no_database", source, StringComparison.Ordinal);

        Assert.DoesNotContain("IDataAcquisition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("INormalizationPipeline", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IngestionGateway", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// A returned document is compared against every missing hash for its CIK, and only by hash.
    /// </summary>
    [Fact]
    public void Recovery_is_decided_only_by_hash_and_covers_every_missing_hash_for_the_cik()
    {
        var source = ToolSource();

        Assert.Contains("target.MissingExpectedHashes.Contains(returned, StringComparer.Ordinal)", source, StringComparison.Ordinal);
        Assert.Contains("target.OtherMissingForSubject.Contains(returned, StringComparer.Ordinal)", source, StringComparison.Ordinal);
        Assert.Contains("\"NewEvidenceDifferentBytes\"", source, StringComparison.Ordinal);
    }
}
