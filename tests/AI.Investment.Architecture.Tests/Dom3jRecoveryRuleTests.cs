using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep the DOM-3J recovery bounded: seven targets, frames only, no retry, no EODHD.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This tool builds its entire request from a string in the loss ledger.</strong> A market-wide
/// frame is addressed by <c>taxonomy/concept/unit/period</c> and by nothing else - no CIK, no window,
/// no date - so every path segment is read rather than chosen. That is what makes the stage honest,
/// and it is also the risk: one edited field in a declaration would point the tool anywhere under the
/// frames endpoint. The path is therefore rebuilt from the subject and refused if the two disagree,
/// and that reconstruction is asserted here rather than trusted.
/// </para>
/// <para>
/// The tool lives outside the solution and is read as source, the way DOM-3E through DOM-3I were,
/// because what is forbidden here is a way of writing the code.
/// </para>
/// </remarks>
public sealed class Dom3jRecoveryRuleTests
{
    private const string ToolRelativePath = "tools/dom3j-recovery/Program.cs";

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

    /// <summary>Seven is a literal the tool checks against, not a number it derives.</summary>
    [Fact]
    public void The_recovery_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedTargets = 7", source, StringComparison.Ordinal);
        Assert.Contains("MaxDispatches = 7", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedTargets", source, StringComparison.Ordinal);
        Assert.Contains("sent >= MaxDispatches", source, StringComparison.Ordinal);

        // An eighth target cannot be reached even by editing the declaration: the count guard runs
        // before the composition is built, so a declaration of eight stops before a socket exists.
        var guard = source.IndexOf("targets.Count != AuthorisedTargets", StringComparison.Ordinal);
        var compose = source.IndexOf("services.AddInfrastructure(configuration)", StringComparison.Ordinal);

        Assert.True(guard > 0 && compose > 0);
        Assert.True(guard < compose, "the target-count guard must precede the composition");
    }

    /// <summary>Only the frames endpoint is reachable, and only for a four-segment subject.</summary>
    [Fact]
    public void Only_the_frames_endpoint_can_be_requested()
    {
        var source = ToolSource();

        Assert.Contains("DataCategory.MarketWideDisclosure", source, StringComparison.Ordinal);
        Assert.Contains("api/xbrl/frames/", source, StringComparison.Ordinal);
        Assert.Contains("IngestionSubject.Create(\"Period\"", source, StringComparison.Ordinal);

        var code = CodeOnly(source);

        // No other SEC endpoint or category is constructible. companyfacts belongs to DOM-3I and
        // submissions to DOM-3H; neither is nameable from here.
        Assert.DoesNotContain("companyfacts", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("submissions", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FinancialStatements", code, StringComparison.Ordinal);
        Assert.DoesNotContain("CompanyProfile", code, StringComparison.Ordinal);
        Assert.DoesNotContain("RegulatoryFilingDocuments", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// A declared path that its own subject does not imply is refused before anything is sent.
    /// </summary>
    /// <remarks>
    /// The one rule this stage needed that no earlier stage did. DOM-3H and DOM-3I built a path from a
    /// ten-digit CIK, which is nearly impossible to point somewhere unintended; a frames path is four
    /// free-text segments, so the declaration could carry any path at all unless the tool rebuilds it.
    /// </remarks>
    [Fact]
    public void A_request_path_must_rebuild_from_its_own_subject()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("PathMatchesSubject", code, StringComparison.Ordinal);
        Assert.Contains("segments.Length != 4", code, StringComparison.Ordinal);
        Assert.Contains("char.IsAsciiLetterOrDigit(c) || c == '-'", code, StringComparison.Ordinal);
        Assert.Contains("$\"api/xbrl/frames/{segments[0]}/{segments[1]}/{segments[2]}/{segments[3]}.json\"", code, StringComparison.Ordinal);

        // And the check gates the run rather than merely reporting.
        Assert.Contains("!PathMatchesSubject(target)", code, StringComparison.Ordinal);
        Assert.Contains("that does not rebuild from their own subject", ToolSource(), StringComparison.Ordinal);
    }

    /// <summary>EODHD is not registered, so a price request has nowhere to go.</summary>
    [Fact]
    public void No_eodhd_connector_is_registered()
    {
        var source = ToolSource();

        Assert.Contains("[\"Providers:Eodhd:Enabled\"] = \"false\"", source, StringComparison.Ordinal);
        Assert.Contains("An EODHD connector is registered and DOM-3J authorises no EODHD request", source, StringComparison.Ordinal);

        Assert.DoesNotContain("DataCategory.MarketPrices", CodeOnly(source), StringComparison.Ordinal);
        Assert.DoesNotContain("eodhd-eod", CodeOnly(source), StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing retries, and no middleware can retry behind the tool's back.
    /// </summary>
    /// <remarks>
    /// A 429 and a 5xx are not special-cased, and that is the point: every provider failure lands in
    /// one catch that records and moves on, so there is no branch where a status could acquire a
    /// second attempt. The absence of resilience middleware is checked from the registration itself,
    /// because a handler added there would retry without the tool knowing.
    /// </remarks>
    [Fact]
    public void Nothing_retries_a_request()
    {
        var source = ToolSource();

        Assert.Contains("Recorded, never repeated.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Polly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RetryAsync", source, StringComparison.Ordinal);

        var code = CodeOnly(source);

        // No status-specific branch exists that could become a retry.
        Assert.DoesNotContain("429", code, StringComparison.Ordinal);
        Assert.DoesNotContain("TooManyRequests", code, StringComparison.Ordinal);
        Assert.DoesNotContain("StatusCode", code, StringComparison.Ordinal);

        // Exactly one provider dispatch appears in the source.
        Assert.Equal(1, code.Split("provider.FetchAsync(request)").Length - 1);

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

    /// <summary>An unreconstructible target sends nothing.</summary>
    [Fact]
    public void An_unreconstructible_target_is_never_dispatched()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("target.Reconstructibility != \"Reconstructible\"", code, StringComparison.Ordinal);
        Assert.Contains("\"RequestNotReconstructible\"", code, StringComparison.Ordinal);

        // The skip comes before the dispatch counter is incremented, so it cannot spend budget.
        var skip = code.IndexOf("target.Reconstructibility != \"Reconstructible\"", StringComparison.Ordinal);
        var fetch = code.IndexOf("provider.FetchAsync(request)", StringComparison.Ordinal);

        Assert.True(skip > 0 && fetch > 0 && skip < fetch);

        // And only reconstructible targets enter the frozen execution manifest.
        Assert.Contains("ExecutionDigest(dispatchable)", code, StringComparison.Ordinal);
        Assert.Contains("target.Reconstructibility == \"Reconstructible\"", code, StringComparison.Ordinal);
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

        Assert.Contains("OperationByteCeiling = 256L * 1024 * 1024", source, StringComparison.Ordinal);
        Assert.Contains("nameof(RawEvidenceStorageClass.ExternalDurable)", source, StringComparison.Ordinal);
        Assert.Contains("archive.WriteAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.ReadAsync", source, StringComparison.Ordinal);
        Assert.Contains("dom3j_no_database", source, StringComparison.Ordinal);

        Assert.DoesNotContain("IDataAcquisition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("INormalizationPipeline", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IngestionGateway", source, StringComparison.Ordinal);
    }

    /// <summary>One returned hash closes at most one loss, whoever else might claim it.</summary>
    [Fact]
    public void A_returned_hash_can_close_at_most_one_loss()
    {
        var code = CodeOnly(ToolSource());

        // The claim is taken atomically: a hash enters `claimed` in the same expression that decides
        // the outcome, so a second response matching it cannot also be an exact recovery.
        Assert.Contains("relevant.TryGetValue(returned, out var closesSubject) && claimed.Add(returned)", code, StringComparison.Ordinal);
        Assert.Contains("alreadyRecovered.Contains(returned) || claimed.Contains(returned)", code, StringComparison.Ordinal);
        Assert.Contains("\"DuplicateOfExistingRecovery\"", code, StringComparison.Ordinal);
        Assert.Contains("\"NewEvidenceDifferentBytes\"", code, StringComparison.Ordinal);

        // The already-recovered set is derived from the declarations, including DOM-3I's.
        Assert.Contains("raw-evidence-recovery-dom3i-sec-financialstatements.json", code, StringComparison.Ordinal);
        Assert.Contains("IncidentalExactRecoveries", code, StringComparison.Ordinal);
    }
}
