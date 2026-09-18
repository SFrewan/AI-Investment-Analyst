using System.Reflection;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Coverage;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-4F's rules: a second extraction contract, and nothing else loosened to fit it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The danger of a fallback is that it becomes a licence.</strong> Reading a printed table is
/// a narrow, exact addition; the failure mode is that "read what the page says" drifts into "work out
/// what the page means". These rules hold the line by name: no similarity, no scoring, no model, and a
/// header list that must be matched exactly.
/// </para>
/// <para>
/// <strong>And identity stays where it was.</strong> A CIK still identifies a Company, a ticker is
/// still never resolved to a CIK, no CorporateAction is landed by this stage, and Gate 6 is untouched.
/// </para>
/// </remarks>
public sealed class Dom4fIdentityRuleTests
{
    private const string Contract = "src/AI.Investment.Infrastructure/Normalization/SecCoverPageTableParser.cs";

    private const string Reader = "src/AI.Investment.Infrastructure/Normalization/SecCoverPageInstrumentReader.cs";

    private const string Claim = "src/AI.Investment.Application/Evidence/InstrumentEvidenceClaim.cs";

    private const string Tool = "tools/dom4f-identity/Program.cs";

    private const string Acquisition = "tools/dom4f-identity/Acquire.cs";

    private const string HeldPass = "tools/dom4f-identity/Held.cs";

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// The file with its comments removed, so a rule scans code rather than the prose forbidding it.
    /// </summary>
    /// <remarks>
    /// Written after the first version of these rules failed on its own documentation: a file that
    /// explains why it never uses a similarity measure contains the word "similarity", and a
    /// declaration key named <c>DOM4FGate6RelevantGapDigest</c> contains "Gate6". A rule that fires on
    /// an explanation of itself teaches authors to delete the explanation, which is the opposite of
    /// what it is for.
    /// </remarks>
    private static string Code(string relative)
    {
        var lines = Source(relative).Split('\n');
        var code = new List<string>(lines.Length);
        var block = false;

        foreach (var line in lines)
        {
            var text = line;

            if (block)
            {
                var close = text.IndexOf("*/", StringComparison.Ordinal);

                if (close < 0)
                {
                    continue;
                }

                text = text[(close + 2)..];
                block = false;
            }

            var open = text.IndexOf("/*", StringComparison.Ordinal);

            if (open >= 0)
            {
                text = text[..open];
                block = true;
            }

            var slashes = text.IndexOf("//", StringComparison.Ordinal);

            if (slashes >= 0)
            {
                text = text[..slashes];
            }

            if (text.Trim().Length > 0)
            {
                code.Add(text);
            }
        }

        return string.Join('\n', code);
    }

    /// <summary>
    /// The table contract matches headers exactly and scores nothing.
    /// </summary>
    /// <remarks>
    /// The words below are the ones a fuzzy implementation reaches for. None may appear in the parser,
    /// and the canonical header lists must be exact-match arrays rather than patterns.
    /// </remarks>
    [Fact]
    public void The_table_contract_contains_no_fuzzy_matching()
    {
        foreach (var file in new[] { Contract, Reader, Claim })
        {
            var source = Code(file);

            foreach (var forbidden in new[]
            {
                "Levenshtein",
                "similarity",
                "Similarity",
                "fuzzy",
                "Fuzzy",
                "embedding",
                "Embedding",
                "nearest",
                "Nearest",
                "score",
                "Score",
                "StartsWith(header",
                "IndexOf(header",
            })
            {
                Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
            }
        }

        // The headers are lists matched exactly, and the contract carries a version that must move with them.
        Assert.Equal("StructuredCoverPageTable@1", SecCoverPageTableParser.ContractId);
        Assert.NotEmpty(SecCoverPageTableParser.TitleHeaders);
        Assert.NotEmpty(SecCoverPageTableParser.SymbolHeaders);
        Assert.NotEmpty(SecCoverPageTableParser.ExchangeHeaders);

        foreach (var header in SecCoverPageTableParser.TitleHeaders
            .Concat(SecCoverPageTableParser.SymbolHeaders)
            .Concat(SecCoverPageTableParser.ExchangeHeaders)
            .Concat(SecCoverPageTableParser.NoneTokens))
        {
            // A canonical header is already canonical: no case folding or trimming is left to do.
            Assert.Equal(InstrumentEvidenceClaim.Canonical(header), header);
        }
    }

    /// <summary>
    /// A row's title and symbol are read from the same row, by fixed column index.
    /// </summary>
    /// <remarks>
    /// The failure this prevents is the one that turns instrument evidence back into issuer evidence:
    /// taking the first title on the page and the first symbol on the page and calling them one class.
    /// </remarks>
    [Fact]
    public void The_row_is_the_instrument()
    {
        var source = Source(Contract);

        Assert.Contains("cells[titleColumn]", source, StringComparison.Ordinal);
        Assert.Contains("cells[symbolColumn]", source, StringComparison.Ordinal);
        Assert.Contains("cells[exchangeColumn]", source, StringComparison.Ordinal);

        // A row whose cells do not line up with the header's is refused rather than read.
        Assert.Contains("MalformedRowStructure", source, StringComparison.Ordinal);
        Assert.Contains("cells.Count != width", source, StringComparison.Ordinal);
        Assert.Contains("cell.Spans", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing in the identity path turns a ticker into a CIK, or a CIK into a Security.
    /// </summary>
    [Fact]
    public void Identity_is_never_inferred()
    {
        foreach (var file in new[] { Contract, Reader, Claim, Tool, Acquisition, HeldPass })
        {
            var source = Code(file);

            foreach (var forbidden in new[]
            {
                "companyTickers",
                "TickerToCik",
                "CikToSecurity",
                "lookupTicker",
                "SecurityId",
            })
            {
                Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
            }
        }

        // The CIK travels on a claim as the issuer it was filed under, and is compared as such.
        Assert.Contains("Cik", typeof(InstrumentEvidenceClaim).GetProperties().Select(property => property.Name));
    }

    /// <summary>DOM-4F contacts one source, spends a bounded number of requests, and never retries.</summary>
    [Fact]
    public void The_acquisition_is_bounded_and_single_sourced()
    {
        var source = Code(Acquisition);

        Assert.Contains("HardDispatchCeiling", source, StringComparison.Ordinal);
        Assert.Contains("sec-edgar", source, StringComparison.Ordinal);
        Assert.Contains("Providers:Eodhd:Enabled\"] = \"false\"", source, StringComparison.Ordinal);
        Assert.Contains("preflight.RunAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.WriteAsync", source, StringComparison.Ordinal);
        Assert.Contains("archive.ReadAsync", source, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "eodhd-eod",
            "eodhd-splits",
            "frames/",
            "Retry",
            "retryCount",
            "Polly",
            "WaitAndRetry",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }

        // Raw first, inside the one place a provider is called: fetch, store, read back, only then parse.
        var fetch = source.IndexOf("provider.FetchAsync", StringComparison.Ordinal);

        Assert.True(fetch > 0, "the acquisition must call the provider exactly where the rule can see it");

        var loop = source[fetch..];

        var write = loop.IndexOf("archive.WriteAsync", StringComparison.Ordinal);
        var read = loop.IndexOf("archive.ReadAsync", StringComparison.Ordinal);
        var parse = loop.IndexOf("SecCoverPageInstrumentReader.Read", StringComparison.Ordinal);

        Assert.True(write > 0, "the provider's bytes must go to the durable store");
        Assert.True(read > write, "the bytes must be read back from the store before use");
        Assert.True(parse > read, "nothing may be parsed before the stored bytes are read back");

        Assert.Equal(80, Program_HardDispatchCeiling());
    }

    /// <summary>DOM-4F lands no CorporateAction and changes no Gate 6 behaviour.</summary>
    [Fact]
    public void Nothing_here_lands_an_action_or_moves_gate_six()
    {
        foreach (var file in new[] { Contract, Reader, Claim, Tool, Acquisition, HeldPass })
        {
            var source = Code(file);

            foreach (var forbidden in new[]
            {
                "CorporateActionCandidateV2",
                "EfCorporateActionStore",
                "SplitAdjustment",
                "GateSixFaultTwoEvaluation",
                "Gate6SplitMode",
                "Gate6ShadowModes",
                "CoverageEvaluation.Evaluate",
                "Database=ai_investment;",
            })
            {
                Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
            }
        }

        // And the coverage evaluator still cannot see an instrument claim.
        var offenders = typeof(CoverageEvaluation).Assembly.GetTypes()
            .Where(type => type.Namespace == "AI.Investment.Domain.Coverage")
            .SelectMany(type => type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType)))
            .Where(type => type.Name.Contains("Instrument", StringComparison.Ordinal))
            .Select(type => type.FullName!)
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>The tool writes no domain row: its database is unreachable by construction.</summary>
    [Fact]
    public void The_tool_reaches_no_database()
    {
        var source = Code(Acquisition);

        Assert.Contains("dom4f_no_database", source, StringComparison.Ordinal);
        Assert.Contains("Port=1", source, StringComparison.Ordinal);

        foreach (var forbidden in new[] { "AppDbContext", "SaveChangesAsync", "DbSet", "Migrate(" })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Form 6-K is never requested to prove a Section 12(b) symbol.
    /// </summary>
    /// <remarks>
    /// A foreign private issuer files 6-Ks constantly, so the nearest filing to almost any event is
    /// one - and none of them carries a cover registration table. Requesting one spends a dispatch on
    /// a question the form cannot answer, which is why the form list is a closed array.
    /// </remarks>
    [Fact]
    public void A_form_without_a_cover_table_is_never_requested()
    {
        var source = Source(HeldPass);

        Assert.Contains("CoverBearingForms", source, StringComparison.Ordinal);
        Assert.Contains("\"20-F\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"6-K\"", source, StringComparison.Ordinal);
    }

    private static int Program_HardDispatchCeiling()
    {
        var source = Source(Tool);
        var marker = "internal const int HardDispatchCeiling = ";
        var at = source.IndexOf(marker, StringComparison.Ordinal);

        Assert.True(at > 0, "the tool must state its own hard dispatch ceiling");

        var value = source[(at + marker.Length)..];

        return int.Parse(new string([.. value.TakeWhile(char.IsDigit)]), System.Globalization.CultureInfo.InvariantCulture);
    }
}
