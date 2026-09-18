using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep DOM-4B bounded: 43 symbols, a hard ceiling, issuer evidence only.
/// </summary>
/// <remarks>
/// DOM-4B is the first identity stage large enough for a mistake to be expensive - 43 symbols with a
/// ladder apiece - so the ceiling is checked twice: once against the declaration's own arithmetic and
/// once against a literal that no declaration can raise.
/// </remarks>
public sealed class Dom4bIdentityRuleTests
{
    private const string ToolRelativePath = "tools/dom4b-identity/Program.cs";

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

    /// <summary>The scope and both ceilings are properties of the code.</summary>
    [Fact]
    public void The_expansion_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedSymbols = 43", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedSymbols", source, StringComparison.Ordinal);
        Assert.Contains("maxDispatches != targets.Sum(target => target.MaxDispatches)", source, StringComparison.Ordinal);
        Assert.Contains("sent >= maxDispatches", source, StringComparison.Ordinal);

        // The independent stop: a declaration cannot raise this by raising its own numbers.
        Assert.Contains("maxDispatches > hardCeiling", source, StringComparison.Ordinal);
        Assert.Contains("HardSafetyCeiling", source, StringComparison.Ordinal);

        var ceiling = source.IndexOf("maxDispatches > hardCeiling", StringComparison.Ordinal);
        var compose = source.IndexOf("services.AddInfrastructure(configuration)", StringComparison.Ordinal);

        Assert.True(ceiling > 0 && compose > 0 && ceiling < compose, "the ceiling check precedes the composition");
    }

    /// <summary>Only the two planned SEC categories are constructible.</summary>
    [Fact]
    public void Only_the_planned_endpoints_can_be_requested()
    {
        var source = ToolSource();
        var code = CodeOnly(source);

        Assert.Contains("DataCategory.CompanyProfile", source, StringComparison.Ordinal);
        Assert.Contains("DataCategory.RegulatoryFilingDocuments", source, StringComparison.Ordinal);

        Assert.DoesNotContain("companyfacts", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("frames", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DataCategory.FinancialStatements", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DataCategory.MarketWideDisclosure", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DataCategory.MarketPrices", code, StringComparison.Ordinal);
        Assert.DoesNotContain("eodhd-eod", code, StringComparison.Ordinal);
        Assert.DoesNotContain("company_tickers", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("full-text", code, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The ladder is bounded and ordered, and it stops as soon as it succeeds.</summary>
    [Fact]
    public void The_anchor_ladder_is_bounded_and_deterministic()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("Take(target.BeforeAttempts)", code, StringComparison.Ordinal);
        Assert.Contains("Take(target.AfterAttempts)", code, StringComparison.Ordinal);
        Assert.Contains("ThenBy(pointer => pointer.Accession, StringComparer.Ordinal)", code, StringComparison.Ordinal);

        // Ordered outward from the event in each direction, not by anything else.
        Assert.Contains("pointer.FilingDate <= target.EarliestEvent", code, StringComparison.Ordinal);
        Assert.Contains("pointer.FilingDate >= target.LatestEvent", code, StringComparison.Ordinal);
        Assert.Contains("OrderByDescending(pointer => pointer.FilingDate)", code, StringComparison.Ordinal);

        // A viewer rendering and a filing without inline XBRL are skipped, never rewritten or scraped.
        Assert.Contains("primary.Contains('/', StringComparison.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("isInlineXBRL", code, StringComparison.Ordinal);
    }

    /// <summary>Held evidence is used before anything is requested.</summary>
    [Fact]
    public void Held_evidence_is_reused_before_a_request_is_made()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("HeldSubmissionsAsync", code, StringComparison.Ordinal);
        Assert.Contains("HeldFilingDocumentsAsync", code, StringComparison.Ordinal);

        // Held documents are verified against their own address before they are trusted.
        Assert.Contains("Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()", code, StringComparison.Ordinal);

        // And the held pass runs before the ladder dispatches anything.
        var held = code.IndexOf("HeldFilingDocumentsAsync(repository, externalRoot, target.Cik)", StringComparison.Ordinal);
        var ladder = code.IndexOf("foreach (var (ladder, side) in", StringComparison.Ordinal);

        Assert.True(held > 0 && ladder > 0 && held < ladder);
    }

    /// <summary>Identity comes from tagged class facts, and nothing is scored or guessed.</summary>
    [Fact]
    public void Instrument_identity_is_deterministic_and_never_inferred()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("dei:Security12bTitle", code, StringComparison.Ordinal);
        Assert.Contains("dei:TradingSymbol", code, StringComparison.Ordinal);
        Assert.Contains("xbrldi:explicitMember", code, StringComparison.Ordinal);
        Assert.Contains("string.Equals(entry.Claim.Symbol, bare, StringComparison.Ordinal)", code, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "Confidence",
            "Levenshtein",
            "Similarity",
            "Threshold",
            "StartsWith(bare",
            "Contains(bare",
        })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
        }

        // Every refusal in the closed set is reachable and named.
        foreach (var outcome in new[]
        {
            "\"IdentityProven\"",
            "\"PartiallyProvenSomeEvents\"",
            "\"InsufficientHistoricalValidity\"",
            "\"AmbiguousInstrument\"",
            "\"ClassChangedAcrossAnchors\"",
            "\"SymbolChangedAcrossAnchors\"",
            "\"NoUsableTaggedFacts\"",
            "\"RequestFailed\"",
            "\"OtherExplicitRefusal\"",
        })
        {
            Assert.Contains(outcome, code, StringComparison.Ordinal);
        }
    }

    /// <summary>Resolution is decided per event, and the interval is never widened to reach one.</summary>
    [Fact]
    public void Resolution_is_decided_per_split_event()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("target.EventDates.Count(date => date >= validFrom && date <= validTo)", code, StringComparison.Ordinal);
        Assert.Contains("covered == target.EventDates.Count", code, StringComparison.Ordinal);
        Assert.Contains("covered > 0", code, StringComparison.Ordinal);

        // The bounds come from the statements obtained, not from a series, a window or a clock.
        Assert.Contains("validFrom = matching[0].Date", code, StringComparison.Ordinal);
        Assert.Contains("validTo = matching[^1].Date", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DateOnly.FromDateTime(DateTime.UtcNow)", code, StringComparison.Ordinal);
        Assert.DoesNotContain("SeriesFirstBarDate", code, StringComparison.Ordinal);
    }

    /// <summary>Nothing retries, and no middleware can retry behind the tool's back.</summary>
    [Fact]
    public void Nothing_retries_a_request()
    {
        var source = ToolSource();
        var code = CodeOnly(source);

        Assert.Contains("Recorded, never repeated.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Polly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RetryAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("StatusCode", code, StringComparison.Ordinal);
        Assert.DoesNotContain("TooManyRequests", code, StringComparison.Ordinal);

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

    /// <summary>Storage is proved first, and nothing can reach production or land an action.</summary>
    [Fact]
    public void Storage_is_proved_first_and_nothing_writes_anywhere_else()
    {
        var source = ToolSource();

        var preflight = source.IndexOf("preflight.RunAsync(OperationByteCeiling)", StringComparison.Ordinal);
        var fetch = source.IndexOf("provider.FetchAsync(", StringComparison.Ordinal);

        Assert.True(preflight > 0 && fetch > 0 && preflight < fetch);

        Assert.Contains("nameof(RawEvidenceStorageClass.ExternalDurable)", source, StringComparison.Ordinal);
        Assert.Contains("dom4b_no_database", source, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "CorporateAction",
            "corporate-action",
            "SecurityMasterMaterializer",
            "ISecurityRepository",
            "ICompanyRepository",
            "SaveChangesAsync",
            "AppDbContext",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }
}
