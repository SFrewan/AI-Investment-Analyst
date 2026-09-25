using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Compliance;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-1H: the reviewer package, the authority model, and the intake that is the only
/// route by which an interpretive question can become answered.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No decision artifact has been supplied</strong>, so every test here that involves a
/// resolved decision constructs a hypothetical authority in order to prove a mechanism. None of
/// them writes a resolved artifact to the repository, and the two sealed reviews remain Pending
/// throughout - asserted at the end of the mechanism tests rather than assumed.
/// </para>
/// </remarks>
public sealed class SharReview1hHandoffTests
{
    private const string PackageDigest = "b1c20bafa110bcab6809c4ed6f94f0edf4f86db8944819d1fb16a4855a78111c";

    private static readonly DateTime Recorded = new(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] BothReviews = { "REVIEW-7", "REVIEW-8" };

    private static readonly string[] SevenOnly = { "REVIEW-7" };

    private static readonly string[] EightOnly = { "REVIEW-8" };

    private static readonly string[] OneCondition = { "the entity is a corporation" };

    /// <summary>
    /// Language that would tell a reviewer what to conclude.
    /// </summary>
    /// <remarks>
    /// §25. The package may state consequences and must not state preferences. These are checked
    /// as whole phrases rather than as single words, so that "the best available evidence" does not
    /// trip a search for "best".
    /// </remarks>
    private static readonly string[] LeadingPhrases =
    {
        "recommended option", "preferred ruling", "best choice", "we recommend", "you should choose",
        "the correct answer", "most appropriate option", "is preferable", "we suggest choosing",
    };

    /// <summary>
    /// Financial-performance material that must never reach a reviewer.
    /// </summary>
    /// <remarks>
    /// §10. The separation is mandatory: a ruling must not be influenced by whether it makes the
    /// strategy look better or worse, so the package carries no return, ranking or valuation
    /// information at all.
    /// </remarks>
    private static readonly string[] PerformancePhrases =
    {
        "most profitable", "highest return", "expected return", "quintile", "sharpe",
        "backtest", "annualised return", "annualized return", "outperform", "alpha ",
        "buy recommendation", "sell recommendation", "price target", "total return",
    };

    private readonly ITestOutputHelper _output;

    public SharReview1hHandoffTests(ITestOutputHelper output) => _output = output;

    // ---- the package -----------------------------------------------------------------------

    /// <summary>
    /// The package is generated from the seals and written where a human can collect it.
    /// </summary>
    [Fact]
    public void The_reviewer_package_is_built_from_sealed_evidence()
    {
        var inputs = SharReview1hReviewerPackage.Load();
        var files = SharReview1hReviewerPackage.Build(inputs);

        Assert.Equal(9, files.Count);
        Assert.All(files, file => Assert.False(string.IsNullOrWhiteSpace(file.Content)));

        var root = Universe.RepositoryPath(
            "artifacts", "shariah-review", "SHAR-REVIEW-1H", "reviewer-package");

        Directory.CreateDirectory(root);

        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(root, file.Name), file.Content);
        }

        var digest = SharReview1hReviewerPackage.PackageDigest(inputs, files);

        _output.WriteLine($"ExternalShariahReviewPackageDigest  {digest}");

        foreach (var file in files)
        {
            _output.WriteLine($"  {SharReview1hReviewerPackage.Sha256(file.Content)}  {file.Name}");
        }

        Assert.Equal(PackageDigest, digest);
    }

    /// <summary>
    /// The tracked manifest states the digests the package actually has.
    /// </summary>
    /// <remarks>
    /// The package itself is a generated artifact and is not tracked, so the manifest is what makes
    /// "this is what the reviewer was shown" checkable later. It is verified file by file rather
    /// than on the aggregate digest alone, so a single document drifting is named.
    /// </remarks>
    [Fact]
    public void The_tracked_manifest_matches_the_generated_package()
    {
        var inputs = SharReview1hReviewerPackage.Load();
        var files = SharReview1hReviewerPackage.Build(inputs);

        using var manifest = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shariah-review", "review-package-manifest.json")));

        var root = manifest.RootElement;

        Assert.Equal(
            root.GetProperty("ExternalShariahReviewPackageDigest").GetString(),
            SharReview1hReviewerPackage.PackageDigest(inputs, files));

        var declared = root.GetProperty("Files").EnumerateArray()
            .ToDictionary(f => f.GetProperty("Name").GetString()!, f => f.GetProperty("Sha256").GetString()!);

        Assert.Equal(files.Count, declared.Count);

        foreach (var file in files)
        {
            Assert.True(declared.ContainsKey(file.Name), $"{file.Name} is not declared");
            Assert.Equal(declared[file.Name], SharReview1hReviewerPackage.Sha256(file.Content));
        }

        // The waiting state is recorded, and recorded as not resolved.
        Assert.False(root.GetProperty("ExternalDecisionArtifactReceived").GetBoolean());
        Assert.False(root.GetProperty("Review7Resolved").GetBoolean());
        Assert.False(root.GetProperty("Review8Resolved").GetBoolean());
        Assert.False(root.GetProperty("EffectiveShariahPolicyReady").GetBoolean());
        Assert.True(root.GetProperty("AwaitingExternalShariahDecision").GetBoolean());
    }

    /// <summary>
    /// The package is a function of the seals, not of the machine that built it.
    /// </summary>
    /// <remarks>
    /// §24 and §29. Built twice in one process and compared; and the digest inputs are asserted to
    /// contain no absolute path, user name or machine name, which is the failure mode that would
    /// make two environments disagree.
    /// </remarks>
    [Fact]
    public void The_package_digest_is_stable_and_carries_no_environment()
    {
        var first = SharReview1hReviewerPackage.Load();
        var second = SharReview1hReviewerPackage.Load();

        var a = SharReview1hReviewerPackage.PackageDigest(first, SharReview1hReviewerPackage.Build(first));
        var b = SharReview1hReviewerPackage.PackageDigest(second, SharReview1hReviewerPackage.Build(second));

        Assert.Equal(a, b);

        var everything = string.Join("\n", SharReview1hReviewerPackage.Build(first).Select(f => f.Content));

        Assert.DoesNotContain("C:\\Users", everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AIInvestmentEvidence", everything, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reordering the sealed inputs does not change the package.
    /// </summary>
    /// <remarks>
    /// §30. The file set is canonically ordered by name and the digest lines are sorted, so a
    /// package assembled in a different order is the same package.
    /// </remarks>
    [Fact]
    public void The_package_is_order_invariant()
    {
        var inputs = SharReview1hReviewerPackage.Load();

        var forward = SharReview1hReviewerPackage.Build(inputs);
        var reversed = SharReview1hReviewerPackage.Build(inputs).AsEnumerable().Reverse().ToList();

        Assert.Equal(
            SharReview1hReviewerPackage.PackageDigest(inputs, forward),
            SharReview1hReviewerPackage.PackageDigest(inputs, reversed));

        Assert.Equal(forward.Select(f => f.Name), forward.Select(f => f.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>K: the package must not tell the reviewer what to conclude.</summary>
    [Fact]
    public void The_package_contains_no_leading_language()
    {
        var everything = Everything();

        foreach (var phrase in LeadingPhrases)
        {
            Assert.DoesNotContain(phrase, everything, StringComparison.OrdinalIgnoreCase);
        }

        // And it says so positively, rather than merely omitting the language.
        Assert.Contains("not arguments for choosing a", everything, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("is **not** preferred", everything, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>L: the package must carry no investment-performance material.</summary>
    [Fact]
    public void The_package_contains_no_investment_performance_information()
    {
        var everything = Everything();

        foreach (var phrase in PerformancePhrases)
        {
            Assert.DoesNotContain(phrase, everything, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("No financial outcome", everything, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The unofficial draft is never presented as equal in authority.
    /// </summary>
    /// <remarks>
    /// §5 requires it to be clearly marked and forbids the package from visually implying equal
    /// authority. The Arabic normative edition is listed first, the draft carries AAOIFI's own
    /// description of it, and the words UNOFFICIAL and NON-AUTHORITATIVE appear beside it.
    /// </remarks>
    [Fact]
    public void The_draft_translation_is_marked_non_authoritative()
    {
        var everything = Everything();

        Assert.Contains("UNOFFICIAL", everything, StringComparison.Ordinal);
        Assert.Contains("NON-AUTHORITATIVE", everything, StringComparison.Ordinal);
        Assert.Contains("not a source of ruling", everything, StringComparison.OrdinalIgnoreCase);

        var manifest = SharReview1hReviewerPackage.Build(SharReview1hReviewerPackage.Load())
            .Single(file => file.Name == "source-manifest.json");

        using var document = JsonDocument.Parse(manifest.Content);

        var sources = document.RootElement.GetProperty("Sources").EnumerateArray().ToList();

        // The normative Arabic edition is listed first, ahead of both English renderings.
        Assert.Equal("ar", sources[0].GetProperty("Language").GetString());
        Assert.Equal("OFFICIAL", sources[0].GetProperty("Authority").GetString());
        Assert.StartsWith("UNOFFICIAL", sources[2].GetProperty("Authority").GetString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The decision template accepts only the closed vocabulary.
    /// </summary>
    /// <remarks>§11 forbids arbitrary magic strings.</remarks>
    [Fact]
    public void The_decision_template_offers_only_the_closed_vocabulary()
    {
        var template = SharReview1hReviewerPackage.Build(SharReview1hReviewerPackage.Load())
            .Single(file => file.Name == "reviewer-decision-template.json");

        using var document = JsonDocument.Parse(template.Content);

        var decisions = document.RootElement.GetProperty("Decisions").EnumerateArray().ToList();

        Assert.Equal(
            SharReview1hReviewerPackage.Review7Vocabulary,
            decisions[0].GetProperty("AllowedDecisionOptions").EnumerateArray().Select(v => v.GetString()!));

        Assert.Equal(
            SharReview1hReviewerPackage.Review8Vocabulary,
            decisions[1].GetProperty("AllowedDecisionOptions").EnumerateArray().Select(v => v.GetString()!));

        Assert.Contains("ArtificialIntelligence",
            document.RootElement.GetProperty("RejectedAuthorityTypes").EnumerateArray().Select(v => v.GetString()!));
    }

    // ---- §31 failure injections ----------------------------------------------------------------

    /// <summary>A and C: a model or a commercial screener cannot be an authority at all.</summary>
    [Theory]
    [InlineData(ShariahAuthorityType.ArtificialIntelligence)]
    [InlineData(ShariahAuthorityType.Developer)]
    [InlineData(ShariahAuthorityType.Anonymous)]
    [InlineData(ShariahAuthorityType.CommercialScreener)]
    [InlineData(ShariahAuthorityType.UserPreferenceOnly)]
    public void A_forbidden_body_cannot_be_recorded_as_an_authority(ShariahAuthorityType type)
    {
        var error = Assert.Throws<DomainRuleViolationException>(() => Authority(type: type));

        Assert.Equal("ShariahAuthority.NotAReligiousAuthority", error.Rule);
        Assert.False(ShariahReviewAuthority.MayIssueRulings(type));
    }

    /// <summary>B: an intake with no authority cannot resolve anything.</summary>
    [Fact]
    public void An_intake_without_an_active_authority_is_refused()
    {
        var question = Question("review-7.json");

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahReviewIntake.Accept(
            question,
            Authority(status: ShariahAuthorityStatus.Proposed),
            ShariahReviewerSelection.NamedOption,
            "R7-A",
            Array.Empty<string>(),
            "the sealed 400",
            null,
            new string('a', 64),
            Recorded,
            string.Empty));

        Assert.Equal("ShariahAuthority.NotAuthorised", error.Rule);
        Assert.Contains("Proposed", error.Message, StringComparison.Ordinal);
    }

    /// <summary>D and E: a decision is bound to the methodology and the exact question wording.</summary>
    [Fact]
    public void A_decision_is_bound_to_its_methodology_and_question()
    {
        var real = Question("review-7.json");

        var elsewhere = ShariahInterpretationQuestion.Create(
            "REVIEW-7", "aaoifi.ss21.equity", new string('c', 64), "3/4/1", 1, "same words, other transcription",
            real.Options.ToList());

        var decision = ShariahReviewIntake.Accept(
            elsewhere, Authority(), ShariahReviewerSelection.NamedOption, "R7-A",
            Array.Empty<string>(), "scope", null, new string('a', 64), Recorded, string.Empty);

        // D: wrong methodology digest, refused when the profile is assembled.
        Assert.Equal(
            "ShariahInterpretation.DecisionFromAnotherMethodology",
            Assert.Throws<DomainRuleViolationException>(() => ShariahInterpretationProfile.Create(
                real.MethodologyDigest, SevenOnly, new[] { decision })).Rule);

        // E: the question digest differs, so the decision does not answer the sealed question.
        Assert.NotEqual(real.Digest(), decision.QuestionDigest);
    }

    /// <summary>F: a reviewer artifact altered after hashing fails integrity.</summary>
    /// <remarks>
    /// The platform stores the digest of the bytes it was given. Re-hashing altered bytes produces
    /// a different digest, and the decision that cites the original no longer matches. Proved on
    /// real bytes rather than asserted.
    /// </remarks>
    [Fact]
    public void A_reviewer_artifact_altered_after_hashing_fails_integrity()
    {
        const string original = "RULING: REVIEW-7 is answered R7-A. Signed, board resolution 2026-11.";
        var altered = original.Replace("R7-A", "R7-B", StringComparison.Ordinal);

        var sealedDigest = SharReview1hReviewerPackage.Sha256(original);
        var recomputed = SharReview1hReviewerPackage.Sha256(altered);

        Assert.NotEqual(sealedDigest, recomputed);

        var decision = ShariahReviewIntake.Accept(
            Question("review-7.json"), Authority(), ShariahReviewerSelection.NamedOption, "R7-A",
            Array.Empty<string>(), "scope", null, sealedDigest, Recorded, string.Empty);

        Assert.Equal(sealedDigest, decision.DecisionDocumentDigest);
        Assert.NotEqual(recomputed, decision.DecisionDocumentDigest);
    }

    /// <summary>G: two conflicting authorised answers fail closed.</summary>
    [Fact]
    public void Conflicting_authorised_decisions_fail_closed()
    {
        var question = Question("review-7.json");

        var profile = ShariahInterpretationProfile.Create(
            question.MethodologyDigest,
            SevenOnly,
            new[] { Accept(question, "R7-A"), Accept(question, "R7-B") });

        Assert.Equal(
            "ShariahInterpretation.ConflictingActiveDecisions",
            Assert.Throws<DomainRuleViolationException>(() => profile.ActiveDecision("REVIEW-7")).Rule);
    }

    /// <summary>H: an expired authority cannot answer.</summary>
    [Fact]
    public void An_expired_authority_cannot_answer()
    {
        var expired = Authority(validTo: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(expired.Authorises("REVIEW-7", Recorded));
        Assert.Contains("expired", expired.Refusal("REVIEW-7", Recorded)!, StringComparison.Ordinal);

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahReviewIntake.Accept(
            Question("review-7.json"), expired, ShariahReviewerSelection.NamedOption, "R7-A",
            Array.Empty<string>(), "scope", null, new string('a', 64), Recorded, string.Empty));

        Assert.Equal("ShariahAuthority.NotAuthorised", error.Rule);
    }

    /// <summary>I: a decision outside the authority's scope is refused.</summary>
    [Fact]
    public void A_decision_outside_the_authority_scope_is_refused()
    {
        var sevenOnly = Authority(scope: SevenOnly);

        Assert.True(sevenOnly.Authorises("REVIEW-7", Recorded));
        Assert.False(sevenOnly.Authorises("REVIEW-8", Recorded));

        var error = Assert.Throws<DomainRuleViolationException>(() => ShariahReviewIntake.Accept(
            Question("review-8.json"), sevenOnly, ShariahReviewerSelection.NamedOption, "R8-A",
            Array.Empty<string>(), "scope", null, new string('a', 64), Recorded, string.Empty));

        Assert.Equal("ShariahAuthority.NotAuthorised", error.Rule);
        Assert.Contains("not for REVIEW-8", error.Message, StringComparison.Ordinal);
    }

    /// <summary>J: an unanswered form leaves the question exactly as open as it was.</summary>
    [Fact]
    public void An_unresolved_response_fails_closed()
    {
        var question = Question("review-7.json");

        var decision = ShariahReviewIntake.Accept(
            question, Authority(), ShariahReviewerSelection.Unresolved, null,
            Array.Empty<string>(), "scope", null, string.Empty, Recorded, "declined to answer");

        Assert.Equal(ShariahDecisionStatus.Pending, decision.Status);
        Assert.False(decision.IsActive);
        Assert.Null(decision.ChosenOptionKey);

        var profile = ShariahInterpretationProfile.Create(question.MethodologyDigest, SevenOnly, new[] { decision });

        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
    }

    /// <summary>A reviewer recording a disagreement is not an answer either.</summary>
    [Fact]
    public void A_disputed_response_is_not_active()
    {
        var question = Question("review-7.json");

        var decision = ShariahReviewIntake.Accept(
            question, Authority(), ShariahReviewerSelection.Disputed, null,
            Array.Empty<string>(), "scope", null, string.Empty, Recorded, "authorities disagree");

        Assert.Equal(ShariahDecisionStatus.Disputed, decision.Status);
        Assert.False(decision.IsActive);
    }

    /// <summary>O: no effective policy while a required review is unanswered.</summary>
    [Fact]
    public void No_effective_policy_is_produced_while_a_required_review_is_pending()
    {
        var seven = Question("review-7.json");
        var eight = Load("review-8.json").Decision;

        var profile = ShariahInterpretationProfile.Create(
            seven.MethodologyDigest, BothReviews, new[] { Accept(seven, "R7-A"), eight });

        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
        Assert.Equal(EightOnly, profile.UnresolvedReviewIds());
    }

    /// <summary>
    /// A conditional answer must carry the reviewer's own conditions and name a reading.
    /// </summary>
    /// <remarks>
    /// §12. Software may translate a stated condition into a deterministic rule and must return
    /// the translation for confirmation; it may not supply the condition, and it may not pick the
    /// reading a condition qualifies.
    /// </remarks>
    [Fact]
    public void A_conditional_answer_cannot_be_completed_by_the_software()
    {
        var question = Question("review-7.json");

        Assert.Equal(
            "ShariahReview.CustomConditionalWithoutConditions",
            Assert.Throws<DomainRuleViolationException>(() => ShariahReviewIntake.Accept(
                question, Authority(), ShariahReviewerSelection.CustomConditional, "R7-C",
                Array.Empty<string>(), "scope", null, new string('a', 64), Recorded, string.Empty)).Rule);

        Assert.Equal(
            "ShariahReview.SelectionWithoutOption",
            Assert.Throws<DomainRuleViolationException>(() => ShariahReviewIntake.Accept(
                question, Authority(), ShariahReviewerSelection.CustomConditional, null,
                OneCondition, "scope", null, new string('a', 64),
                Recorded, string.Empty)).Rule);

        // With the reviewer's own conditions and reading, it is accepted and carries them exactly.
        var accepted = ShariahReviewIntake.Accept(
            question, Authority(), ShariahReviewerSelection.CustomConditional, "R7-C",
            new[] { "the entity is a corporation", ShariahReviewIntake.RequiresManualReview },
            "scope", null, new string('a', 64), Recorded, string.Empty);

        Assert.Equal(ShariahDecisionStatus.ResolvedWithConditions, accepted.Status);
        Assert.Equal(2, accepted.Conditions.Count);
        Assert.Contains(ShariahReviewIntake.RequiresManualReview, accepted.Conditions);
    }

    /// <summary>
    /// After every mechanism test above, the sealed reviews are still unanswered.
    /// </summary>
    /// <remarks>
    /// The hypothetical authorities exist only inside the tests that use them. Nothing they prove
    /// leaks into the repository, and this asserts it rather than trusting it.
    /// </remarks>
    [Fact]
    public void The_sealed_reviews_remain_pending_and_no_decision_artifact_exists()
    {
        foreach (var file in new[] { "review-7.json", "review-8.json" })
        {
            Assert.Equal(ShariahDecisionStatus.Pending, Load(file).Decision.Status);
        }

        var profile = ShariahInterpretationProfile.Create(
            Question("review-7.json").MethodologyDigest,
            BothReviews,
            new[] { Load("review-7.json").Decision, Load("review-8.json").Decision });

        Assert.False(profile.IsReady);
        Assert.Null(profile.EffectivePolicyDigest());
        Assert.Equal(BothReviews, profile.UnresolvedReviewIds());

        // No authority record and no returned artifact exist in the repository.
        var authorities = Universe.RepositoryPath("declarations", "shariah-review", "authority.json");
        var returned = Universe.RepositoryPath("declarations", "shariah-review", "decision-received.json");

        Assert.False(File.Exists(authorities), "no authority has been configured");
        Assert.False(File.Exists(returned), "no external decision artifact has been received");
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static string Everything() => string.Join(
        "\n",
        SharReview1hReviewerPackage.Build(SharReview1hReviewerPackage.Load()).Select(file => file.Content));

    private static ShariahInterpretationReviewDeclaration Load(string file) =>
        ShariahInterpretationReviewDeclaration.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-review", file)));

    private static ShariahInterpretationQuestion Question(string file) => Load(file).Question;

    private static ShariahReviewAuthority Authority(
        ShariahAuthorityType type = ShariahAuthorityType.ShariahBoard,
        ShariahAuthorityStatus status = ShariahAuthorityStatus.Active,
        string[]? scope = null,
        DateTime? validTo = null)
        => ShariahReviewAuthority.Create(
            "hypothetical-authority-for-a-mechanism-test",
            type,
            "a board, named only to prove the mechanism",
            "mandate-reference-for-a-mechanism-test",
            contactReference: null,
            scope ?? BothReviews,
            new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            validTo,
            new string('b', 64),
            status);

    private static ShariahInterpretationDecision Accept(ShariahInterpretationQuestion question, string option) =>
        ShariahReviewIntake.Accept(
            question, Authority(), ShariahReviewerSelection.NamedOption, option,
            Array.Empty<string>(), "the sealed 400", null, new string('a', 64), Recorded, string.Empty);
}
