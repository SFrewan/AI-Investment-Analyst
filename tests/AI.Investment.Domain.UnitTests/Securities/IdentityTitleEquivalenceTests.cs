using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Securities;

/// <summary>SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §3-4: formatting-only title equivalence, and the evidence quarantine.</summary>
public sealed class IdentityTitleEquivalenceTests
{
    private const string Good = "bd92f28321b21fb28028629e6f9fe3f21cd6c04b483c021f9667c5d2d72ecf91";
    private static readonly string Quarantined = EvidenceQuarantine.Digests.Order(StringComparer.Ordinal).First();
    private static readonly DateTime At = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Common Stock, par value $0.0001", "Common Stock, par value $0.0001 per share", "per-share-suffix")]
    [InlineData("Common Stock, par value $0.10 per share", "Common Stock, par value $0.1 per share", "decimal-format")]
    [InlineData("Common Stock, par value $.01", "Common Stock, par value $0.01", "decimal-format")]
    [InlineData("Common Stock, par value $0.01", "COMMON STOCK, Par Value $0.01", "capitalization")]
    [InlineData("Common Stock,  par value\t$0.01 ", "Common Stock, par value $0.01", "whitespace")]
    [InlineData("Common Stock, $0.001 par value per share", "Common Stock, par value $0.001 per share", "par-value-format")]
    [InlineData("Class A common stock, par value $0.01 per share", "Class A Common Stock (Par Value $0.01)", "capitalization,par-value-format,per-share-suffix")]
    [InlineData("Common Stock", "Common Stock", "")]
    public void Formatting_differences_are_equivalent_and_named(string left, string right, string normalizations)
    {
        var c = IdentityTitleEquivalence.Compare(left, right);
        Assert.Equal((true, IdentityTitleEquivalence.Equivalent, normalizations), (c.Equivalent, c.Reason, string.Join(',', c.Normalizations)));
        Assert.Equal((left, right), (c.LeftRaw, c.RightRaw));
        Assert.True(IdentityTitleEquivalence.Compare(right, left).Equivalent);
    }

    [Theory]
    [InlineData("Class A Common Stock, par value $0.01", "Class B Common Stock, par value $0.01", IdentityTitleEquivalence.ClassDesignationDiffers)]
    [InlineData("Class A Common Stock, par value $0.01", "Common Stock, par value $0.01", IdentityTitleEquivalence.ClassDesignationDiffers)]
    [InlineData("Common Stock, par value $0.001", "Common Stock, par value $0.00001", IdentityTitleEquivalence.ParValueDiffers)]
    [InlineData("Common Stock", "Common Stock, par value $0.001 per share", IdentityTitleEquivalence.ParValueMissing)]
    [InlineData("Common Stock, par value $0.01", "Common Shares, par value $0.01", IdentityTitleEquivalence.BaseTermDiffers)]
    [InlineData("Common Stock, par value $0.01", "Common Stock, par value €0.01", IdentityTitleEquivalence.OutsideGrammar)]
    [InlineData("Common Stock, par value $0.01", "Common Stock, par value C$0.01", IdentityTitleEquivalence.OutsideGrammar)]
    [InlineData("Common Stock, par value $0.01", "Common Stock, par value $0.01 (including attached preferred stock purchase rights)", IdentityTitleEquivalence.AttachedRights)]
    [InlineData("Common Stock, par value $0.01", "American Depositary Shares", IdentityTitleEquivalence.OutsideGrammar)]
    [InlineData("Common Stock, par value $0.01", "Preferred Stock, par value $0.01", IdentityTitleEquivalence.OutsideGrammar)]
    [InlineData("American Depositary Shares", "American Depositary Shares", IdentityTitleEquivalence.OutsideGrammar)]
    public void Every_other_difference_is_refused(string left, string right, string reason)
    {
        foreach (var c in new[] { IdentityTitleEquivalence.Compare(left, right), IdentityTitleEquivalence.Compare(right, left) })
        {
            Assert.Equal((false, reason), (c.Equivalent, c.Reason));
            Assert.Empty(c.Normalizations);
        }
    }

    [Fact]
    public void Quarantined_evidence_cannot_support_a_classification_or_an_issuer_status()
    {
        IcfDecision Decide(string sha) => InstrumentClassificationEngine.Decide(new(Guid.NewGuid(), [new("AIM", new(2025, 6, 12), new(2026, 3, 6), true)],
            [new("AIM", "Common Stock", new DateTime(2025, 6, 12, 20, 0, 0, DateTimeKind.Utc), new(2025, 6, 12), "a", sha, true, 1)], [], false, At));
        Assert.Equal(InstrumentClass.CommonEquity, Decide(Good).PersistedClass);
        Assert.Equal(InstrumentClass.Unknown, Decide(Quarantined).PersistedClass);

        Assert.True(IssuerStatusPolicy.Judge([new(IssuerStatus.OperatingCompany, At, Good, true)], At).Pass);
        Assert.Equal((false, IssuerStatusPolicy.Untrusted), IssuerStatusPolicy.Judge([new(IssuerStatus.OperatingCompany, At, Quarantined, true)], At));
    }

    [Fact]
    public void Quarantined_evidence_cannot_support_a_listing_a_source_capability_or_a_venue_name()
    {
        var id = SecurityId.New();
        var source = SourceId.Create("sec-edgar");
        var xnas = VenueId.Create("XNAS");
        var day = new DateOnly(2026, 12, 4);

        ListingSourceAssessment Assess(string evidence, string capability, string alias) => Assert.Single(ListingSourceEvaluator.Evaluate(id, day, At,
            [new(new ListingEvidence(id, null, "Nasdaq", ListingEvidenceKind.VenueStatusStatement, ListingStatus.Removed, "doc", evidence, true, source, SourceAuthority.Primary,
                At.AddDays(-3), At.AddDays(-2), day, ListingStatusProjector.EvidenceContractV2, ListingIdentityBasis.PersistedIdentifierInterval, day.AddDays(-30), day.AddDays(3), "r"),
                ListingStatementNature.EffectiveEvent, "rule")],
            [ListingSourceCatalog.Candidates.Single(c => c.SourceId == source) with { CapabilityEvidenceSha256 = capability }],
            [new VenueAliasMapping(source, "Nasdaq", xnas, MicLevel.Operating, xnas, SourceAuthority.Primary, day.AddDays(-30), day.AddDays(30), alias, At.AddDays(-5), VenueAliasCatalog.Version)], []).Statements);

        Assert.Equal(ListingStatusProjector.Admitted, Assess(Good, Good, Good).Disposition);
        Assert.Equal(ListingStatusProjector.EvidenceUntrusted, Assess(Quarantined, Good, Good).Disposition);
        Assert.Equal(ListingSourceEvaluator.CapabilityUnverified, Assess(Good, Quarantined, Good).Disposition);
        Assert.Equal(VenueAliasCatalog.Untrusted, Assess(Good, Good, Quarantined).Disposition);
    }
}