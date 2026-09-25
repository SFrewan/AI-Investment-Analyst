using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Compliance;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-1: the two interpretive questions, the contract that records their answers, and the
/// scenario arithmetic that says what each possible answer would be worth.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here answers REVIEW-7 or REVIEW-8.</strong> The scenarios below compute what
/// would follow from each reading; computing a consequence is not choosing one, and no test in this
/// file asserts that any option is correct. The fail-closed tests exist precisely to prove that the
/// scenario arithmetic cannot become behaviour while the questions are open.
/// </para>
/// <para>
/// <strong>Why the scenario engine lives in the test project.</strong> SHAR-REVIEW-1 §28 K requires
/// that scenario analysis cannot reach the canonical evaluator. The cheapest way to guarantee that
/// is for it not to exist in production at all, and an architecture rule asserts the compliance
/// namespace ships no scenario type.
/// </para>
/// <para>
/// Everything is read from sealed declarations in the repository. No database, no network, no
/// durable store, so this runs in the ordinary suite rather than behind a gate.
/// </para>
/// </remarks>
public sealed class SharReview1InterpretationTests
{
    private const string MethodologyDigest = "c428cfc03a5eab201d931adab2b15a6a557e468ed03c3a78114b84a2fd59e556";

    private const string MethodologyKey = "aaoifi.ss21.equity";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Recorded = new(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] BothReviews = { "REVIEW-7", "REVIEW-8" };

    private static readonly string[] SevenOnly = { "REVIEW-7" };

    private static readonly string[] EightOnly = { "REVIEW-8" };

    private static readonly string[] TwoConditions =
    {
        "the entity is a corporation", "the instrument is operative at the assessment date",
    };

    private static readonly string[] OneCondition = { "a condition" };

    private readonly ITestOutputHelper _output;

    public SharReview1InterpretationTests(ITestOutputHelper output) => _output = output;

    // ---- the sealed questions ------------------------------------------------------------------

    /// <summary>
    /// The two declarations parse, and both are open.
    /// </summary>
    /// <remarks>
    /// This is §28 A and §28 B in their plainest form: the evidence exists - 566 incorporation
    /// instruments are held and 119 members hold an objects clause - and neither question is
    /// thereby answered. A declaration that had drifted into <c>Resolved</c> would fail here.
    /// </remarks>
    [Theory]
    [InlineData("review-7.json", "REVIEW-7")]
    [InlineData("review-8.json", "REVIEW-8")]
    public void The_sealed_review_questions_parse_and_remain_open(string file, string reviewId)
    {
        var review = Load(file);

        Assert.Equal(reviewId, review.Question.ReviewId);
        Assert.Equal(MethodologyKey, review.Question.MethodologyKey);
        Assert.Equal(MethodologyDigest, review.Question.MethodologyDigest);
        Assert.Equal("3/4/1", review.Question.ClausePath);
        Assert.Equal(3, review.Question.Options.Count);

        Assert.Equal(ShariahDecisionStatus.Pending, review.Decision.Status);
        Assert.Equal(ShariahDecisionAuthorityKind.Unstated, review.Decision.AuthorityKind);
        Assert.Null(review.Decision.ChosenOptionKey);
        Assert.Null(review.Decision.DecisionDocumentDigest);
        Assert.False(review.Decision.IsActive);

        _output.WriteLine($"{reviewId} question {review.Question.Digest()}");
        _output.WriteLine($"{reviewId} decision {review.Decision.Digest()} ({review.Decision.Status})");
    }

    /// <summary>
    /// The two questions are genuinely different questions.
    /// </summary>
    /// <remarks>
    /// SHAR-REVIEW-1 §3 forbids merging them. They share a clause, so sharing a clause is not
    /// enough to make them one question; what separates them is that a reviewer could answer either
    /// way on one without that settling the other.
    /// </remarks>
    [Fact]
    public void The_two_questions_are_separate_and_separately_digested()
    {
        var seven = Load("review-7.json");
        var eight = Load("review-8.json");

        Assert.Equal(seven.Question.ClausePath, eight.Question.ClausePath);
        Assert.NotEqual(seven.Question.Digest(), eight.Question.Digest());
        Assert.NotEqual(seven.Decision.Digest(), eight.Decision.Digest());

        Assert.Empty(seven.Question.Options.Select(o => o.OptionKey)
            .Intersect(eight.Question.Options.Select(o => o.OptionKey), StringComparer.Ordinal));
    }

    // ---- §28 failure injections ----------------------------------------------------------------

    /// <summary>C: a decision a model produced is refused.</summary>
    [Theory]
    [InlineData(ShariahDecisionAuthorityKind.ModelGeneratedNote)]
    [InlineData(ShariahDecisionAuthorityKind.DeveloperAssertion)]
    [InlineData(ShariahDecisionAuthorityKind.UserPreference)]
    [InlineData(ShariahDecisionAuthorityKind.CommercialScreener)]
    [InlineData(ShariahDecisionAuthorityKind.Unstated)]
    public void An_unauthorised_source_cannot_resolve_a_review(ShariahDecisionAuthorityKind kind)
    {
        var question = Load("review-7.json").Question;

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.Resolved,
            "R7-A",
            Array.Empty<string>(),
            effectiveFromUtc: null,
            scope: "the sealed 400",
            authorityKind: kind,
            authorityReference: "https://example.invalid/decision",
            decisionDocumentDigest: new string('a', 64),
            recordedAtUtc: Recorded,
            supersedesDecisionDigest: null,
            notes: string.Empty));

        Assert.Equal("ShariahInterpretation.UnauthorisedDecision", error.Rule);
        Assert.False(ShariahInterpretationDecision.IsAuthoritative(kind));
    }

    /// <summary>D: an authorised kind without a followable reference is refused.</summary>
    [Fact]
    public void A_decision_without_an_authority_reference_is_refused()
    {
        var question = Load("review-8.json").Question;

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.Resolved,
            "R8-A",
            Array.Empty<string>(),
            null,
            "the sealed 400",
            ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
            authorityReference: "   ",
            decisionDocumentDigest: new string('b', 64),
            recordedAtUtc: Recorded,
            supersedesDecisionDigest: null,
            notes: string.Empty));

        Assert.Equal("ShariahInterpretation.AuthorityReferenceMissing", error.Rule);
    }

    /// <summary>E: a decision-document digest that is not a digest is refused.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not-a-digest")]
    [InlineData("abc")]
    public void A_decision_document_must_carry_a_real_digest(string digest)
    {
        var question = Load("review-8.json").Question;

        Assert.Throws<DomainValidationException>(() => ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.Resolved,
            "R8-A",
            Array.Empty<string>(),
            null,
            "the sealed 400",
            ShariahDecisionAuthorityKind.AuthorizedQualifiedShariahReviewer,
            "reviewer-authority-7",
            decisionDocumentDigest: digest,
            recordedAtUtc: Recorded,
            supersedesDecisionDigest: null,
            notes: string.Empty));
    }

    /// <summary>E, at the declaration boundary: an edited file no longer matches its own digest.</summary>
    [Fact]
    public void A_declaration_edited_after_sealing_is_refused()
    {
        var json = File.ReadAllText(ReviewPath("review-7.json"));

        var tampered = json.Replace(
            "\"QuestionVersion\": 1",
            "\"QuestionVersion\": 2",
            StringComparison.Ordinal);

        Assert.NotEqual(json, tampered);

        var error = Assert.Throws<DomainRuleViolationException>(
            () => ShariahInterpretationReviewDeclaration.Parse(tampered));

        Assert.Equal("ShariahInterpretation.QuestionDigestMismatch", error.Rule);
    }

    /// <summary>F: a decision taken against another methodology cannot join this profile.</summary>
    [Fact]
    public void A_decision_from_another_methodology_is_refused()
    {
        var other = ShariahInterpretationQuestion.Create(
            "REVIEW-7",
            MethodologyKey,
            new string('c', 64),
            "3/4/1",
            1,
            "the same question asked against a different transcription",
            new[] { Option("R7-A") });

        var decision = Resolved(other, "R7-A");

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationProfile.Create(
            MethodologyDigest,
            SevenOnly,
            new[] { decision }));

        Assert.Equal("ShariahInterpretation.DecisionFromAnotherMethodology", error.Rule);
    }

    /// <summary>G: a decision cannot choose an option the question never offered.</summary>
    /// <remarks>
    /// This is how a wrong-clause decision actually presents itself. A decision is bound to a
    /// question digest, and the question digest covers the clause path, so a decision written for
    /// another clause is a decision whose option keys do not exist here.
    /// </remarks>
    [Fact]
    public void A_decision_cannot_choose_an_option_the_question_never_offered()
    {
        var seven = Load("review-7.json").Question;

        var error = Assert.Throws<DomainRuleViolationException>(
            () => Resolved(seven, "R8-A"));

        Assert.Equal("ShariahInterpretation.OptionNotOffered", error.Rule);
    }

    /// <summary>H: a superseded decision is not active and does not make a policy ready.</summary>
    [Fact]
    public void A_superseded_decision_is_not_active()
    {
        var question = Load("review-7.json").Question;

        var superseded = ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.Superseded,
            chosenOptionKey: null,
            Array.Empty<string>(),
            null,
            "the sealed 400",
            ShariahDecisionAuthorityKind.Unstated,
            null,
            null,
            Recorded,
            supersedesDecisionDigest: null,
            notes: "replaced by a later ruling");

        Assert.False(superseded.IsActive);

        var profile = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            SevenOnly,
            new[] { superseded });

        Assert.Null(profile.ActiveDecision("REVIEW-7"));
        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
    }

    /// <summary>I: two active answers to one question fail closed rather than picking one.</summary>
    [Fact]
    public void Conflicting_active_decisions_refuse_rather_than_choosing()
    {
        var question = Load("review-7.json").Question;

        var profile = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            SevenOnly,
            new[] { Resolved(question, "R7-A"), Resolved(question, "R7-B") });

        var error = Assert.Throws<DomainRuleViolationException>(() => profile.ActiveDecision("REVIEW-7"));

        Assert.Equal("ShariahInterpretation.ConflictingActiveDecisions", error.Rule);
    }

    /// <summary>J: conditions are carried exactly, and cannot be dropped by restating the status.</summary>
    [Fact]
    public void Conditions_are_enforced_exactly()
    {
        var question = Load("review-7.json").Question;

        var conditional = ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.ResolvedWithConditions,
            "R7-C",
            TwoConditions,
            null,
            "the sealed 400",
            ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
            "board-resolution-2026-01",
            new string('d', 64),
            Recorded,
            null,
            string.Empty);

        Assert.Equal(2, conditional.Conditions.Count);
        Assert.True(conditional.IsActive);

        // Conditions sort canonically, so the order they were written in is not semantic.
        Assert.Equal(
            conditional.Conditions.OrderBy(c => c, StringComparer.Ordinal),
            conditional.Conditions);

        // Resolved-with-conditions requires conditions; Resolved forbids them.
        Assert.Equal(
            "ShariahInterpretation.ConditionsMissing",
            Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationDecision.Create(
                question, ShariahDecisionStatus.ResolvedWithConditions, "R7-C",
                Array.Empty<string>(), null, "scope",
                ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision, "ref",
                new string('d', 64), Recorded, null, string.Empty)).Rule);

        Assert.Equal(
            "ShariahInterpretation.UnconditionalDecisionCarriesConditions",
            Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationDecision.Create(
                question, ShariahDecisionStatus.Resolved, "R7-C",
                OneCondition, null, "scope",
                ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision, "ref",
                new string('d', 64), Recorded, null, string.Empty)).Rule);
    }

    /// <summary>L: reordering the options is not a semantic change.</summary>
    [Fact]
    public void Reordering_the_options_does_not_change_the_question_digest()
    {
        var options = new[] { Option("R7-A"), Option("R7-B"), Option("R7-C") };

        var forward = ShariahInterpretationQuestion.Create(
            "REVIEW-7", MethodologyKey, MethodologyDigest, "3/4/1", 1, "issue", options);

        var reversed = ShariahInterpretationQuestion.Create(
            "REVIEW-7", MethodologyKey, MethodologyDigest, "3/4/1", 1, "issue", options.Reverse().ToArray());

        Assert.Equal(forward.Digest(), reversed.Digest());

        // But changing an option's text is a semantic change.
        var altered = ShariahInterpretationQuestion.Create(
            "REVIEW-7", MethodologyKey, MethodologyDigest, "3/4/1", 1, "issue",
            new[] { Option("R7-A"), Option("R7-B"), Option("R7-C", "a different consequence") });

        Assert.NotEqual(forward.Digest(), altered.Digest());
    }

    /// <summary>
    /// The recording instant is not part of the ruling.
    /// </summary>
    /// <remarks>
    /// §16 forbids a run timestamp in semantic identity. Two people typing the same ruling in on
    /// different days must produce one digest, or the decision's identity would depend on
    /// clerical history.
    /// </remarks>
    [Fact]
    public void When_a_decision_was_typed_in_is_not_part_of_its_identity()
    {
        var question = Load("review-7.json").Question;

        var monday = Resolved(question, "R7-A", recordedAt: new DateTime(2026, 9, 21, 0, 0, 0, DateTimeKind.Utc));
        var friday = Resolved(question, "R7-A", recordedAt: new DateTime(2026, 9, 25, 9, 30, 0, DateTimeKind.Utc));

        Assert.Equal(monday.Digest(), friday.Digest());

        // An effective date, by contrast, is part of the ruling.
        var effective = ShariahInterpretationDecision.Create(
            question, ShariahDecisionStatus.Resolved, "R7-A", Array.Empty<string>(),
            effectiveFromUtc: new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            scope: "the sealed 400",
            authorityKind: ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
            authorityReference: "board-resolution-2026-01",
            decisionDocumentDigest: new string('e', 64),
            recordedAtUtc: Recorded, supersedesDecisionDigest: null, notes: string.Empty);

        Assert.NotEqual(monday.Digest(), effective.Digest());
    }

    // ---- §17, §18, §19: fail-closed and the policy layer ----------------------------------------

    /// <summary>
    /// While either question is open there is no effective policy digest at all.
    /// </summary>
    /// <remarks>
    /// This is the load-bearing fail-closed test. §19 requires that a certificate of incorporation
    /// cannot silently satisfy the memorandum requirement and a generic clause cannot silently
    /// satisfy the objectives requirement. Both are true here because the policy that would
    /// execute them does not exist.
    /// </remarks>
    [Fact]
    public void No_effective_policy_exists_while_either_question_is_open()
    {
        var profile = SealedProfile();

        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
        Assert.Equal(BothReviews, profile.UnresolvedReviewIds());

        // The review layer still has an identity, so a report can say what it was produced against.
        Assert.Equal(64, profile.ReviewDigest().Length);

        _output.WriteLine($"ShariahInterpretationReviewDigest  {profile.ReviewDigest()}");
        _output.WriteLine("EffectiveShariahPolicyDigest       (none - both questions open)");
    }

    /// <summary>
    /// Answering one question does not make the policy ready.
    /// </summary>
    [Fact]
    public void Answering_only_one_question_is_not_enough()
    {
        var seven = Load("review-7.json").Question;
        var eight = Load("review-8.json").Decision;

        var profile = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            BothReviews,
            new[] { Resolved(seven, "R7-A"), eight });

        Assert.NotNull(profile.ActiveDecision("REVIEW-7"));
        Assert.Null(profile.ActiveDecision("REVIEW-8"));
        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
        Assert.Equal(EightOnly, profile.UnresolvedReviewIds());
    }

    /// <summary>
    /// With both answered a policy digest exists, and it binds the base methodology unchanged.
    /// </summary>
    /// <remarks>
    /// Constructed from hypothetical authorised decisions so that the mechanism is proven to work.
    /// It proves the shape of the successor identity, not that anybody has ruled: §17 requires the
    /// sealed methodology digest to survive untouched underneath, and it does.
    /// </remarks>
    [Fact]
    public void A_policy_digest_appears_only_when_both_are_answered_and_never_rewrites_the_methodology()
    {
        var seven = Load("review-7.json").Question;
        var eight = Load("review-8.json").Question;

        var profile = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            BothReviews,
            new[] { Resolved(seven, "R7-A"), Resolved(eight, "R8-B") });

        Assert.True(profile.IsReady);

        var policy = profile.EffectivePolicyDigest();

        Assert.NotNull(policy);
        Assert.Equal(MethodologyDigest, profile.BaseMethodologyDigest);
        Assert.NotEqual(MethodologyDigest, policy);

        // A different answer is a different policy over the same standard.
        var other = ShariahInterpretationProfile.Create(
            MethodologyDigest,
            BothReviews,
            new[] { Resolved(seven, "R7-A"), Resolved(eight, "R8-A") });

        Assert.NotEqual(policy, other.EffectivePolicyDigest());
        Assert.Equal(MethodologyDigest, other.BaseMethodologyDigest);
    }

    /// <summary>
    /// The sealed methodology declaration still carries the digest SHAR-1B sealed.
    /// </summary>
    [Fact]
    public void The_base_methodology_digest_is_unchanged()
    {
        var json = File.ReadAllText(Universe.RepositoryPath("declarations", "shar1b-aaoifi-applicability-readiness.json"));

        Assert.Contains(MethodologyDigest, json, StringComparison.Ordinal);
    }

    // ---- §9, §10, §11: the scenario matrix -------------------------------------------------------

    /// <summary>
    /// What each reading would be worth, in members and in cutoff-member pairs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Computed from the sealed constitutional content manifest, which carries one line per
    /// document with its CIK, its content-derived document kind and its purpose specificity, and
    /// from the sealed 400-member roster for the historical denominator. Nothing here reads a
    /// database or a network.
    /// </para>
    /// <para>
    /// The denominator is reproduced before it is used: the 57 monthly cutoffs over the sealed
    /// membership spans must come to 18,327 pairs, the figure SHAR-DATA-1A″ sealed. If the
    /// reconstruction disagreed, every scenario pair count below would be built on a different
    /// universe and the test would fail rather than report.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task The_scenario_matrix_is_computed_from_sealed_evidence()
    {
        var documents = ConstitutionalDocuments();
        var (memberPairs, totalPairs) = await MemberPairsAsync();

        Assert.Equal(18327, totalPairs);
        Assert.Equal(400, memberPairs.Count);

        var operationalReady = OperationalReadyMembers(memberPairs.Keys);

        Assert.Equal(378, operationalReady.Count);

        _output.WriteLine($"historical denominator reproduced: {totalPairs} pairs over {memberPairs.Count} members");
        _output.WriteLine("");

        var rows = new List<string>();

        foreach (var r7 in Review7Scenarios)
        {
            foreach (var r8 in Review8Scenarios)
            {
                var members = documents
                    .Where(group => Qualifies(group.ToList(), r7, r8, operationalReady.Contains(group.Key)))
                    .Select(group => group.Key)
                    .OrderBy(cik => cik, StringComparer.Ordinal)
                    .ToList();

                var pairs = members.Sum(cik => memberPairs[cik]);

                rows.Add($"{r7.Key}|{r8.Key}|{members.Count}|{pairs}");
            }
        }

        foreach (var row in rows)
        {
            var parts = row.Split('|');

            _output.WriteLine(
                $"  {parts[0]} x {parts[1]}  strict-ready members {parts[2],3}   historical pairs {parts[3],6}");
        }

        // The matrix is a function of the sealed evidence, so it has a digest of its own.
        var digest = Digest("shar-review-1-scenario-matrix@1", rows);

        _output.WriteLine("");
        _output.WriteLine($"ScenarioMatrixDigest  {digest}");

        // R7-B x R8-B is the most restrictive combination and must not exceed the most permissive.
        var permissive = Count(rows, "R7-A", "R8-A");
        var restrictive = Count(rows, "R7-B", "R8-B");

        Assert.True(restrictive <= permissive, "a narrower reading cannot admit more members");

        // Nothing in this file resolves anything: the sealed profile is still not ready.
        Assert.False(SealedProfile().IsReady);
    }

    /// <summary>
    /// Shuffling the inputs does not change the matrix.
    /// </summary>
    /// <remarks>
    /// §27. Companies, documents, scenario enumeration and cutoffs are all reordered, and the
    /// digest is required to be identical. An order-dependent scenario count would mean the
    /// impact figures quoted to a reviewer depended on how a file happened to be sorted.
    /// </remarks>
    [Fact]
    public async Task The_scenario_matrix_is_order_invariant()
    {
        var forward = await MatrixDigestAsync(reverse: false);
        var reversed = await MatrixDigestAsync(reverse: true);

        Assert.Equal(forward, reversed);

        _output.WriteLine($"forward  {forward}");
        _output.WriteLine($"reversed {reversed}");
    }

    // ---- §21 and §22: M7 decomposition and the value of acquiring more --------------------------

    /// <summary>
    /// M7 split into the parts acquisition can reduce and the parts only a reviewer can.
    /// </summary>
    /// <remarks>
    /// The point of the split is that the three components have different remedies, and the single
    /// overloaded figure SHAR-DATA-1A″ reported as <c>DataCoverage</c> hid that two of the three
    /// cannot be reduced by acquiring anything at all.
    /// </remarks>
    [Fact]
    public async Task M7_decomposes_into_components_with_different_remedies()
    {
        var documents = ConstitutionalDocuments();
        var (memberPairs, _) = await MemberPairsAsync();

        var withClause = documents
            .Where(group => group.Any(d => d.Purpose is "GenericLawfulPurpose" or "MixedSpecificAndGenericPurpose"))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var genericOnly = documents
            .Where(group => group.Any(d => d.Purpose == "GenericLawfulPurpose")
                && !group.Any(d => d.Purpose == "MixedSpecificAndGenericPurpose"))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var m7a = memberPairs.Keys.Where(cik => !withClause.Contains(cik)).ToList();
        var m7b = withClause.ToList();
        var m7c = genericOnly.ToList();

        Assert.Equal(119, m7b.Count);
        Assert.Equal(116, m7c.Count);
        Assert.Equal(281, m7a.Count);

        _output.WriteLine("M7 decomposition over the sealed 400:");
        _output.WriteLine($"  M7A data coverage                  members {m7a.Count,3}  pairs {m7a.Sum(c => memberPairs[c]),6}  reducible by acquisition");
        _output.WriteLine($"  M7B equivalence interpretation     members {m7b.Count,3}  pairs {m7b.Sum(c => memberPairs[c]),6}  REVIEW-7 only");
        _output.WriteLine($"  M7C generic-purpose interpretation members {m7c.Count,3}  pairs {m7c.Sum(c => memberPairs[c]),6}  REVIEW-8 only");
    }

    /// <summary>
    /// No quantity of further charters can close an unresolved interpretation gate.
    /// </summary>
    /// <remarks>
    /// §22 asks what acquiring the remaining 281 would be worth while the questions are open, and
    /// the answer is structural rather than statistical: strict readiness is a conjunction that
    /// includes an active decision, and acquisition does not produce decisions. The observed
    /// generic fraction is reported as a measured bound, not as a prediction.
    /// </remarks>
    [Fact]
    public async Task Further_acquisition_cannot_close_an_interpretation_gate()
    {
        var documents = ConstitutionalDocuments();
        var (memberPairs, _) = await MemberPairsAsync();

        var withClause = documents
            .Where(group => group.Any(d => d.Purpose is "GenericLawfulPurpose" or "MixedSpecificAndGenericPurpose"))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var generic = documents.SelectMany(g => g).Count(d => d.Purpose == "GenericLawfulPurpose");
        var mixed = documents.SelectMany(g => g).Count(d => d.Purpose == "MixedSpecificAndGenericPurpose");
        var missing = memberPairs.Keys.Count(cik => !withClause.Contains(cik));

        var observedGenericFraction = (double)generic / (generic + mixed);

        _output.WriteLine("value of acquiring the remaining charters, while REVIEW-7/8 are open:");
        _output.WriteLine($"  members with a usable objects clause        {withClause.Count}");
        _output.WriteLine($"  documents stating a generic clause          {generic}");
        _output.WriteLine($"  documents stating specific and generic      {mixed}");
        _output.WriteLine($"  observed generic fraction                   {observedGenericFraction:P1}");
        _output.WriteLine($"  members still without any clause            {missing}");
        _output.WriteLine($"  best case, all {missing} acquire a specific clause  strict-ready members 0");
        _output.WriteLine($"  worst case, all {missing} acquire a generic clause   strict-ready members 0");

        // Both bounds are zero, and that is the finding: the bound does not depend on what the
        // documents turn out to say, because the gate is not a document gate.
        var profile = SealedProfile();

        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());

        Assert.Equal(150, generic);
        Assert.Equal(3, mixed);
        Assert.Equal(281, missing);
        Assert.True(observedGenericFraction > 0.97);
    }

    // ---- scenario definitions --------------------------------------------------------------------

    /// <summary>The document kinds each reading of REVIEW-7 would admit.</summary>
    private static readonly IReadOnlyList<(string Key, string[] AdmissibleKinds)> Review7Scenarios = new[]
    {
        ("R7-A", new[]
        {
            "IncorporationConstitution", "RestatedIncorporationConstitution",
            "AmendmentToIncorporationConstitution", "ForeignMemorandumAndArticles",
            "ForeignArticlesOrStatutes",
        }),
        ("R7-B", new[] { "ForeignMemorandumAndArticles", "ForeignArticlesOrStatutes" }),
        ("R7-C", new[]
        {
            "IncorporationConstitution", "RestatedIncorporationConstitution",
            "ForeignMemorandumAndArticles", "ForeignArticlesOrStatutes",
        }),
    };

    /// <summary>The purpose findings each reading of REVIEW-8 would accept.</summary>
    private static readonly IReadOnlyList<(string Key, string[] AcceptedPurposes, bool NeedsOperational)>
        Review8Scenarios = new[]
    {
        ("R8-A", new[] { "GenericLawfulPurpose", "MixedSpecificAndGenericPurpose" }, false),
        ("R8-B", new[] { "MixedSpecificAndGenericPurpose" }, false),
        ("R8-C", new[] { "GenericLawfulPurpose", "MixedSpecificAndGenericPurpose" }, true),
    };

    private static bool Qualifies(
        IReadOnlyList<ConstitutionalDocument> held,
        (string Key, string[] AdmissibleKinds) r7,
        (string Key, string[] AcceptedPurposes, bool NeedsOperational) r8,
        bool operationalReady)
    {
        if (r8.NeedsOperational && !operationalReady)
        {
            return false;
        }

        return held.Any(document =>
            r7.AdmissibleKinds.Contains(document.Kind, StringComparer.Ordinal)
            && r8.AcceptedPurposes.Contains(document.Purpose, StringComparer.Ordinal));
    }

    // ---- reading the sealed evidence --------------------------------------------------------------

    private sealed record ConstitutionalDocument(string Cik, string Kind, string Purpose);

    private static List<IGrouping<string, ConstitutionalDocument>> ConstitutionalDocuments(bool reverse = false)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shar-data-1a-double-prime-constitutional-content.json")));

        var rows = document.RootElement.GetProperty("Documents")
            .EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(parts => parts.Length == 12)
            .Select(parts => new ConstitutionalDocument(parts[0], parts[8], parts[9]))
            .ToList();

        if (reverse)
        {
            rows.Reverse();
        }

        return rows.GroupBy(row => row.Cik, StringComparer.Ordinal).ToList();
    }

    private static async Task<(Dictionary<string, int> MemberPairs, int Total)> MemberPairsAsync(bool reverse = false)
    {
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var cutoffs = MonthlyCutoffs();

        if (reverse)
        {
            cutoffs.Reverse();
            members.Reverse();
        }

        var pairs = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var member in members)
        {
            var from = member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var to = member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);

            var covered = cutoffs.Count(cutoff => cutoff >= from && cutoff <= to);

            pairs[member.Cik] = pairs.TryGetValue(member.Cik, out var existing)
                ? Math.Max(existing, covered)
                : covered;
        }

        return (pairs, pairs.Values.Sum());
    }

    /// <summary>
    /// The members holding operational business-activity evidence.
    /// </summary>
    /// <remarks>
    /// Derived as the sealed 400 less the 22 the staged manifest names unresolved, which is the
    /// same partition that produced <c>OperationalActivityEvidenceReady = 378</c>. Reading the
    /// names rather than the count means the set, not just its size, comes from the seal.
    /// </remarks>
    private static HashSet<string> OperationalReadyMembers(IEnumerable<string> sealedMembers)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shar-data-1a-double-prime-staged-business-evidence.json")));

        var unresolved = document.RootElement.GetProperty("UnresolvedMembers")
            .EnumerateArray()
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

    private static async Task<string> MatrixDigestAsync(bool reverse)
    {
        var documents = ConstitutionalDocuments(reverse);
        var (memberPairs, _) = await MemberPairsAsync(reverse);
        var operationalReady = OperationalReadyMembers(memberPairs.Keys);

        var r7 = reverse ? Review7Scenarios.Reverse().ToList() : Review7Scenarios.ToList();
        var r8 = reverse ? Review8Scenarios.Reverse().ToList() : Review8Scenarios.ToList();

        var rows = new List<string>();

        foreach (var seven in r7)
        {
            foreach (var eight in r8)
            {
                var members = documents
                    .Where(group => Qualifies(group.ToList(), seven, eight, operationalReady.Contains(group.Key)))
                    .Select(group => group.Key)
                    .ToList();

                rows.Add($"{seven.Key}|{eight.Key}|{members.Count}|{members.Sum(cik => memberPairs[cik])}");
            }
        }

        return Digest("shar-review-1-scenario-matrix@1", rows);
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static ShariahInterpretationProfile SealedProfile() => ShariahInterpretationProfile.Create(
        MethodologyDigest,
        BothReviews,
        new[] { Load("review-7.json").Decision, Load("review-8.json").Decision });

    private static ShariahInterpretationReviewDeclaration Load(string file) =>
        ShariahInterpretationReviewDeclaration.Parse(File.ReadAllText(ReviewPath(file)));

    private static string ReviewPath(string file) =>
        Universe.RepositoryPath("declarations", "shariah-review", file);

    private static ShariahInterpretationOption Option(string key, string consequence = "a consequence") =>
        ShariahInterpretationOption.Create(key, $"the reading named {key}", consequence);

    private static ShariahInterpretationDecision Resolved(
        ShariahInterpretationQuestion question,
        string optionKey,
        DateTime? recordedAt = null)
        => ShariahInterpretationDecision.Create(
            question,
            ShariahDecisionStatus.Resolved,
            optionKey,
            Array.Empty<string>(),
            effectiveFromUtc: null,
            scope: "the sealed 400",
            authorityKind: ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
            authorityReference: "hypothetical-authority-for-a-mechanism-test",
            decisionDocumentDigest: new string('f', 64),
            recordedAtUtc: recordedAt ?? Recorded,
            supersedesDecisionDigest: null,
            notes: string.Empty);

    private static int Count(IEnumerable<string> rows, string r7, string r8) => rows
        .Select(row => row.Split('|'))
        .Where(parts => parts[0] == r7 && parts[1] == r8)
        .Select(parts => int.Parse(parts[2], CultureInfo.InvariantCulture))
        .Single();

    /// <summary>
    /// The same canonical rule the domain uses, restated here so the test does not borrow the
    /// implementation it is checking the shape of.
    /// </summary>
    private static string Digest(string schema, List<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines.OrderBy(line => line, StringComparer.Ordinal))
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }
}
