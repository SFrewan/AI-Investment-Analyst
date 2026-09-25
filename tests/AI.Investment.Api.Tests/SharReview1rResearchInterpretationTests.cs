using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Compliance;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-1R: the owner-adopted research interpretation, what it permits, and the much
/// larger set of things it does not.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The owner chose R7-C and R8-C; nothing here chose anything.</strong> These tests seal
/// the selection, prove it cannot authorise execution, and recompute what it makes screenable.
/// Research readiness is an evidence-completeness measure and is never a Shariah verdict.
/// </para>
/// <para>
/// Everything is computed from sealed declarations. No database, no network, no durable store.
/// </para>
/// </remarks>
public sealed class SharReview1rResearchInterpretationTests
{
    private const string MethodologyDigest = "c428cfc03a5eab201d931adab2b15a6a557e468ed03c3a78114b84a2fd59e556";

    private const string InterpretationDigest = "9ac038701e4fd39127b530c1d11c88af036ae66f04acd0140746936f903def98";

    private const string ResearchPolicyDigest = "a2d9bb2d9642f2e9ee285d9c11399f46bdc831b8faf9a35634748cdcff5bf694";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The document kinds R7-C admits, as the owner stated them.</summary>
    private static readonly string[] AdmissibleKinds =
    {
        "IncorporationConstitution", "RestatedIncorporationConstitution",
        "ForeignMemorandumAndArticles", "ForeignArticlesOrStatutes",
    };

    private static readonly string[] SevenOnly = { "REVIEW-7" };

    private static readonly string[] BothReviews = { "REVIEW-7", "REVIEW-8" };

    private readonly ITestOutputHelper _output;

    public SharReview1rResearchInterpretationTests(ITestOutputHelper output) => _output = output;

    // ---- the sealed interpretation --------------------------------------------------------

    /// <summary>The declaration says what the owner selected, and digests to what it claims.</summary>
    [Fact]
    public void The_owner_research_interpretation_is_sealed_exactly()
    {
        var declaration = Declaration();
        var interpretation = Interpretation();

        Assert.Equal("ResearchOnly", declaration.GetProperty("Purpose").GetString());
        Assert.Equal("R7-C", interpretation.Review7Selection);
        Assert.Equal("R8-C", interpretation.Review8Selection);
        Assert.Equal(MethodologyDigest, interpretation.BaseMethodologyDigest);

        var policy = ShariahResearchPolicyProfile.Create(interpretation);

        _output.WriteLine(FormattableString.Invariant($"OwnerResearchInterpretationDigest  {interpretation.Digest()}"));
        _output.WriteLine(FormattableString.Invariant($"ShariahResearchPolicyDigest        {policy.ResearchPolicyDigest()}"));

        Assert.Equal(InterpretationDigest, interpretation.Digest());
        Assert.Equal(
            InterpretationDigest,
            declaration.GetProperty("OwnerResearchInterpretationDigest").GetString());

        Assert.Equal(ResearchPolicyDigest, policy.ResearchPolicyDigest());
        Assert.Equal(
            ResearchPolicyDigest,
            declaration.GetProperty("ShariahResearchPolicyDigest").GetString());

        _output.WriteLine($"OwnerResearchInterpretationDigest  {interpretation.Digest()}");
        _output.WriteLine($"ShariahResearchPolicyDigest        {policy.ResearchPolicyDigest()}");
    }

    /// <summary>K: changing the selection changes the identity.</summary>
    [Fact]
    public void Changing_a_selection_changes_the_interpretation_digest()
    {
        var adopted = Interpretation();
        var other = OwnerResearchInterpretation.Create(
            adopted.BaseMethodologyKey, adopted.BaseMethodologyDigest,
            adopted.Review7QuestionDigest, "R7-A",
            adopted.Review8QuestionDigest, adopted.Review8Selection,
            adopted.InterpretationVersion);

        Assert.NotEqual(adopted.Digest(), other.Digest());

        // And a selection that is not a reading of that question at all is refused.
        Assert.Equal(
            "ShariahResearch.SelectionNotForThisQuestion",
            Assert.Throws<DomainRuleViolationException>(() => OwnerResearchInterpretation.Create(
                adopted.BaseMethodologyKey, adopted.BaseMethodologyDigest,
                adopted.Review7QuestionDigest, "R8-C",
                adopted.Review8QuestionDigest, adopted.Review8Selection, 1)).Rule);
    }

    /// <summary>The digest carries no environment, and is stable across constructions.</summary>
    [Fact]
    public void The_research_digests_are_reproducible_and_environment_free()
    {
        var a = Interpretation();
        var b = Interpretation();

        Assert.Equal(a.Digest(), b.Digest());
        Assert.Equal(
            ShariahResearchPolicyProfile.Create(a).ResearchPolicyDigest(),
            ShariahResearchPolicyProfile.Create(b).ResearchPolicyDigest());

        var json = File.ReadAllText(Path());

        Assert.DoesNotContain("C:\\Users", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, json, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the authority boundary -------------------------------------------------------------

    /// <summary>A: the owner interpretation is not, and cannot become, a qualified authority.</summary>
    /// <remarks>
    /// Two independent reasons. There is no <see cref="ShariahAuthorityType"/> meaning "the owner
    /// decided", and the nearest thing - <c>UserPreferenceOnly</c> - is refused outright by the
    /// SHAR-REVIEW-1H rules, which this stage did not weaken.
    /// </remarks>
    [Fact]
    public void The_owner_interpretation_cannot_be_used_as_a_qualified_authority()
    {
        Assert.Equal(
            "ShariahAuthority.NotAReligiousAuthority",
            Assert.Throws<DomainRuleViolationException>(() => ShariahReviewAuthority.Create(
                "owner", ShariahAuthorityType.UserPreferenceOnly, "the project owner", "mandate",
                null, SevenOnly,
                new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), null,
                new string('a', 64), ShariahAuthorityStatus.Active)).Rule);

        // The research authority vocabulary and the review authority vocabulary share no value.
        var researchNames = Enum.GetNames<ShariahResearchAuthorityType>();
        var reviewNames = Enum.GetNames<ShariahAuthorityType>();

        Assert.DoesNotContain(
            researchNames.Intersect(reviewNames, StringComparer.Ordinal),
            name => !string.Equals(name, "Unstated", StringComparison.Ordinal));

        // And an owner-adopted decision cannot be recorded against the review questions.
        Assert.Equal(
            "ShariahInterpretation.UnauthorisedDecision",
            Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationDecision.Create(
                Question("review-7.json"), ShariahDecisionStatus.Resolved, "R7-C",
                Array.Empty<string>(), null, "research", ShariahDecisionAuthorityKind.UserPreference,
                "owner", new string('a', 64),
                new DateTime(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc), null, string.Empty)).Rule);
    }

    /// <summary>B and C: research readiness never authorises trading of any kind.</summary>
    [Fact]
    public void The_research_policy_authorises_no_trading()
    {
        var policy = ShariahResearchPolicyProfile.Create(Interpretation());

        Assert.True(ShariahResearchPolicyProfile.ResearchPolicyReady);
        Assert.False(ShariahResearchPolicyProfile.ExecutionPolicyReady);
        Assert.True(ShariahResearchPolicyProfile.ExternalScholarReviewRequiredForExecution);

        Assert.False(OwnerResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerResearchInterpretation.PaperTradingAuthorized);
        Assert.False(OwnerResearchInterpretation.LiveTradingAuthorized);
        Assert.False(OwnerResearchInterpretation.ExternalScholarReviewCompleted);

        foreach (var forbidden in OwnerResearchInterpretation.ForbiddenActivities)
        {
            Assert.False(ShariahResearchPolicyProfile.Permits(forbidden), forbidden);
        }

        foreach (var permitted in OwnerResearchInterpretation.PermittedActivities)
        {
            Assert.True(ShariahResearchPolicyProfile.Permits(permitted), permitted);
        }

        // Anything nobody thought of is refused rather than allowed by omission.
        Assert.False(ShariahResearchPolicyProfile.Permits("some-future-activity"));

        Assert.Contains("not an official AAOIFI interpretation", OwnerResearchInterpretation.Disclaimer,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(policy);
    }

    /// <summary>
    /// The execution gate still vetoes, and ResearchReady with ExecutionNotReady is a valid state.
    /// </summary>
    /// <remarks>
    /// §10. The gate rests on a <c>CompanyShariahAssessment</c> produced under a canonical
    /// methodology. The research profile produces no such assessment and cannot, so the gate's
    /// answer is unchanged by anything this stage did.
    /// </remarks>
    [Fact]
    public void The_execution_gate_still_vetoes_under_the_research_policy()
    {
        Assert.True(ShariahResearchPolicyProfile.ResearchPolicyReady);
        Assert.False(ShariahResearchPolicyProfile.ExecutionPolicyReady);

        var verdict = ShariahExecutionGate.Evaluate(
            company: null,
            InstrumentEligibility.StructurePermissible,
            TransactionEligibility.StructurePermissible,
            ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.Veto, verdict.Outcome);
        Assert.False(verdict.RaisesNoObjection);

        // The qualified layer is still unanswered, so it still produces no execution identity.
        var qualified = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            BothReviews,
            new[] { Review("review-7.json").Decision, Review("review-8.json").Decision });

        Assert.False(qualified.IsReady);
        Assert.Null(qualified.EffectivePolicyDigest());
    }

    /// <summary>I: the external review artifacts are untouched and still Pending.</summary>
    [Fact]
    public void The_external_review_state_is_preserved()
    {
        foreach (var file in new[] { "review-7.json", "review-8.json" })
        {
            Assert.Equal(ShariahDecisionStatus.Pending, Review(file).Decision.Status);
        }

        var manifest = Json("review-package-manifest.json");

        Assert.False(manifest.GetProperty("ExternalDecisionArtifactReceived").GetBoolean());
        Assert.False(manifest.GetProperty("Review7Resolved").GetBoolean());
        Assert.False(manifest.GetProperty("Review8Resolved").GetBoolean());

        var relationship = Declaration().GetProperty("RelationshipToExternalReview");

        Assert.Equal("Pending", relationship.GetProperty("Review7ExternalStatus").GetString());
        Assert.Equal("Pending", relationship.GetProperty("Review8ExternalStatus").GetString());
        Assert.False(relationship.GetProperty("QualifiedExternalReviewResolved").GetBoolean());
        Assert.Equal(
            manifest.GetProperty("ExternalShariahReviewPackageDigest").GetString(),
            relationship.GetProperty("ExternalReviewPackageDigest").GetString());
    }

    /// <summary>J: the base methodology digest is unchanged.</summary>
    [Fact]
    public void The_base_methodology_is_not_rewritten()
    {
        Assert.Equal(MethodologyDigest, Interpretation().BaseMethodologyDigest);
        Assert.False(Declaration().GetProperty("BaseMethodologyRewritten").GetBoolean());
        Assert.Contains(MethodologyDigest,
            File.ReadAllText(Universe.RepositoryPath("declarations", "shar1b-aaoifi-applicability-readiness.json")),
            StringComparison.Ordinal);
    }

    /// <summary>No new code or declaration describes this as a ruling.</summary>
    [Fact]
    public void The_research_interpretation_is_never_described_as_a_ruling()
    {
        var text = File.ReadAllText(Path())
            + File.ReadAllText(Universe.RepositoryPath(
                "src", "AI.Investment.Domain", "Compliance", "Shariah", "ShariahResearchInterpretation.cs"));

        foreach (var forbidden in new[]
        {
            "ScholarApproved", "AAOIFIApprovedInterpretation", "OfficialRuling", "ShariahBoardApproved",
        })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }

        // "Fatwa" may appear only where it is denied.
        foreach (var line in text.Split('\n').Where(l => l.Contains("fatwa", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.True(
                line.Contains("not a fatwa", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Not a fatwa", StringComparison.Ordinal)
                || line.Contains("fatwa, qualified scholar decision", StringComparison.OrdinalIgnoreCase),
                $"'fatwa' used outside a denial: {line.Trim()}");
        }
    }

    // ---- R7-C and R8-C executable semantics -----------------------------------------------

    /// <summary>D and E: bylaws and unknown documents are never constitutive.</summary>
    [Theory]
    [InlineData(ConstitutionalDocumentKind.Bylaws)]
    [InlineData(ConstitutionalDocumentKind.AmendmentToBylaws)]
    [InlineData(ConstitutionalDocumentKind.Unknown)]
    [InlineData(ConstitutionalDocumentKind.OfficerOrSecretaryCertificate)]
    [InlineData(ConstitutionalDocumentKind.SarbanesOxleyCertification)]
    [InlineData(ConstitutionalDocumentKind.OtherNonConstitutional)]
    [InlineData(ConstitutionalDocumentKind.EntityGoverningAgreement)]
    [InlineData(ConstitutionalDocumentKind.AmendmentToIncorporationConstitution)]
    public void A_non_constitutive_document_never_satisfies_R7C(ConstitutionalDocumentKind kind)
    {
        Assert.False(ShariahResearchScreeningSemantics.IsAdmissibleConstitutiveInstrument(kind));

        Assert.Equal(
            ResearchBusinessActivityOutcome.NoAdmissibleConstitutiveInstrument,
            ShariahResearchScreeningSemantics.Evaluate(
                hasAdmissibleInstrument: false,
                CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose,
                hasPointInTimeOperationalEvidence: true));
    }

    /// <summary>Only the four constitutive kinds are admitted.</summary>
    [Fact]
    public void Exactly_four_document_kinds_are_constitutive()
    {
        var admitted = Enum.GetValues<ConstitutionalDocumentKind>()
            .Where(ShariahResearchScreeningSemantics.IsAdmissibleConstitutiveInstrument)
            .Select(kind => kind.ToString())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(AdmissibleKinds.OrderBy(name => name, StringComparer.Ordinal), admitted);
    }

    /// <summary>F, G and H: the generic-purpose rule, which is what R8-C is for.</summary>
    [Fact]
    public void A_generic_purpose_needs_point_in_time_operational_evidence()
    {
        // F: generic, no operational evidence - never ready.
        var withoutEvidence = ShariahResearchScreeningSemantics.Evaluate(
            true, CorporatePurposeSpecificity.GenericLawfulPurpose, false);

        Assert.Equal(ResearchBusinessActivityOutcome.GenericPurposeWithoutOperationalEvidence, withoutEvidence);
        Assert.False(ShariahResearchScreeningSemantics.IsResearchReady(withoutEvidence));

        // H: generic with point-in-time evidence may become ready.
        var withEvidence = ShariahResearchScreeningSemantics.Evaluate(
            true, CorporatePurposeSpecificity.GenericLawfulPurpose, true);

        Assert.Equal(
            ResearchBusinessActivityOutcome.ReadyFromGenericPurposeWithOperationalEvidence, withEvidence);
        Assert.True(ShariahResearchScreeningSemantics.IsResearchReady(withEvidence));

        // G: evidence that only exists after the cutoff is not evidence at the cutoff. The caller
        // supplies the point-in-time answer, and 'false' is what a later-only document produces.
        Assert.Equal(withoutEvidence, ShariahResearchScreeningSemantics.Evaluate(
            true, CorporatePurposeSpecificity.GenericLawfulPurpose, hasPointInTimeOperationalEvidence: false));
    }

    /// <summary>A named line of business is carried by the constitutional evidence alone.</summary>
    [Theory]
    [InlineData(CorporatePurposeSpecificity.SpecificPurposeStatement)]
    [InlineData(CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose)]
    public void A_named_line_of_business_does_not_need_operational_evidence(CorporatePurposeSpecificity purpose)
    {
        var outcome = ShariahResearchScreeningSemantics.Evaluate(true, purpose, false);

        Assert.Equal(ResearchBusinessActivityOutcome.ReadyFromConstitutionalPurpose, outcome);
        Assert.True(ShariahResearchScreeningSemantics.IsResearchReady(outcome));
    }

    /// <summary>Everything else is named, and none of it is ready.</summary>
    [Theory]
    [InlineData(CorporatePurposeSpecificity.PurposeClauseAbsent, ResearchBusinessActivityOutcome.NoObjectsClause)]
    [InlineData(CorporatePurposeSpecificity.PurposeClauseAmbiguous, ResearchBusinessActivityOutcome.Ambiguous)]
    [InlineData(CorporatePurposeSpecificity.PurposeExtractionUnsupported, ResearchBusinessActivityOutcome.Unsupported)]
    [InlineData(CorporatePurposeSpecificity.Unknown, ResearchBusinessActivityOutcome.Unsupported)]
    public void Every_other_purpose_outcome_is_named_and_not_ready(
        CorporatePurposeSpecificity purpose, ResearchBusinessActivityOutcome expected)
    {
        var outcome = ShariahResearchScreeningSemantics.Evaluate(true, purpose, true);

        Assert.Equal(expected, outcome);
        Assert.False(ShariahResearchScreeningSemantics.IsResearchReady(outcome));
    }

    /// <summary>The zero value of the outcome enum is not ready.</summary>
    [Fact]
    public void The_default_research_outcome_is_not_ready()
    {
        Assert.Equal(ResearchBusinessActivityOutcome.NotReady, default);
        Assert.False(ShariahResearchScreeningSemantics.IsResearchReady(default));
    }

    // ---- recomputation over the sealed evidence ----------------------------------------------

    /// <summary>
    /// L: the research universe, recomputed, and the sealed scenario cell reproduced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The member-level computation is the one SHAR-REVIEW-1's matrix used, and it must reproduce
    /// R7-C x R8-C exactly or the evidence has moved under us.
    /// </para>
    /// <para>
    /// <strong>The point-in-time figure is computed separately and is not the same thing.</strong>
    /// §7 requires operational evidence to be knowable at the cutoff, which the member-level
    /// approximation does not check. Reporting one number for both would hide the difference.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task The_research_universe_is_recomputed_and_reproduces_the_sealed_scenario()
    {
        var documents = Documents();
        var (pairs, total) = await MemberPairsAsync();
        var operationalReady = OperationalReadyMembers(pairs.Keys);
        var knowable = OperationalKnowableInstants();
        var cutoffs = MonthlyCutoffs();

        Assert.Equal(18327, total);
        Assert.Equal(400, pairs.Count);

        // Members holding an R7-C admissible instrument, by what its objects clause says.
        bool Holds(IGrouping<string, Doc> g, params string[] purposes) => g.Any(d =>
            AdmissibleKinds.Contains(d.Kind, StringComparer.Ordinal)
            && purposes.Contains(d.Purpose, StringComparer.Ordinal));

        var named = documents.Where(g => Holds(g, "SpecificPurposeStatement", "MixedSpecificAndGenericPurpose")).ToList();
        var generic = documents.Where(g => Holds(g, "GenericLawfulPurpose") && !Holds(g, "MixedSpecificAndGenericPurpose")).ToList();

        var purposeReady = named.Count + generic.Count;
        var businessReady = named
            .Concat(generic.Where(g => operationalReady.Contains(g.Key)))
            .Select(g => g.Key)
            .ToList();

        Assert.Equal(117, purposeReady);
        Assert.Equal(114, businessReady.Count);

        var memberLevelPairs = businessReady.Sum(cik => pairs[cik]);

        Assert.Equal(4719, memberLevelPairs);

        _output.WriteLine("research readiness under R7-C + R8-C:");
        _output.WriteLine($"  ResearchCorporatePurposeReadyCount        {purposeReady}");
        _output.WriteLine($"  ResearchBusinessActivityReadyCount        {businessReady.Count}");
        _output.WriteLine($"  HistoricalResearchBusinessReadyPairs      {memberLevelPairs}   (member-level, reproduces the sealed cell)");

        // The sealed cell, read from the dossier rather than typed.
        var cell = Json("interpretation-dossier.json").GetProperty("ScenarioMatrix").GetProperty("Cells")
            .EnumerateArray()
            .Single(c => c.GetProperty("Review7").GetString() == "R7-C"
                && c.GetProperty("Review8").GetString() == "R8-C");

        Assert.Equal(cell.GetProperty("StrictReadyMembers").GetInt32(), businessReady.Count);
        Assert.Equal(cell.GetProperty("HistoricalStrictReadyPairs").GetInt32(), memberLevelPairs);

        // The point-in-time refinement §7 requires: operational evidence must be knowable at the
        // cutoff. A member with a named clause needs none; a generic member needs one by then.
        var namedKeys = named.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var genericKeys = generic.Where(g => operationalReady.Contains(g.Key))
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var pointInTime = 0;

        foreach (var (cik, span) in Spans(await Members()))
        {
            foreach (var cutoff in cutoffs.Where(c => c >= span.From && c <= span.To))
            {
                if (namedKeys.Contains(cik))
                {
                    pointInTime++;
                }
                else if (genericKeys.Contains(cik)
                    && knowable.TryGetValue(cik, out var instants)
                    && instants.Any(instant => instant <= cutoff))
                {
                    pointInTime++;
                }
            }
        }

        _output.WriteLine($"  HistoricalResearchBusinessReadyPairs(PIT) {pointInTime}   (point-in-time, §7)");
        _output.WriteLine($"  difference                                {memberLevelPairs - pointInTime} pairs where the member qualifies but no annual report was knowable yet");

        Assert.True(pointInTime <= memberLevelPairs, "a point-in-time rule cannot admit more than a member-level one");
        Assert.True(pointInTime > 0);
    }

    /// <summary>The recomputation does not depend on input order.</summary>
    [Fact]
    public async Task The_research_recomputation_is_order_invariant()
    {
        var forward = await ResearchCountsAsync(reverse: false);
        var reversed = await ResearchCountsAsync(reverse: true);

        Assert.Equal(forward, reversed);

        _output.WriteLine($"forward  {forward}");
        _output.WriteLine($"reversed {reversed}");
    }

    /// <summary>
    /// M7 decomposed twice: what the research reading unblocks, and what execution still needs.
    /// </summary>
    [Fact]
    public async Task M7_is_reported_separately_for_research_and_for_execution()
    {
        var documents = Documents();
        var (pairs, _) = await MemberPairsAsync();
        var operationalReady = OperationalReadyMembers(pairs.Keys);

        bool Holds(IGrouping<string, Doc> g, params string[] purposes) => g.Any(d =>
            AdmissibleKinds.Contains(d.Kind, StringComparer.Ordinal)
            && purposes.Contains(d.Purpose, StringComparer.Ordinal));

        var ready = documents
            .Where(g => Holds(g, "SpecificPurposeStatement", "MixedSpecificAndGenericPurpose")
                || (Holds(g, "GenericLawfulPurpose") && operationalReady.Contains(g.Key)))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        var notReady = pairs.Keys.Where(cik => !ready.Contains(cik)).ToList();

        Assert.Equal(114, ready.Count);
        Assert.Equal(286, notReady.Count);

        _output.WriteLine("ResearchM7Status - what the owner reading unblocks:");
        _output.WriteLine($"  M7A data coverage        members {notReady.Count,3}  pairs {notReady.Sum(c => pairs[c]),6}  still blocking");
        _output.WriteLine("  M7B equivalence          not blocking research (R7-C adopted); unresolved for execution");
        _output.WriteLine("  M7C generic purpose      not blocking research (R8-C adopted); unresolved for execution");
        _output.WriteLine("");
        _output.WriteLine("ExecutionM7Status - unchanged:");
        _output.WriteLine("  M7B and M7C remain unresolved. No qualified decision exists.");

        Assert.False(ShariahResearchPolicyProfile.ExecutionPolicyReady);
    }

    /// <summary>What remains after interpretation, classified.</summary>
    [Fact]
    public async Task The_remaining_gap_is_classified_without_acquiring_anything()
    {
        var documents = Documents();
        var (pairs, _) = await MemberPairsAsync();
        var operationalReady = OperationalReadyMembers(pairs.Keys);
        var byCik = documents.ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var cik in pairs.Keys)
        {
            var held = byCik.TryGetValue(cik, out var docs) ? docs : new List<Doc>();

            var admissible = held.Where(d => AdmissibleKinds.Contains(d.Kind, StringComparer.Ordinal)).ToList();
            var purposes = admissible.Select(d => d.Purpose).ToHashSet(StringComparer.Ordinal);

            var label =
                purposes.Contains("SpecificPurposeStatement") || purposes.Contains("MixedSpecificAndGenericPurpose")
                    ? "Ready"
                    : purposes.Contains("GenericLawfulPurpose")
                        ? operationalReady.Contains(cik) ? "Ready" : "MissingOperationalEvidence"
                        : admissible.Count == 0
                            ? operationalReady.Contains(cik) ? "MissingConstitutionalPurposeData" : "BothMissing"
                            : purposes.Contains("PurposeClauseAmbiguous")
                                ? "Ambiguous"
                                : purposes.Contains("PurposeExtractionUnsupported")
                                    ? "Unsupported"
                                    : "MissingConstitutionalPurposeData";

            counts[label] = counts.GetValueOrDefault(label) + 1;
        }

        _output.WriteLine("remaining gap after interpretation, no acquisition performed:");

        foreach (var (label, count) in counts)
        {
            _output.WriteLine($"  {label,-34} {count,3}");
        }

        Assert.Equal(400, counts.Values.Sum());
        Assert.Equal(114, counts["Ready"]);
    }

    // ---- reading the sealed evidence -----------------------------------------------------

    private sealed record Doc(string Cik, string Kind, string Purpose);

    private sealed record Span(DateTime From, DateTime To);

    private static List<IGrouping<string, Doc>> Documents(bool reverse = false)
    {
        var rows = Json2("shar-data-1a-double-prime-constitutional-content.json")
            .GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(parts => parts.Length == 12)
            .Select(parts => new Doc(parts[0], parts[8], parts[9]))
            .ToList();

        if (reverse)
        {
            rows.Reverse();
        }

        return rows.GroupBy(row => row.Cik, StringComparer.Ordinal).ToList();
    }

    /// <summary>When each member's annual reports first became knowable.</summary>
    private static Dictionary<string, List<DateTime>> OperationalKnowableInstants()
    {
        var map = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);

        foreach (var parts in Json2("shar-data-1a-business-evidence-acquisition.json")
            .GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(parts => parts.Length == 6))
        {
            var instant = DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!map.TryGetValue(parts[0], out var list))
            {
                map[parts[0]] = list = new List<DateTime>();
            }

            list.Add(instant);
        }

        return map;
    }

    private static async Task<List<GateSixMember>> Members() =>
        await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

    private static Dictionary<string, Span> Spans(List<GateSixMember> members)
    {
        var spans = new Dictionary<string, Span>(StringComparer.Ordinal);

        foreach (var member in members)
        {
            var span = new Span(
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));

            spans[member.Cik] = spans.TryGetValue(member.Cik, out var existing)
                ? new Span(existing.From < span.From ? existing.From : span.From,
                    existing.To > span.To ? existing.To : span.To)
                : span;
        }

        return spans;
    }

    private static async Task<(Dictionary<string, int> Pairs, int Total)> MemberPairsAsync(bool reverse = false)
    {
        var members = await Members();
        var cutoffs = MonthlyCutoffs();

        if (reverse)
        {
            cutoffs.Reverse();
            members.Reverse();
        }

        var pairs = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (cik, span) in Spans(members))
        {
            pairs[cik] = cutoffs.Count(cutoff => cutoff >= span.From && cutoff <= span.To);
        }

        return (pairs, pairs.Values.Sum());
    }

    private static HashSet<string> OperationalReadyMembers(IEnumerable<string> sealedMembers)
    {
        var unresolved = Json2("shar-data-1a-double-prime-staged-business-evidence.json")
            .GetProperty("UnresolvedMembers").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|')[0])
            .ToHashSet(StringComparer.Ordinal);

        return sealedMembers.Where(cik => !unresolved.Contains(cik)).ToHashSet(StringComparer.Ordinal);
    }

    private static List<DateTime> MonthlyCutoffs()
    {
        var cutoffs = new List<DateTime>();
        var cursor = new DateTime(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var last = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);

        while (true)
        {
            var end = new DateTime(
                cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month),
                0, 0, 0, DateTimeKind.Utc);

            if (end > last)
            {
                break;
            }

            cutoffs.Add(end);
            cursor = cursor.AddMonths(1);
        }

        return cutoffs;
    }

    private static async Task<string> ResearchCountsAsync(bool reverse)
    {
        var documents = Documents(reverse);
        var (pairs, _) = await MemberPairsAsync(reverse);
        var operationalReady = OperationalReadyMembers(pairs.Keys);

        bool Holds(IGrouping<string, Doc> g, params string[] purposes) => g.Any(d =>
            AdmissibleKinds.Contains(d.Kind, StringComparer.Ordinal)
            && purposes.Contains(d.Purpose, StringComparer.Ordinal));

        var ready = documents
            .Where(g => Holds(g, "SpecificPurposeStatement", "MixedSpecificAndGenericPurpose")
                || (Holds(g, "GenericLawfulPurpose") && operationalReady.Contains(g.Key)))
            .Select(g => g.Key)
            .ToList();

        return FormattableString.Invariant($"members={ready.Count};pairs={ready.Sum(cik => pairs[cik])}");
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static string Path() =>
        Universe.RepositoryPath("declarations", "shariah-review", "owner-research-interpretation.json");

    private static JsonElement Declaration() =>
        JsonDocument.Parse(File.ReadAllText(Path())).RootElement.Clone();

    private static JsonElement Json(string file) => JsonDocument
        .Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-review", file)))
        .RootElement.Clone();

    private static JsonElement Json2(string file) => JsonDocument
        .Parse(File.ReadAllText(Universe.RepositoryPath("declarations", file)))
        .RootElement.Clone();

    private static ShariahInterpretationReviewDeclaration Review(string file) =>
        ShariahInterpretationReviewDeclaration.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-review", file)));

    private static ShariahInterpretationQuestion Question(string file) => Review(file).Question;

    private static OwnerResearchInterpretation Interpretation()
    {
        var declaration = Declaration();

        return OwnerResearchInterpretation.Create(
            declaration.GetProperty("BaseMethodologyKey").GetString()!,
            declaration.GetProperty("BaseMethodologyDigest").GetString()!,
            declaration.GetProperty("Review7QuestionDigest").GetString()!,
            declaration.GetProperty("Review7ResearchSelection").GetString()!,
            declaration.GetProperty("Review8QuestionDigest").GetString()!,
            declaration.GetProperty("Review8ResearchSelection").GetString()!,
            declaration.GetProperty("InterpretationVersion").GetInt32());
    }
}
