using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep DOM-4C a continuity probe: five cases, a derived window, quotable acceptance.
/// </summary>
/// <remarks>
/// The temptation this stage exists to resist is small and specific: two filings, one showing the old
/// symbol and one the new, look exactly like a rename. They are not evidence of one. The rules below
/// make the difference a property of the code - an accepted document must contain a sentence naming
/// both identifiers, and that sentence is recorded so a reader can check the machine's work.
/// </remarks>
public sealed class Dom4cContinuityRuleTests
{
    private const string ToolRelativePath = "tools/dom4c-continuity/Program.cs";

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

    /// <summary>Five cases and two ceilings, all properties of the code.</summary>
    [Fact]
    public void The_probe_cannot_widen_its_own_scope()
    {
        var source = ToolSource();

        Assert.Contains("AuthorisedCases = 5", source, StringComparison.Ordinal);
        Assert.Contains("HardDispatchCeiling = 40", source, StringComparison.Ordinal);
        Assert.Contains("cases.Count != AuthorisedCases", source, StringComparison.Ordinal);
        Assert.Contains("maxDispatches != cases.Sum(entry => entry.MaxDispatches)", source, StringComparison.Ordinal);
        Assert.Contains("maxDispatches > HardDispatchCeiling", source, StringComparison.Ordinal);
        Assert.Contains("sent >= maxDispatches", source, StringComparison.Ordinal);

        // Every guard runs before the composition exists.
        var compose = source.IndexOf("services.AddInfrastructure(configuration)", StringComparison.Ordinal);

        foreach (var guard in new[]
        {
            "cases.Count != AuthorisedCases",
            "maxDispatches > HardDispatchCeiling",
            "fall outside their own derived window",
        })
        {
            var index = source.IndexOf(guard, StringComparison.Ordinal);

            Assert.True(index > 0 && index < compose, guard);
        }
    }

    /// <summary>A request outside its own derived window stops the run.</summary>
    [Fact]
    public void Requests_are_bounded_by_the_derived_window()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("pair.entry.Boundary!.Value.DayNumber) > 21", code, StringComparison.Ordinal);
        Assert.Contains("entry.Requests.Count == 0", code, StringComparison.Ordinal);
        Assert.Contains("\"NoRelevantFiling\"", code, StringComparison.Ordinal);
    }

    /// <summary>Only the filing-document endpoint is constructible.</summary>
    [Fact]
    public void Only_the_filing_document_endpoint_can_be_requested()
    {
        var source = ToolSource();
        var code = CodeOnly(source);

        Assert.Contains("DataCategory.RegulatoryFilingDocuments", source, StringComparison.Ordinal);

        // Not even the submissions index: DOM-4B already holds one for every case.
        Assert.DoesNotContain("DataCategory.CompanyProfile", code, StringComparison.Ordinal);
        Assert.DoesNotContain("companyfacts", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("frames", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("company_tickers", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("full-text", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eodhd-eod", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// Acceptance is an equality test on a fixed phrase list, and the sentence is recorded.
    /// </summary>
    [Fact]
    public void Continuity_is_accepted_only_from_an_explicit_quotable_statement()
    {
        var code = CodeOnly(ToolSource());

        // Both identifiers must appear as standalone tokens in one window.
        Assert.Contains("(?<![A-Za-z0-9]){Regex.Escape(newIdentifier)}(?![A-Za-z0-9])", code, StringComparison.Ordinal);
        Assert.Contains("(?<![A-Za-z0-9]){Regex.Escape(oldIdentifier)}(?![A-Za-z0-9])", code, StringComparison.Ordinal);

        // A fixed phrase list decides, and the matched sentence is carried on the claim.
        Assert.Contains("ChangePhrases.FirstOrDefault", code, StringComparison.Ordinal);
        Assert.Contains("new ContinuityStatement(phrase, quote, match.Index)", code, StringComparison.Ordinal);
        Assert.Contains("\"NoContinuityStatement\"", code, StringComparison.Ordinal);

        // Nothing is scored, ranked or approximated.
        foreach (var forbidden in new[] { "Confidence", "Similarity", "Levenshtein", "Threshold", "Score" })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A class mismatch is a refusal, not a merge.</summary>
    [Fact]
    public void A_class_mismatch_refuses()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("\"ContinuityExplicitButClassMismatch\"", code, StringComparison.Ordinal);
        Assert.Contains("ClassAgrees(entry.TitleAtAnchors, title)", code, StringComparison.Ordinal);
        Assert.Contains("\"warrant\"", code, StringComparison.Ordinal);
        Assert.Contains("\"preferred\"", code, StringComparison.Ordinal);
        Assert.Contains("class\\s+([a-z])\\b", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// The transition date comes from the issuer's sentence, never from the filing date.
    /// </summary>
    [Fact]
    public void The_transition_date_is_never_the_filing_date()
    {
        var code = CodeOnly(ToolSource());

        Assert.Contains("StatedTransitionDate(quote)", code, StringComparison.Ordinal);
        Assert.Contains("TransitionMarkers", code, StringComparison.Ordinal);

        // The marker that a first draft lacked, and that a wrong boundary depended on.
        Assert.Contains("\"began on\"", code, StringComparison.Ordinal);

        // The extractor reads the quote and nothing else - no filing date, no clock.
        Assert.Contains("private static DateOnly? StatedTransitionDate(string quote)", code, StringComparison.Ordinal);
        Assert.DoesNotContain("StatedTransitionDate(request", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DateOnly.FromDateTime(DateTime.UtcNow)", code, StringComparison.Ordinal);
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

    /// <summary>Storage is proved first, and the tool writes nothing but evidence.</summary>
    [Fact]
    public void Storage_is_proved_first_and_nothing_else_is_written()
    {
        var source = ToolSource();

        var preflight = source.IndexOf("preflight.RunAsync(OperationByteCeiling)", StringComparison.Ordinal);
        var fetch = source.IndexOf("provider.FetchAsync(", StringComparison.Ordinal);
        var parse = source.IndexOf("FindContinuity(text", StringComparison.Ordinal);
        var read = source.IndexOf("archive.ReadAsync(stored.Address)", StringComparison.Ordinal);

        Assert.True(preflight > 0 && fetch > 0 && preflight < fetch);
        Assert.True(read > 0 && parse > 0 && read < parse, "continuity is read only from bytes already durable");

        Assert.Contains("dom4c_no_database", source, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "CorporateAction",
            "SecurityMasterMaterializer",
            "ISecurityRepository",
            "SaveChangesAsync",
            "AppDbContext",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The materializer takes a collection of issuer claims, and validates them as a set.
    /// </summary>
    /// <remarks>
    /// The API had to grow for a rename - one Security with an old and a new ticker - and the shape it
    /// grew into matters. A pair of nullable parameters would have made "old" and "new" positional
    /// concepts in a type that has no business knowing about renames; a collection with a validation
    /// rule keeps the domain meaning where it belongs, in the overlap check.
    /// </remarks>
    [Fact]
    public void The_materializer_accepts_a_validated_collection_of_issuer_claims()
    {
        var source = File.ReadAllText(Path.Combine(
            RawArchiveRoot.Anchor(),
            "src",
            "AI.Investment.Application",
            "Securities",
            "SecurityMasterMaterializer.cs"));

        Assert.Contains("IReadOnlyCollection<IssuerStatedIdentifier>? issuerStated = null", source, StringComparison.Ordinal);

        // No positional old/new hack.
        Assert.DoesNotContain("issuerStatedOld", source, StringComparison.Ordinal);
        Assert.DoesNotContain("issuerStatedNew", source, StringComparison.Ordinal);

        // The set is validated, and overlap is the rule that makes a rename boundary meaningful.
        Assert.Contains("private static string? Refuse(", source, StringComparison.Ordinal);
        Assert.Contains("first.ValidFrom <= second.ValidTo && second.ValidFrom <= first.ValidTo", source, StringComparison.Ordinal);
        Assert.Contains("ends before it begins", source, StringComparison.Ordinal);
        Assert.Contains("asserted twice", source, StringComparison.Ordinal);

        // Assertions are added, never replaced.
        Assert.Contains("security.AssertIdentifier(SecurityIdentifier.Assert(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoveIdentifier", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReplaceIdentifier", source, StringComparison.Ordinal);
    }
}
