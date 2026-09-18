using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep DOM-4A an identity canary: twelve symbols, issuer evidence only, no shortcuts.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The whole stage turns on one refusal.</strong> A CIK identifies a Company and never a
/// Security, because one issuer may register several classes - and the tempting shortcut is exactly
/// the one that would close the gap fastest. Fifty-three of the fifty-eight unresolved symbols have a
/// confident CIK sitting right there. So the rules below are less about scope than about making the
/// shortcut unwritable.
/// </para>
/// <para>
/// The tool lives outside the solution and is read as source, the way DOM-3E through DOM-3J were.
/// </para>
/// </remarks>
public sealed class Dom4aIdentityRuleTests
{
    private const string ToolRelativePath = "tools/dom4a-identity/Program.cs";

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

    // ---- authorisation ------------------------------------------------------------------------

    /// <summary>Twelve is a literal the tool checks against, and a thirteenth stops the run.</summary>
    [Fact]
    public void The_canary_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedSymbols = 12", source, StringComparison.Ordinal);
        Assert.Contains("targets.Count != AuthorisedSymbols", source, StringComparison.Ordinal);

        // The ceiling is the declaration's own per-symbol budgets summed, so a declaration cannot
        // raise its ceiling without raising the budgets a reader can see.
        Assert.Contains("maxDispatches != targets.Sum(target => target.MaxDispatches)", source, StringComparison.Ordinal);
        Assert.Contains("sent >= maxDispatches", source, StringComparison.Ordinal);

        // Both guards run before the composition exists, so an over-wide declaration never reaches a socket.
        var count = source.IndexOf("targets.Count != AuthorisedSymbols", StringComparison.Ordinal);
        var ceiling = source.IndexOf("maxDispatches != targets.Sum", StringComparison.Ordinal);
        var compose = source.IndexOf("services.AddInfrastructure(configuration)", StringComparison.Ordinal);

        Assert.True(count > 0 && ceiling > 0 && compose > 0);
        Assert.True(count < compose && ceiling < compose);

        // The wider populations are unnameable: 76 unresolved candidates, 58 unresolved symbols.
        var code = CodeOnly(source);

        Assert.DoesNotContain("= 76", code, StringComparison.Ordinal);
        Assert.DoesNotContain("= 58", code, StringComparison.Ordinal);
    }

    /// <summary>Only the two planned SEC categories are constructible, and no recovery endpoint is.</summary>
    [Fact]
    public void Only_the_planned_endpoints_can_be_requested()
    {
        var source = ToolSource();
        var code = CodeOnly(source);

        Assert.Contains("DataCategory.CompanyProfile", source, StringComparison.Ordinal);
        Assert.Contains("DataCategory.RegulatoryFilingDocuments", source, StringComparison.Ordinal);

        // Nothing from the paused recovery campaign, and no search or lookup of any kind.
        Assert.DoesNotContain("companyfacts", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("frames", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DataCategory.FinancialStatements", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DataCategory.MarketWideDisclosure", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DataCategory.MarketPrices", code, StringComparison.Ordinal);

        // The vendor SOURCE IDS, not the word "eodhd": the tool names the vendor three times, and all
        // three are the guard that refuses to run if an EODHD connector is registered at all. A rule
        // that could not tell a guard from a request would punish the tool for defending itself.
        Assert.DoesNotContain("eodhd-eod", code, StringComparison.Ordinal);
        Assert.DoesNotContain("eodhd-splits", code, StringComparison.Ordinal);
        Assert.DoesNotContain("full-text", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("company_tickers", code, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>EODHD is not registered, so a price request has nowhere to go.</summary>
    [Fact]
    public void No_eodhd_connector_is_registered()
    {
        var source = ToolSource();

        Assert.Contains("[\"Providers:Eodhd:Enabled\"] = \"false\"", source, StringComparison.Ordinal);
        Assert.Contains("An EODHD connector is registered and DOM-4A authorises no EODHD request", source, StringComparison.Ordinal);
    }

    // ---- the identity standard ------------------------------------------------------------------

    /// <summary>
    /// A CIK is never turned into a Security, and a ticker is never turned into an identity.
    /// </summary>
    /// <remarks>
    /// The tool carries a CIK on every target, because a CIK is how a request is addressed. What it
    /// must never do is treat that CIK, or the symbol it came with, as the answer. Instrument identity
    /// arrives only through <c>dei:Security12bTitle</c> under an XBRL context, and the assertions here
    /// check that the outcome is computed from those facts and from nothing else.
    /// </remarks>
    [Fact]
    public void Instrument_identity_comes_only_from_issuer_stated_class_facts()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("dei:Security12bTitle", code, StringComparison.Ordinal);
        Assert.Contains("dei:TradingSymbol", code, StringComparison.Ordinal);
        Assert.Contains("xbrldi:explicitMember", code, StringComparison.Ordinal);

        // The class member is carried on the claim, so two classes in one document stay two.
        Assert.Contains("ClassClaim(", code, StringComparison.Ordinal);
        Assert.Contains("string Member", code, StringComparison.Ordinal);

        // An outcome is never derived from the CIK or from the vendor symbol alone.
        Assert.DoesNotContain("IdentityProven\" : \"", code, StringComparison.Ordinal);
        Assert.Contains("matching.Count == 0", code, StringComparison.Ordinal);
        Assert.Contains("distinctClasses.Count > 1", code, StringComparison.Ordinal);
    }

    /// <summary>Nothing scores, ranks, or picks a likeliest instrument.</summary>
    [Fact]
    public void No_confidence_threshold_or_fuzzy_match_exists()
    {
        var code = CodeOnly(ToolSource());

        foreach (var forbidden in new[]
        {
            "Confidence",
            "Levenshtein",
            "Similarity",
            "Distance",
            "Score",
            "Threshold",
            "StartsWith(bare",
            "Contains(bare",
        })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
        }

        // The symbol test is ordinal equality, and the ambiguous branch refuses rather than choosing.
        Assert.Contains("string.Equals(entry.Claim.Symbol, bare, StringComparison.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("\"AmbiguousInstrument\"", code, StringComparison.Ordinal);
    }

    /// <summary>Validity needs two dated statements, and is never open-ended or borrowed.</summary>
    [Fact]
    public void Validity_requires_both_endpoints_to_be_dated_issuer_statements()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("lower.Count > 0 && upper.Count > 0", code, StringComparison.Ordinal);
        Assert.Contains("\"InsufficientHistoricalValidity\"", code, StringComparison.Ordinal);

        // The bounds are the anchors' own filing dates.
        Assert.Contains("before!.FilingDate", code, StringComparison.Ordinal);
        Assert.Contains("after!.FilingDate", code, StringComparison.Ordinal);

        // Never the acquisition window, and never "now".
        Assert.DoesNotContain("validFrom = DateTime.UtcNow", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DateOnly.FromDateTime(DateTime.UtcNow)", code, StringComparison.Ordinal);
    }

    /// <summary>Anchors are chosen by date, deterministically, with a stated tie-break.</summary>
    [Fact]
    public void Anchor_selection_is_deterministic()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("pointer.FilingDate <= target.EarliestEvent", code, StringComparison.Ordinal);
        Assert.Contains("pointer.FilingDate >= target.LatestEvent", code, StringComparison.Ordinal);
        Assert.Contains("ThenBy(pointer => pointer.Accession, StringComparer.Ordinal)", code, StringComparison.Ordinal);

        // A viewer-rendered primary document is skipped rather than rewritten, and a filing without
        // inline XBRL is skipped rather than scraped.
        Assert.Contains("primary.Contains('/', StringComparison.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("isInlineXBRL", code, StringComparison.Ordinal);
    }

    // ---- boundaries ----------------------------------------------------------------------------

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

    /// <summary>Storage is proved first, bytes land externally, and the database is unreachable.</summary>
    [Fact]
    public void Storage_is_proved_first_and_nothing_can_reach_production()
    {
        var source = ToolSource();

        var preflight = source.IndexOf("preflight.RunAsync(OperationByteCeiling)", StringComparison.Ordinal);
        var fetch = source.IndexOf("provider.FetchAsync(", StringComparison.Ordinal);

        Assert.True(preflight > 0 && fetch > 0);
        Assert.True(preflight < fetch, "the preflight must appear before the first fetch");

        Assert.Contains("nameof(RawEvidenceStorageClass.ExternalDurable)", source, StringComparison.Ordinal);
        Assert.Contains("archive.WriteAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.ReadAsync", source, StringComparison.Ordinal);
        Assert.Contains("dom4a_no_database", source, StringComparison.Ordinal);

        // Raw bytes are parsed only after they are stored and read back.
        var write = source.IndexOf("archive.WriteAsync(response.Payload", StringComparison.Ordinal);
        var parse = source.IndexOf("ExtractClassClaims(text)", StringComparison.Ordinal);

        Assert.True(write > 0 && parse > 0 && write < parse, "evidence is extracted only from bytes already stored");
    }

    /// <summary>DOM-4A lands no corporate action and writes no security itself.</summary>
    [Fact]
    public void The_tool_lands_no_corporate_action_and_persists_no_identity()
    {
        var source = ToolSource();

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
