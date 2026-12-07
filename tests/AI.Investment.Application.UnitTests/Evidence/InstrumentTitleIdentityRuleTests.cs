using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §4: an equivalent title binds only with every other identity check.</summary>
public sealed class InstrumentTitleIdentityRuleTests
{
    private const string Member = "us-gaap:CommonStockMember";
    private static readonly DateOnly Through = new(2025, 1, 31);

    private static InstrumentEvidenceClaim Claim(string title, DateOnly filed, string cik = "0000000001", string symbol = "ABC", string? member = null, ContentHash? hash = null) =>
        new(hash ?? ContentHash.Compute(Encoding.UTF8.GetBytes(title)), InstrumentEvidenceClaim.SecEdgarSource, cik, filed, "acc", "doc", InstrumentExtractionContract.InlineXbrlInstrumentClaim,
            symbol, title, member, "Nasdaq", new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), "rule@1");

    private static readonly InstrumentEvidenceClaim Anchor = Claim("Common Stock, par value $0.01", new(2025, 1, 15));

    private static InstrumentEvidenceClaim Later(string cik = "0000000001", string symbol = "ABC", string? member = null, ContentHash? hash = null, string title = "Common Stock, par value $0.01 per share") =>
        Claim(title, new(2025, 6, 2), cik, symbol, member, hash);

    [Fact]
    public void An_equivalent_title_with_every_other_check_is_accepted_and_deterministic()
    {
        Assert.False(InstrumentEvidenceClaim.SameInstrument(Anchor, Later()));
        var first = InstrumentTitleIdentityRule.Assess(Anchor, Later(), Through, []);
        Assert.Equal((true, InstrumentTitleIdentityRule.Accepted), (first.Accepted, first.Reason));
        Assert.Equal((Anchor.SecurityTitle, Later().SecurityTitle), (first.Titles.LeftRaw, first.Titles.RightRaw));
        var again = InstrumentTitleIdentityRule.Assess(Anchor, Later(), Through, []);
        Assert.Equal((first.Reason, string.Join(',', first.Titles.Normalizations)), (again.Reason, string.Join(',', again.Titles.Normalizations)));
    }

    [Fact]
    public void A_matching_title_alone_is_never_an_identity()
    {
        Assert.Equal(InstrumentTitleIdentityRule.IssuerDiffers, InstrumentTitleIdentityRule.Assess(Anchor, Later(cik: "0000000002"), Through, []).Reason);
        Assert.Equal(InstrumentTitleIdentityRule.SymbolDiffers, InstrumentTitleIdentityRule.Assess(Anchor, Later(symbol: "XYZ"), Through, []).Reason);
    }

    [Fact]
    public void A_different_or_one_sided_class_member_is_refused()
    {
        var tagged = Anchor with { ClassMember = Member };
        Assert.True(InstrumentTitleIdentityRule.Assess(tagged, Later(member: Member), Through, []).Accepted);
        Assert.Equal(InstrumentTitleIdentityRule.ClassMemberDiffers, InstrumentTitleIdentityRule.Assess(tagged, Later(member: "us-gaap:CommonClassBMember"), Through, []).Reason);
        Assert.Equal(InstrumentTitleIdentityRule.ClassMemberDiffers, InstrumentTitleIdentityRule.Assess(tagged, Later(), Through, []).Reason);
    }

    [Fact]
    public void A_corporate_action_after_the_interval_or_no_record_of_them_is_refused()
    {
        InstrumentTitleIdentityResult Assess(params DateOnly[]? actions) => InstrumentTitleIdentityRule.Assess(Anchor, Later(), Through, actions);
        Assert.Equal(InstrumentTitleIdentityRule.CorporateActionAmbiguity, Assess(new DateOnly(2025, 3, 3)).Reason);
        Assert.Equal(InstrumentTitleIdentityRule.CorporateActionAmbiguity, Assess(new DateOnly(2025, 6, 2)).Reason);
        Assert.Equal(InstrumentTitleIdentityRule.CorporateActionUnknown, Assess(null).Reason);

        // Inside the persisted interval it is already resolved to the security; after the filing it did not exist yet.
        Assert.True(Assess(Through, new DateOnly(2025, 6, 3)).Accepted);
    }

    [Fact]
    public void Quarantined_evidence_establishes_no_identity_by_either_rule()
    {
        var hash = ContentHash.Create(EvidenceQuarantine.Digests.Order(StringComparer.Ordinal).First());
        Assert.Equal(InstrumentTitleIdentityRule.EvidenceQuarantined, InstrumentTitleIdentityRule.Assess(Anchor, Later(hash: hash), Through, []).Reason);
        Assert.False(InstrumentEvidenceClaim.SameInstrument(Anchor, Later(hash: hash, title: Anchor.SecurityTitle)));
        Assert.True(InstrumentEvidenceClaim.SameInstrument(Anchor, Later(title: Anchor.SecurityTitle)));
    }
}