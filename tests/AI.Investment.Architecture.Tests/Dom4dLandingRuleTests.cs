using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep DOM-4D a landing stage: the existing seam, no network, no new architecture.
/// </summary>
/// <remarks>
/// DOM-4D is the first stage in a long while that writes domain rows rather than evidence, and the
/// temptations are correspondingly different: a direct <c>DbSet.Add</c> is quicker than a proposal, a
/// quotient is easier to carry than two halves, and a ticker is easier to key on than a SecurityId.
/// Each of those shortcuts is what the seam and the <c>@2</c> contract exist to prevent, so each is a
/// rule here rather than a convention.
/// </remarks>
public sealed class Dom4dLandingRuleTests
{
    private const string LandingTest = "tests/AI.Investment.Integration.Tests/CorporateActions/Dom4dLandingTests.cs";

    private static string Source()
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), LandingTest.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), LandingTest);

        return File.ReadAllText(path);
    }

    /// <summary>The whole landing goes through the DOM-2 seam, with nothing written beside it.</summary>
    [Fact]
    public void Landing_goes_through_the_existing_safety_seam()
    {
        var source = Source();

        foreach (var required in new[]
        {
            "CorporateActionCandidateV2",
            "CorporateActionV2Rule.Validate",
            "CorporateActionTranslation.TranslateV2",
            "ActionProposal.Create",
            "Gateway(context, authorization)",
            ".DispatchAsync(",
            "store.AppendAsync(action",
            "new PolicyEngine()",
            "KillSwitchState.Disengaged",
            "new EfAuditSink(context)",
            "new EfIdempotencyStore(context)",
        })
        {
            Assert.Contains(required, source, StringComparison.Ordinal);
        }

        // The append happens INSIDE the dispatch, so the seam cannot be stepped around.
        var dispatch = source.IndexOf(".DispatchAsync(", StringComparison.Ordinal);
        var append = source.IndexOf("store.AppendAsync(action", StringComparison.Ordinal);

        Assert.True(dispatch > 0 && append > dispatch, "the append must sit inside the gateway dispatch");
    }

    /// <summary>No corporate action is written by any route that bypasses the store.</summary>
    [Fact]
    public void Nothing_writes_a_corporate_action_directly()
    {
        var source = Source();

        foreach (var forbidden in new[]
        {
            "Set<CorporateAction>().Add",
            "Set<CorporateAction>().AddRange",
            ".Add(action)",
            "FromSqlRaw",
            "FromSqlInterpolated",
            "ExecuteSqlRaw",
            "ExecuteSqlInterpolated",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The ratio is two halves from the archive, and nothing divides.
    /// </summary>
    /// <remarks>
    /// 53 of the 65 are reverse splits, which is exactly the population where a quotient loses the
    /// value - DOM-1 found 1-for-22 stored as 0.0454545454545455, which multiplied by 22 is not one.
    /// </remarks>
    [Fact]
    public void The_ratio_is_never_a_quotient()
    {
        var source = Source();

        Assert.Contains("landing.Ratio.Numerator", source, StringComparison.Ordinal);
        Assert.Contains("landing.Ratio.Denominator", source, StringComparison.Ordinal);
        Assert.Contains("DurableSplitArchive.Read()", source, StringComparison.Ordinal);

        // No division of the halves anywhere, and no @1 quotient field in sight.
        Assert.DoesNotContain("Numerator / ", source, StringComparison.Ordinal);
        Assert.DoesNotContain("/ landing.Ratio.Denominator", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RatioNewSharesPerOldShare", source, StringComparison.Ordinal);
    }

    /// <summary>An action is keyed by SecurityId, never by a ticker.</summary>
    [Fact]
    public void An_action_is_keyed_by_security_id()
    {
        var source = Source();

        Assert.Contains("Assert.Equal(landing.SecurityId, action.SecurityId)", source, StringComparison.Ordinal);
        Assert.Contains("ActionTarget.Create(\"Security\", action.SecurityId.ToString())", source, StringComparison.Ordinal);

        // The vendor symbol appears as a source RECORD id - provenance - and never as the identity.
        Assert.Contains("SourceRecordId", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ActionTarget.Create(\"Ticker\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ActionTarget.Create(\"Symbol\"", source, StringComparison.Ordinal);
    }

    /// <summary>Provenance and identity sources stay apart.</summary>
    [Fact]
    public void Event_provenance_and_identifier_source_are_not_conflated()
    {
        var source = Source();

        // The event's provenance is eodhd-splits; the identifier resolution uses eodhd-eod or sec-edgar.
        Assert.Contains("EodhdSplits,", source, StringComparison.Ordinal);
        Assert.Contains("SecurityIdentifierKind.VendorSymbol, VendorSymbol, EodhdEod", source, StringComparison.Ordinal);
        Assert.Contains("SecurityIdentifierKind.Ticker, IssuerClaims[0].Value, SecEdgar", source, StringComparison.Ordinal);

        // The splits source is never handed to the resolver as an identifier source.
        Assert.DoesNotContain("ResolveAsync(SecurityIdentifierKind.VendorSymbol, symbol, EodhdSplits", source, StringComparison.Ordinal);
        Assert.DoesNotContain(", EodhdSplits, PublishedAt", source, StringComparison.Ordinal);
    }

    /// <summary>DOM-4D contacts no provider and touches no production database.</summary>
    [Fact]
    public void Nothing_reaches_a_provider_or_production()
    {
        var source = Source();

        foreach (var forbidden in new[]
        {
            "IDataProvider",
            "FetchAsync",
            "HttpClient",
            "AddInfrastructure",
            "ai_investment;",
            "Providers:",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }
    }

    /// <summary>Gate 6 is untouched: the landing stage names none of its machinery.</summary>
    [Fact]
    public void Gate_six_is_not_integrated_by_this_stage()
    {
        var source = Source();

        foreach (var forbidden in new[]
        {
            "GateSix",
            "Gate6",
            "CoverageGate",
            "FaultTwo",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }

        // The split-source precedence and the Gate-6 evaluator are not edited by this stage either.
        var evaluator = Path.Combine(
            RawArchiveRoot.Anchor(),
            "src",
            "AI.Investment.Application",
            "CorporateActions",
            "SplitAdjustmentDetermination.cs");

        Assert.True(File.Exists(evaluator));

        // DOM-4D uses the determination pipeline; it does not redefine it.
        Assert.Contains("SplitAdjustmentPlan.Build", source, StringComparison.Ordinal);
        Assert.Contains("SplitAdjustmentDetermination.From", source, StringComparison.Ordinal);
        Assert.DoesNotContain("class SplitAdjustment", source, StringComparison.Ordinal);
    }
}
