using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Every way an authoritative acquisition must refuse before it dispatches.
/// </summary>
/// <remarks>
/// <para>
/// <strong>All of these were true at once in INT-1C′ and none of them refused anything.</strong>
/// The storage preflight verified the external durable store and passed seven checks; the archive
/// wrote through a synthetic fixture root in test build output; the two were never compared; and
/// 24 provider requests were spent putting 56 MB of authoritative SEC evidence somewhere a
/// rebuild removes.
/// </para>
/// <para>
/// The gate is a pure function over two descriptors, so these cases are exhaustive rather than
/// illustrative - there is no filesystem state that could make one of them pass.
/// </para>
/// </remarks>
public sealed class AuthoritativeAcquisitionGateTests
{
    private static EffectiveStorageDescriptor Durable(string root = @"C:\AIInvestmentEvidence") =>
        new(RawEvidenceStorageClass.ExternalDurable, root, IsSyntheticFixture: false, IsContentAddressed: true);

    private static bool Refused(
        EffectiveStorageDescriptor preflight,
        EffectiveStorageDescriptor writer,
        string rule,
        bool preflightPassed = true) =>
        AuthoritativeAcquisitionGate.Evaluate(preflight, writer, preflightPassed)
            .Any(refusal => string.Equals(refusal.Rule, rule, StringComparison.Ordinal));

    // ---- the ordinary case, so the gate is not simply refusing everything --------------------

    [Fact]
    public void A_matched_external_durable_store_outside_volatile_locations_is_permitted()
    {
        var store = Durable();

        Assert.Empty(AuthoritativeAcquisitionGate.Evaluate(store, store, preflightPassed: true));
        Assert.True(AuthoritativeAcquisitionGate.Permits(store, store, preflightPassed: true));
    }

    /// <summary>Two spellings of one directory are one destination.</summary>
    /// <remarks>
    /// A trailing separator, a redundant <c>.</c> segment and a mixed separator all name the same
    /// place. A gate that compared raw strings would refuse a correctly configured acquisition and
    /// teach its operator to bypass it.
    /// </remarks>
    [Fact]
    public void Two_spellings_of_one_root_are_the_same_destination()
    {
        Assert.Empty(AuthoritativeAcquisitionGate.Evaluate(
            Durable(@"C:\AIInvestmentEvidence"),
            Durable(@"C:\AIInvestmentEvidence\"),
            preflightPassed: true));

        Assert.Empty(AuthoritativeAcquisitionGate.Evaluate(
            Durable(@"C:\AIInvestmentEvidence"),
            Durable(@"C:\AIInvestmentEvidence\.\"),
            preflightPassed: true));
    }

    // ---- H2: preflight root A, writer root B --------------------------------------------------

    /// <summary>The exact INT-1C′ failure: a verified store that is not the one written to.</summary>
    [Fact]
    public void A_preflight_that_verified_a_different_store_refuses()
    {
        Assert.True(Refused(
            Durable(),
            Durable(@"C:\SomewhereElse"),
            AuthoritativeAcquisitionGate.SameStoreRule));
    }

    /// <summary>Same root, different storage class, is still a different destination.</summary>
    [Fact]
    public void A_writer_in_a_different_storage_class_refuses_even_at_the_same_root()
    {
        var tracked = new EffectiveStorageDescriptor(
            RawEvidenceStorageClass.TrackedRepository,
            @"C:\AIInvestmentEvidence",
            IsSyntheticFixture: false,
            IsContentAddressed: true);

        var refusals = AuthoritativeAcquisitionGate.Evaluate(Durable(), tracked, preflightPassed: true);

        Assert.Contains(refusals, r => r.Rule == AuthoritativeAcquisitionGate.SameStoreRule);
        Assert.Contains(refusals, r => r.Rule == AuthoritativeAcquisitionGate.ExternalDurableRule);
    }

    // ---- the tracked-repository and synthetic cases ---------------------------------------------

    [Fact]
    public void A_tracked_repository_writer_refuses_for_an_authoritative_acquisition()
    {
        var tracked = new EffectiveStorageDescriptor(
            RawEvidenceStorageClass.TrackedRepository,
            @"C:\repo\src\AI.Investment.Api\archive",
            IsSyntheticFixture: false,
            IsContentAddressed: true);

        Assert.True(Refused(tracked, tracked, AuthoritativeAcquisitionGate.ExternalDurableRule));
    }

    /// <summary>A synthetic fixture root is never authoritative, whatever else is true of it.</summary>
    [Fact]
    public void A_synthetic_fixture_archive_refuses()
    {
        var synthetic = Durable() with { IsSyntheticFixture = true };

        Assert.True(Refused(synthetic, synthetic, AuthoritativeAcquisitionGate.NotSyntheticRule));
        Assert.False(synthetic.IsAuthoritative);
    }

    // ---- volatile locations ------------------------------------------------------------------------

    /// <summary>The directories a build, a clean or a test run removes.</summary>
    /// <remarks>
    /// <c>bin</c> is on this list because DOM-3C's wipe of one cost roughly 1,580 raw documents,
    /// and <c>tests</c> because INT-1C′ nearly repeated it with 24 more.
    /// </remarks>
    [Theory]
    [InlineData(@"C:\repo\tests\AI.Investment.Api.Tests\bin\Release\net8.0\archive")]
    [InlineData(@"C:\repo\src\AI.Investment.Api\bin\Debug\net8.0\archive")]
    [InlineData(@"C:\repo\obj\evidence")]
    [InlineData(@"C:\repo\artifacts\verify\evidence")]
    [InlineData(@"C:\Users\someone\AppData\Local\Temp\evidence")]
    [InlineData(@"C:\repo\temp")]
    [InlineData(@"C:\repo\.git\evidence")]
    public void A_volatile_location_refuses(string root)
    {
        var store = Durable(root);

        Assert.True(Refused(store, store, AuthoritativeAcquisitionGate.DurableLocationRule));
        Assert.NotNull(AuthoritativeAcquisitionGate.ForbiddenLocation(root));
    }

    /// <summary>
    /// A legitimate directory whose name merely contains a forbidden word is not refused.
    /// </summary>
    /// <remarks>
    /// Whole-segment matching, not substring. <c>robins</c> contains <c>bin</c> and
    /// <c>contemporary</c> contains <c>temp</c>; refusing an operator's evidence store over a
    /// spelling accident is how a safety control gets routed around.
    /// </remarks>
    [Theory]
    [InlineData(@"C:\robins\evidence")]
    [InlineData(@"C:\contemporary\evidence")]
    [InlineData(@"C:\binary-data\evidence")]
    [InlineData(@"C:\objects\evidence")]
    [InlineData(@"C:\attestations\evidence")]
    public void A_directory_that_merely_contains_a_forbidden_word_is_permitted(string root)
    {
        Assert.Null(AuthoritativeAcquisitionGate.ForbiddenLocation(root));
        Assert.Empty(AuthoritativeAcquisitionGate.Evaluate(Durable(root), Durable(root), true));
    }

    /// <summary>The preflight's own root is checked too, not only the writer's.</summary>
    [Fact]
    public void A_volatile_preflight_root_refuses_even_when_the_writer_agrees()
    {
        var volatileRoot = Durable(@"C:\repo\bin\evidence");

        Assert.True(Refused(volatileRoot, volatileRoot, AuthoritativeAcquisitionGate.DurableLocationRule));
    }

    // ---- the preflight's own verdict ------------------------------------------------------------------

    [Fact]
    public void A_failed_preflight_refuses_whatever_the_roots_say()
    {
        var store = Durable();

        Assert.True(Refused(store, store, AuthoritativeAcquisitionGate.PreflightPassedRule, preflightPassed: false));
    }

    /// <summary>An unconfigured store has no root, and no root is not a destination.</summary>
    [Fact]
    public void An_unresolved_root_is_not_authoritative()
    {
        Assert.False(Durable(string.Empty).IsAuthoritative);
    }

    // ---- the descriptor itself --------------------------------------------------------------------------

    [Fact]
    public void Identity_distinguishes_class_root_and_fixture_state()
    {
        var store = Durable();

        Assert.NotEqual(store.Identity, (store with { IsSyntheticFixture = true }).Identity);
        Assert.NotEqual(store.Identity, Durable(@"C:\Other").Identity);

        Assert.NotEqual(
            store.Identity,
            (store with { StorageClass = RawEvidenceStorageClass.TrackedRepository }).Identity);

        Assert.Equal(store.Identity, Durable(@"C:\AIInvestmentEvidence\").Identity);
    }
}
