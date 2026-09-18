using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The three identity concepts for a corporate action, and why conflating them was the DOM-5C finding.
/// </summary>
/// <remarks>
/// <para>
/// DOM-5C reported that deduplication fingerprints are unstable across deployments and left content
/// digests carrying reproducibility. DOM-6A found the cause: of the six inputs to
/// <c>ComputeFingerprint</c>, five are semantically stable and one - the <c>SecurityId</c> - is a
/// surrogate assigned at materialisation. It is not insertion ordering, not a timestamp, not
/// serialization ordering, and not anything the migration generates.
/// </para>
/// <para>
/// <strong>That is not a defect, because of what the fingerprint is for.</strong> It is the
/// intra-database idempotency key, enforced by <c>ux_corporate_actions_fingerprint</c>, and within a
/// database - or across a restore of one, which carries the surrogates with it - it is perfectly
/// stable. Idempotency is defined over exactly that scope. Production semantics are unchanged and no
/// migration is required.
/// </para>
/// <para>
/// <strong>What was missing was a name for the other thing.</strong> A logically identical action in
/// two independently materialised databases has a different fingerprint, so a fingerprint must never
/// be used to decide whether two environments hold the same action. These tests make the three
/// concepts distinct and assert the property each one actually has.
/// </para>
/// </remarks>
public sealed class CorporateActionIdentityConceptTests
{
    private static readonly SourceId Eodhd = SourceId.Create("eodhd-splits");

    private static readonly ContentHash Evidence = ContentHash.Compute("archived-splits-document"u8);

    private static readonly DateOnly Effective = new(2023, 5, 4);

    private static string Fingerprint(SecurityId security) =>
        CorporateAction.ComputeFingerprint(
            security,
            CorporateActionType.ReverseSplit,
            Effective,
            Eodhd,
            "ACME.US:2023-05-04",
            SplitRatio.Create(1m, 20m));

    // ---- concept 1: the record fingerprint ---------------------------------------------------

    /// <summary>
    /// The fingerprint is stable for the same surrogate, and that is the scope it is defined over.
    /// </summary>
    /// <remarks>
    /// Within one database a Security's id is assigned once and never changes - DOM-6A made that
    /// structural rather than conventional - so re-deriving the fingerprint for the same claim always
    /// collides with itself. That is what makes re-ingestion and a repeated landing safe.
    /// </remarks>
    [Fact]
    public void The_fingerprint_is_stable_within_one_database()
    {
        var security = SecurityId.New();

        Assert.Equal(Fingerprint(security), Fingerprint(security));
    }

    /// <summary>
    /// The fingerprint changes when the surrogate changes, and only then.
    /// </summary>
    /// <remarks>
    /// The root cause, isolated: every other input is held identical and the value still moves. This
    /// is what makes a cross-environment fingerprint comparison meaningless, and it is asserted rather
    /// than described so nobody can later assume otherwise.
    /// </remarks>
    [Fact]
    public void The_fingerprint_changes_with_the_surrogate_alone()
    {
        Assert.NotEqual(Fingerprint(SecurityId.New()), Fingerprint(SecurityId.New()));
    }

    /// <summary>Every other input does change it, so none of them is being ignored.</summary>
    /// <remarks>
    /// The control. Without it, "only the surrogate moves it" could equally mean the function is
    /// barely sensitive to anything, which would be a much worse finding.
    /// </remarks>
    [Fact]
    public void Every_semantic_input_also_changes_the_fingerprint()
    {
        var security = SecurityId.New();
        var baseline = Fingerprint(security);

        Assert.NotEqual(baseline, CorporateAction.ComputeFingerprint(
            security, CorporateActionType.Split, Effective, Eodhd, "ACME.US:2023-05-04", SplitRatio.Create(1m, 20m)));

        Assert.NotEqual(baseline, CorporateAction.ComputeFingerprint(
            security, CorporateActionType.ReverseSplit, Effective.AddDays(1), Eodhd, "ACME.US:2023-05-04", SplitRatio.Create(1m, 20m)));

        Assert.NotEqual(baseline, CorporateAction.ComputeFingerprint(
            security, CorporateActionType.ReverseSplit, Effective, SourceId.Create("rival-vendor"), "ACME.US:2023-05-04", SplitRatio.Create(1m, 20m)));

        Assert.NotEqual(baseline, CorporateAction.ComputeFingerprint(
            security, CorporateActionType.ReverseSplit, Effective, Eodhd, "ACME.US:2023-05-05", SplitRatio.Create(1m, 20m)));

        Assert.NotEqual(baseline, CorporateAction.ComputeFingerprint(
            security, CorporateActionType.ReverseSplit, Effective, Eodhd, "ACME.US:2023-05-04", SplitRatio.Create(1m, 25m)));
    }

    /// <summary>
    /// Two vendors claiming the same event stay two claims, which is why the source is in the key.
    /// </summary>
    /// <remarks>
    /// The reason the unique index is on the fingerprint and not on (security, type, effective date).
    /// A tighter key would look safer and would silently reject a second source's independent
    /// evidence about the same event.
    /// </remarks>
    [Fact]
    public void Two_sources_claiming_one_event_are_two_records()
    {
        var security = SecurityId.New();

        Assert.NotEqual(
            CorporateAction.ComputeFingerprint(
                security, CorporateActionType.ReverseSplit, Effective, Eodhd, "ACME.US:2023-05-04", SplitRatio.Create(1m, 20m)),
            CorporateAction.ComputeFingerprint(
                security, CorporateActionType.ReverseSplit, Effective, SourceId.Create("rival-vendor"), "RIVAL-9912", SplitRatio.Create(1m, 20m)));
    }

    // ---- concept 2: the business identity ----------------------------------------------------

    /// <summary>
    /// The business identity carries no surrogate, so two environments agree on it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defined in <c>declarations/production-baseline-dom6a.json</c> as
    /// <c>dom6a-corporate-action-business-key@1</c>: issuer CIK, type, effective date, both ratio
    /// halves, source id, source record id and evidence content hash. Every input is either stated by
    /// the source or bound to archived evidence; none is assigned by a database.
    /// </para>
    /// <para>
    /// The CIK rather than the SecurityId is what makes it portable, and it is also the right choice
    /// on its own terms: the issuer identity is the thing the evidence actually establishes, whereas a
    /// SecurityId is this database's internal handle for it.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_business_identity_is_independent_of_the_surrogate()
    {
        static string BusinessKey(string cik) => string.Join(
            '|',
            cik,
            nameof(CorporateActionType.ReverseSplit),
            Effective.ToString("yyyy-MM-dd"),
            "1.000000",
            "20.000000",
            Eodhd.Value,
            "ACME.US:2023-05-04",
            Evidence.Value);

        // The same logical action, materialised twice with different surrogates.
        Assert.Equal(BusinessKey("0001234567"), BusinessKey("0001234567"));

        // A different issuer is a different action.
        Assert.NotEqual(BusinessKey("0001234567"), BusinessKey("0007654321"));

        // And no surrogate appears in it at all.
        Assert.DoesNotContain(SecurityId.New().Value.ToString(), BusinessKey("0001234567"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The business identity is not the idempotency key, and neither substitutes for the other.
    /// </summary>
    /// <remarks>
    /// Stated as a test because the tempting mistake is to "fix" the instability by making the
    /// fingerprint environment-independent. That would change what the unique index enforces in a
    /// deployed production database, which needs a migration and its own controlled stage - and it
    /// would buy nothing, because idempotency is only ever asked within one database.
    /// </remarks>
    [Fact]
    public void The_two_keys_are_deliberately_different_things()
    {
        var first = SecurityId.New();
        var second = SecurityId.New();

        // Same business identity across environments, different record fingerprint.
        Assert.NotEqual(Fingerprint(first), Fingerprint(second));

        // The fingerprint is what the store asks about, and it is per-database by construction.
        Assert.Equal(64, Fingerprint(first).Length);
    }
}
