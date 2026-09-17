using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep the DOM-3I canary a canary: 24 CIKs, companyfacts only, no retry, no EODHD.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These documents are large.</strong> A companyfacts response has a measured median of
/// 3,573,448 bytes against a CompanyProfile one's 159,980, so a tool that could quietly widen from
/// 24 targets to 401 would move roughly 1.3 GB rather than the 86 MB the stage authorised. Scope has
/// to be a property of the code, not of the operator's intention.
/// </para>
/// <para>
/// The tool lives outside the solution and is read as source, the way DOM-3E through DOM-3H were,
/// because what is forbidden here is a way of writing the code.
/// </para>
/// </remarks>
public sealed class Dom3iCanaryRuleTests
{
    private const string ToolRelativePath = "tools/dom3i-canary/Program.cs";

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

        // The category size must appear nowhere: the tool reads a sealed 24-CIK declaration and
        // cannot enumerate the 401 even if something asked it to.
        Assert.DoesNotContain("401", CodeOnly(source), StringComparison.Ordinal);
        Assert.DoesNotContain("418", CodeOnly(source), StringComparison.Ordinal);
    }

    /// <summary>Only companyfacts is reachable, and only for a ten-digit CIK.</summary>
    [Fact]
    public void Only_the_companyfacts_endpoint_can_be_requested()
    {
        var source = ToolSource();

        Assert.Contains("DataCategory.FinancialStatements", source, StringComparison.Ordinal);
        Assert.Contains("api/xbrl/companyfacts/CIK", source, StringComparison.Ordinal);
        Assert.Contains("target.Cik.Length != 10", source, StringComparison.Ordinal);

        var code = CodeOnly(source);

        // No other SEC endpoint or category is constructible from this tool. submissions belongs to
        // DOM-3H and frames to a stage nobody has authorised.
        Assert.DoesNotContain("submissions", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CompanyProfile", code, StringComparison.Ordinal);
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
        Assert.Contains("An EODHD connector is registered and DOM-3I authorises no EODHD request", source, StringComparison.Ordinal);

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
        Assert.Contains("dom3i_no_database", source, StringComparison.Ordinal);

        Assert.DoesNotContain("IDataAcquisition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("INormalizationPipeline", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IngestionGateway", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// A returned document is classified against still-missing hashes only.
    /// </summary>
    /// <remarks>
    /// This rule exists because the tool once failed it. Its doc comment said already-recovered
    /// hashes were filtered out of each CIK's missing set and the code did no filtering, so two
    /// responses matching hashes DOM-3E had closed were reported as fresh incidental recoveries.
    /// The filter is now a property of the code and this asserts the code, not the comment.
    /// </remarks>
    [Fact]
    public void A_hash_an_earlier_stage_recovered_cannot_be_counted_again()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("target.MissingExpectedHashes.Contains(returned, StringComparer.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("target.OtherMissingForSubject.Contains(returned, StringComparer.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("alreadyRecovered.Contains(returned)", code, StringComparison.Ordinal);
        Assert.Contains("\"DuplicateOfExistingRecovery\"", code, StringComparison.Ordinal);
        Assert.Contains("\"NewEvidenceDifferentBytes\"", code, StringComparison.Ordinal);

        // The still-missing set is built with the filter applied, not merely consulted afterwards.
        Assert.Contains("alreadyRecovered.Contains(hash)", code, StringComparison.Ordinal);
        Assert.Contains("MissingBySubjectAsync(ledgerPath, alreadyRecovered)", code, StringComparison.Ordinal);
    }
}
