using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-6A's rules: the lifecycle policy cannot be bypassed, and the consolidation cannot write.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A lifecycle policy enforced in one place is one refactor away from not being enforced.</strong>
/// The guard lives in <c>AppDbContext.GuardWrites</c>, which is the single seam every persistence
/// write passes through. These rules keep the policy there, keep its two refusals restrictive, and
/// keep the aggregates from growing the mutators that would make the guard moot.
/// </para>
/// <para>
/// <strong>And DOM-6A is a verification stage.</strong> It reads production and writes nothing, which
/// is a property of its code rather than of how it happened to be run.
/// </para>
/// </remarks>
public sealed class Dom6aReferenceModelRuleTests
{
    private const string Context = "src/AI.Investment.Infrastructure/Persistence/AppDbContext.cs";

    private const string Company = "src/AI.Investment.Domain/Companies/Company.cs";

    private const string Security = "src/AI.Investment.Domain/Securities/Security.cs";

    private const string Verification = "tests/AI.Investment.Api.Tests/Gate6Dom6aProductionVerificationTests.cs";

    private const string Baseline = "declarations/production-baseline-dom6a.json";

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    /// <summary>A file's lines with its <c>//</c> comments removed.</summary>
    /// <remarks>
    /// A guard that explains what it refuses names the thing it refuses. Scanning the prose would make
    /// the explanation the offence, so the scan sees code only.
    /// </remarks>
    private static string Code(string relative) => string.Join(
        '\n',
        Source(relative).Split('\n').Select(line =>
        {
            var comment = line.IndexOf("//", StringComparison.Ordinal);

            return comment >= 0 ? line[..comment] : line;
        }));

    // ---- the guard ---------------------------------------------------------------------------

    /// <summary>The lifecycle policy is enforced in the one seam every write passes through.</summary>
    [Fact]
    public void The_lifecycle_policy_is_enforced_in_the_write_guard()
    {
        var code = Code(Context);

        Assert.Contains("IsReferenceIdentityRecord", code, StringComparison.Ordinal);
        Assert.Contains("IsIdentityFieldChange", code, StringComparison.Ordinal);
        Assert.Contains("rewrittenReferenceIdentity", code, StringComparison.Ordinal);

        // It refuses deletion and identity change, and nothing wider.
        Assert.Contains("e.State == EntityState.Deleted || IsIdentityFieldChange(e)", code, StringComparison.Ordinal);

        // It runs before the authorisation early-return, so an open window does not exempt it - the
        // same ordering the audit and evidence rules above it rely on.
        Assert.True(
            code.IndexOf("rewrittenReferenceIdentity", StringComparison.Ordinal)
                < code.IndexOf("if (_writeAuthorization.IsAuthorized)", StringComparison.Ordinal),
            "the lifecycle refusal must be evaluated whether or not an action is authorised");
    }

    /// <summary>
    /// The identity-critical fields are exactly the two the baseline declares, and no more.
    /// </summary>
    /// <remarks>
    /// Narrowness is the point. Listing a descriptive field here would freeze a Company that the
    /// architecture deliberately keeps current-state; omitting one of these two would let a rename
    /// operation quietly re-point evidence.
    /// </remarks>
    [Fact]
    public void The_identity_critical_fields_are_the_declared_ones()
    {
        var code = Code(Context);

        Assert.Contains("Company => new[] { nameof(Company.Cik) }", code, StringComparison.Ordinal);
        Assert.Contains("Security => new[] { nameof(Security.CompanyId) }", code, StringComparison.Ordinal);

        // Descriptive fields are not frozen.
        foreach (var descriptive in new[] { "nameof(Company.Name)", "nameof(Company.Sector)", "nameof(Company.Description)" })
        {
            Assert.DoesNotContain(descriptive, code, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Company and Security were deliberately not added to the append-only set.
    /// </summary>
    /// <remarks>
    /// The decision DOM-5C left open and DOM-6A closed the other way. Adding them wholesale would have
    /// been the obvious move and the wrong one: it would forbid the rename the architecture explicitly
    /// permits, and it would answer a reference-model question inside a guard predicate.
    /// </remarks>
    [Fact]
    public void Reference_aggregates_are_not_swept_into_the_append_only_set()
    {
        var code = Code(Context);

        var referenceDataType = code[code.IndexOf("IsReferenceDataType(Type? rootOwner)", StringComparison.Ordinal)..];
        var body = referenceDataType[..referenceDataType.IndexOf(';', StringComparison.Ordinal)];

        Assert.DoesNotContain("typeof(Company)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(Security)", body, StringComparison.Ordinal);

        // The append-only entity list does not name them either.
        Assert.Contains("entry.Entity is ListingEvent or Universe or UniverseMembership or SecurityIdentifier", code, StringComparison.Ordinal);
    }

    // ---- the aggregates ----------------------------------------------------------------------

    /// <summary>Neither aggregate grows an operation that would make the guard beside the point.</summary>
    /// <remarks>
    /// The guard closes the persistence path. These keep the domain path closed too, so the two cannot
    /// drift into disagreeing about what is allowed.
    /// </remarks>
    [Fact]
    public void Neither_aggregate_offers_an_identity_changing_operation()
    {
        var company = Code(Company);
        var security = Code(Security);

        // No CIK mutator: it is assigned once, in Create.
        Assert.DoesNotContain("public void ChangeCik", company, StringComparison.Ordinal);
        Assert.DoesNotContain("public void SetCik", company, StringComparison.Ordinal);
        Assert.Equal(1, company.Split("Cik = ", StringSplitOptions.None).Length - 1);

        // A Security has no mutator at all except the append-only assertion.
        Assert.Contains("public void AssertIdentifier", security, StringComparison.Ordinal);
        Assert.DoesNotContain("public void ChangeCompany", security, StringComparison.Ordinal);
        Assert.DoesNotContain("public void Rename", security, StringComparison.Ordinal);
        Assert.DoesNotContain("_identifiers.Remove", security, StringComparison.Ordinal);
        Assert.DoesNotContain("_identifiers.Clear", security, StringComparison.Ordinal);

        // The ticker never came back to Company. DOM-4's decision, still held.
        Assert.DoesNotContain("public void ChangeListing", company, StringComparison.Ordinal);
        Assert.DoesNotContain("public string Ticker", company, StringComparison.Ordinal);
        Assert.DoesNotContain("public string Exchange", company, StringComparison.Ordinal);
    }

    /// <summary>The Company stays current-state: no version, no validity interval.</summary>
    /// <remarks>
    /// Making Company temporal is a separate decision with its own gate, and the aggregate says so.
    /// This makes the absence checkable rather than a matter of nobody having got round to it.
    /// </remarks>
    [Fact]
    public void The_company_is_not_quietly_made_temporal()
    {
        var company = Code(Company);

        foreach (var temporal in new[] { "ValidFrom", "ValidTo", "public int Version", "SupersededBy", "AsOfUtc" })
        {
            Assert.DoesNotContain(temporal, company, StringComparison.Ordinal);
        }

        Assert.False(
            Dom6aBaseline().Contains("\"CompanyTemporal\": true", StringComparison.Ordinal),
            "the baseline must not declare Company temporal while the aggregate is not");
    }

    // ---- the stage ---------------------------------------------------------------------------

    /// <summary>The production verification reads and cannot write.</summary>
    [Fact]
    public void The_production_verification_is_read_only()
    {
        var code = Code(Verification);

        // It requires a read-only session and checks the server agrees.
        Assert.Contains("default_transaction_read_only=on", code, StringComparison.Ordinal);
        Assert.Contains("current_setting('transaction_read_only')", code, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "SaveChanges", "AppendAsync", "MaterializeAsync", "SecurityMasterMaterializer",
            "ActionGateway", "ExecuteSqlRaw", "DispatchAsync", "IDataProvider", "HttpClient",
            "MigrateAsync", "EnsureCreated",
        })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.Ordinal);
        }

        // It reuses the one comparator rather than composing a split set of its own.
        Assert.Contains("Gate6ShadowModes.ComposeByIdentity", code, StringComparison.Ordinal);
        Assert.Contains("GateSixFaultTwoEvaluation.Evaluate", code, StringComparison.Ordinal);
        Assert.Contains("SplitAdjustmentPlan.Build", code, StringComparison.Ordinal);
    }

    /// <summary>The baseline cannot be edited into claiming completeness or authorising a cutover.</summary>
    [Fact]
    public void The_baseline_cannot_claim_completeness_or_authorise_a_cutover()
    {
        var baseline = Dom6aBaseline();

        foreach (var forbidden in new[]
        {
            "\"GlobalIdentityComplete\": true",
            "\"Gate6RelevantIdentityComplete\": true",
            "\"CorporateActionCoverageComplete\": true",
            "\"NewOnlyBitIdentical\": true",
            "\"ModeChangeAuthorised\": true",
            "\"Mode\": \"NewOnly\"",
            "\"Mode\": \"HybridShadow\"",
        })
        {
            Assert.DoesNotContain(forbidden, baseline, StringComparison.Ordinal);
        }

        Assert.Contains("\"Gate6RelevantUnresolved\": 23", baseline, StringComparison.Ordinal);
        Assert.Contains("\"Mode\": \"CurrentLegacy\"", baseline, StringComparison.Ordinal);
    }

    private static string Dom6aBaseline() => Source(Baseline);
}
