using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Compliance;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-1B: the sealed AAOIFI methodology, and what breaking its seal costs.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These tests are about one question: can a threshold change without anybody noticing?</strong>
/// SHAR-1A refused to invent a methodology and shipped an architecture with no numbers in it.
/// SHAR-1B put the numbers in a declaration that cites AAOIFI Shari'ah Standard No. (21) clause by
/// clause and binds the standard by content digest. What follows pins the consequences: the
/// declaration reproduces the same methodology digest on any machine, an edited threshold changes
/// that digest, a source the store cannot produce refuses the whole seal, and the two clauses whose
/// English text is genuinely ambiguous do not execute at all.
/// </para>
/// <para>
/// <strong>The source documents are not in the repository.</strong> AAOIFI asserts copyright, so
/// the PDFs live in a durable store outside it and the repository carries only their digests and
/// concise clause transcriptions. That is why the loader verifies against digests a caller
/// supplies rather than reading files itself, and why most of these tests need no PDF at all.
/// </para>
/// </remarks>
public sealed class ShariahMethodologySealTests
{
    /// <summary>
    /// The methodology digest the committed declaration produces.
    /// </summary>
    /// <remarks>
    /// Pinned here so that any edit to a threshold, a comparison operator, a clause reference, an
    /// interpretation status or a policy fails this test. That is the whole point of sealing: the
    /// numbers can be changed, but not quietly.
    /// </remarks>
    private const string SealedMethodologyDigest =
        "c428cfc03a5eab201d931adab2b15a6a557e468ed03c3a78114b84a2fd59e556";

    private const string EnglishDigest =
        "fca624330c5929421d9d7b2576a6adb0413e492d77b66657f0254244cc782aac";

    private const string ArabicDigest =
        "60a525224589f81c2774547c2cb765eb23009d127d6dbed337a2f0befb750ba6";

    /// <summary>Where the copyrighted sources are kept, deliberately outside the repository.</summary>
    private const string DurableStore = @"C:\AIInvestmentEvidence\shariah\aaoifi";

    // ---- §26 source integrity -----------------------------------------------------------------

    /// <summary>The committed declaration reads, and seals against the sources it declares.</summary>
    /// <remarks>
    /// The store here is built from the declaration's own manifest, which is what makes this test
    /// runnable on a machine that does not hold the PDFs. It proves the declaration produces a
    /// canonical methodology deterministically; that the declared digests are true of real bytes
    /// is a separate claim, proved by <see cref="The_declared_digests_are_the_digests_of_the_real_documents"/>.
    /// </remarks>
    [Fact]
    public void The_committed_declaration_seals_into_a_canonical_methodology()
    {
        var methodology = Seal(Declaration());

        Assert.True(methodology.IsCanonical);
        Assert.Equal("aaoifi.ss21.equity", methodology.Key);
        Assert.Equal(MethodologyProvenance.AuthoritativeSource, methodology.Provenance);
        Assert.Equal(EnglishDigest, methodology.Source!.ContentDigest);

        // The Arabic edition is bound by digest even though its text could not be read. Sealing
        // the bytes is what makes the unverified-translation caveat checkable later.
        Assert.Equal(ArabicDigest, Assert.Single(methodology.Dependencies).ContentDigest);

        Assert.Equal(SealedMethodologyDigest, methodology.Digest());
    }

    /// <summary>A source the store cannot produce refuses the whole methodology.</summary>
    [Fact]
    public void A_source_missing_from_the_store_refuses_the_seal()
    {
        var declaration = Declaration();

        var error = Assert.Throws<DomainRuleViolationException>(() => declaration.Seal([]));

        Assert.Equal("ShariahMethodologyDeclaration.SourceNotInStore", error.Rule);
        Assert.Contains(EnglishDigest, error.Message, StringComparison.Ordinal);
    }

    /// <summary>The dependency is not optional: a bound document is a bound document.</summary>
    [Fact]
    public void A_missing_dependency_refuses_the_seal_just_as_the_primary_does()
    {
        var declaration = Declaration();

        var primaryOnly = declaration.RequiredSources
            .Where(source => string.Equals(source.Sha256, EnglishDigest, StringComparison.Ordinal))
            .Select(source => new SealedSourceFile(source.Sha256, source.Bytes))
            .ToList();

        var error = Assert.Throws<DomainRuleViolationException>(() => declaration.Seal(primaryOnly));

        Assert.Equal("ShariahMethodologyDeclaration.SourceNotInStore", error.Rule);
        Assert.Contains(ArabicDigest, error.Message, StringComparison.Ordinal);
    }

    /// <summary>A store entry filed under a digest whose length it lacks is not trusted.</summary>
    /// <remarks>
    /// The digest is the real check. The length is a second, independent witness, and it catches
    /// the case the digest cannot: a store that has mis-indexed an entry and would otherwise hand
    /// back the wrong document under the right name.
    /// </remarks>
    [Fact]
    public void A_source_of_the_wrong_length_refuses_the_seal()
    {
        var declaration = Declaration();

        var wrong = declaration.RequiredSources
            .Select(source => new SealedSourceFile(
                source.Sha256,
                string.Equals(source.Sha256, EnglishDigest, StringComparison.Ordinal)
                    ? source.Bytes + 1
                    : source.Bytes))
            .ToList();

        var error = Assert.Throws<DomainRuleViolationException>(() => declaration.Seal(wrong));

        Assert.Equal("ShariahMethodologyDeclaration.SourceLengthDiffers", error.Rule);
    }

    /// <summary>An edited threshold changes the methodology's identity.</summary>
    /// <remarks>
    /// The single most important property in this file. AAOIFI's 30% at clause 3/4/2 becoming 40%
    /// is a different ruling, and a system in which that produced the same digest would report
    /// determinations under a methodology nobody sealed.
    /// </remarks>
    [Fact]
    public void An_edited_threshold_changes_the_methodology_digest()
    {
        var tampered = RawDeclaration().Replace(
            "\"Threshold\": 0.30,\n      \"Comparison\": \"AtOrBelow\",\n      \"ComparisonBasis\"",
            "\"Threshold\": 0.40,\n      \"Comparison\": \"AtOrBelow\",\n      \"ComparisonBasis\"",
            StringComparison.Ordinal);

        Assert.NotEqual(RawDeclaration(), tampered);

        Assert.NotEqual(SealedMethodologyDigest, Seal(ShariahMethodologyDeclaration.Parse(tampered)).Digest());
    }

    /// <summary>A comparison operator quietly relaxed changes the identity too.</summary>
    /// <remarks>
    /// Worth its own test because it is the edit least likely to be noticed by eye and most likely
    /// to change a verdict: it decides the case of a company sitting exactly on the line.
    /// </remarks>
    [Fact]
    public void A_relaxed_comparison_changes_the_methodology_digest()
    {
        var tampered = RawDeclaration().Replace(
            "\"Threshold\": 0.05,\n      \"Comparison\": \"AtOrBelow\"",
            "\"Threshold\": 0.05,\n      \"Comparison\": \"StrictlyBelow\"",
            StringComparison.Ordinal);

        Assert.NotEqual(RawDeclaration(), tampered);

        Assert.NotEqual(SealedMethodologyDigest, Seal(ShariahMethodologyDeclaration.Parse(tampered)).Digest());
    }

    /// <summary>
    /// The declared digests are the digests of the real documents.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one test that needs the copyrighted PDFs, and it is the one that connects the
    /// declaration to reality: every other test here proves the declaration is internally
    /// consistent, and consistency with a wrong document is worth nothing.
    /// </para>
    /// <para>
    /// On a machine without the store it asserts the opposite and equally real property - that a
    /// methodology whose sources cannot be produced does not seal - rather than passing silently.
    /// Which branch ran is stated in the assertion message.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_declared_digests_are_the_digests_of_the_real_documents()
    {
        var declaration = Declaration();

        var present = declaration.RequiredSources
            .Select(source => new
            {
                source.Role,
                source.Sha256,
                source.Bytes,
                Path = Path.Combine(DurableStore, source.Sha256 + ".pdf"),
            })
            .Where(source => File.Exists(source.Path))
            .ToList();

        if (present.Count != declaration.RequiredSources.Count)
        {
            var error = Assert.Throws<DomainRuleViolationException>(() => declaration.Seal([]));

            Assert.Equal("ShariahMethodologyDeclaration.SourceNotInStore", error.Rule);

            return;
        }

        var store = new List<SealedSourceFile>();

        foreach (var source in present)
        {
            var bytes = File.ReadAllBytes(source.Path);
            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            Assert.Equal(source.Sha256, digest);
            Assert.Equal(source.Bytes, bytes.LongLength);

            store.Add(new SealedSourceFile(digest, bytes.LongLength));
        }

        Assert.Equal(SealedMethodologyDigest, declaration.Seal(store).Digest());
    }

    // ---- §33 order invariance -----------------------------------------------------------------

    /// <summary>The order the store is enumerated in cannot change the methodology.</summary>
    [Fact]
    public void The_methodology_digest_does_not_depend_on_the_order_of_the_store()
    {
        var declaration = Declaration();

        var forwards = declaration.RequiredSources
            .Select(source => new SealedSourceFile(source.Sha256, source.Bytes))
            .ToList();

        var backwards = Enumerable.Reverse(forwards).ToList();

        Assert.Equal(declaration.Seal(forwards).Digest(), declaration.Seal(backwards).Digest());
    }

    /// <summary>The digest binds no retrieval instant, path, machine or run.</summary>
    /// <remarks>
    /// The declaration records when each PDF was fetched and where it is kept, because an auditor
    /// needs both. Neither may reach the digest: a methodology that changed identity because
    /// somebody re-downloaded the same bytes would make every sealed determination unreproducible.
    /// </remarks>
    [Fact]
    public void The_methodology_digest_binds_nothing_incidental()
    {
        var canonical = string.Join("\n", Seal(Declaration()).Canonical());

        foreach (var incidental in new[]
        {
            "2026-09-19", "RetrievedAtUtc", "AIInvestmentEvidence", "Last-Modified", "wp-content",
        })
        {
            Assert.DoesNotContain(incidental, canonical, StringComparison.OrdinalIgnoreCase);
        }

        // What is bound, stated positively so this test says which side of the line things fall.
        // The citation text is part of the methodology's identity - it names the document and the
        // edition - and it mentions aaoifi.com, which is why the publisher's domain is not on the
        // list above. The URL the PDF was downloaded from is not bound, and "wp-content" above is
        // what proves it.
        Assert.Contains("source-digest=" + EnglishDigest, canonical, StringComparison.Ordinal);
        Assert.Contains("source-issued=2004-05-20", canonical, StringComparison.Ordinal);
        Assert.Contains("dependency|source-digest=" + ArabicDigest, canonical, StringComparison.Ordinal);
    }

    // ---- §24 clause traceability --------------------------------------------------------------

    /// <summary>Every rule cites a clause of a document the methodology binds.</summary>
    [Fact]
    public void Every_sealed_rule_cites_a_clause_of_a_bound_document()
    {
        var methodology = Seal(Declaration());

        var bound = methodology.Dependencies
            .Select(dependency => dependency.ContentDigest)
            .Append(methodology.Source!.ContentDigest)
            .ToHashSet(StringComparer.Ordinal);

        var clauses = methodology.ActivityRules.Select(rule => rule.Source)
            .Concat(methodology.FinancialRules.Select(rule => rule.Source))
            .ToList();

        Assert.NotEmpty(clauses);

        Assert.All(clauses, clause =>
        {
            Assert.NotNull(clause);
            Assert.Equal("21", clause!.StandardNumber);
            Assert.Contains(clause.SourceContentDigest, bound);
            Assert.NotEmpty(clause.Transcription);
        });

        // The clauses actually transcribed, named rather than counted, so adding a rule without
        // deciding which clause it came from fails here.
        Assert.Equal<string>(
            ["3/19", "3/2", "3/4/1", "3/4/2", "3/4/3", "3/4/4"],
            clauses.Select(clause => clause!.Clause).OrderBy(clause => clause, StringComparer.Ordinal).ToList());
    }

    /// <summary>A rule citing a clause of a document nothing binds is refused at parse.</summary>
    [Fact]
    public void A_clause_from_an_unbound_document_is_refused()
    {
        var tampered = RawDeclaration().Replace(
            "\"Clause\": \"3/4/2\",",
            "\"Clause\": \"3/4/2\",\n      \"SourceContentDigest\": \"" + new string('b', 64) + "\",",
            StringComparison.Ordinal);

        var error = Assert.Throws<DomainRuleViolationException>(
            () => ShariahMethodologyDeclaration.Parse(tampered));

        Assert.Equal("ShariahMethodologyDeclaration.ClauseFromUnboundDocument", error.Rule);
    }

    // ---- §25 and §27 what actually executes, and what refuses ---------------------------------

    /// <summary>
    /// The two clauses whose English text is ambiguous are recorded and do not execute.
    /// </summary>
    /// <remarks>
    /// Clause 3/4/3 states its denominator as "the market capitalization of total equity", which
    /// names two different quantities and settles neither; clause 3/19 branches on a condition no
    /// financial statement answers. Transcribing either into arithmetic would have meant choosing
    /// a reading, and choosing a reading of a religious text is the thing this subsystem exists to
    /// not do.
    /// </remarks>
    [Fact]
    public void The_ambiguous_clauses_are_recorded_and_refuse_to_execute()
    {
        var methodology = Seal(Declaration());

        var review = methodology.FinancialRules
            .Where(rule => !rule.IsExecutable)
            .ToList();

        Assert.Equal<string>(
            ["3/19", "3/4/3"],
            review.Select(rule => rule.Source!.Clause).OrderBy(clause => clause, StringComparer.Ordinal).ToList());

        Assert.All(review, rule =>
        {
            Assert.Equal(RuleInterpretationStatus.NeedsInterpretiveReview, rule.Interpretation);
            Assert.Equal(ShariahReviewRequiredReason.MethodologyTextAmbiguous, rule.ReviewReason);
        });

        // And the four that do execute are the four the declaration says execute.
        var executable = methodology.FinancialRules.Where(rule => rule.IsExecutable)
            .Select(rule => rule.Source!.Clause)
            .Concat(methodology.ActivityRules.Where(rule => rule.IsExecutable).Select(rule => rule.Source!.Clause))
            .OrderBy(clause => clause, StringComparer.Ordinal)
            .ToList();

        Assert.Equal<string>(["3/2", "3/4/1", "3/4/2", "3/4/4"], executable);
    }

    /// <summary>
    /// A rule that needs review refuses even when the arithmetic would have passed.
    /// </summary>
    /// <remarks>
    /// The fail-closed case that matters. Perfectly good inputs are supplied for clause 3/4/3, and
    /// the ratio they produce would clear the recorded threshold comfortably. The engine still
    /// returns <see cref="ShariahEligibility.DisputedNeedsReview"/>, because the question the rule
    /// asks has not been settled and a number computed under an unsettled reading is a permission
    /// nobody granted.
    /// </remarks>
    [Fact]
    public void An_unsettled_rule_refuses_even_when_the_arithmetic_would_pass()
    {
        var rule = Seal(Declaration()).FinancialRules
            .Single(candidate => string.Equals(candidate.Source!.Clause, "3/4/3", StringComparison.Ordinal));

        var cutoff = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var period = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var published = new DateTime(2025, 12, 31, 12, 0, 0, DateTimeKind.Utc);

        var result = ShariahScreenEngine.Evaluate(
            rule,
            "0000000001",
            cutoff,
            [
                new ShariahFinancialInput(
                    ShariahFinancialConcept.InterestBearingSecurities, period, published, 1m, "USD", "a"),
                new ShariahFinancialInput(
                    ShariahFinancialConcept.MarketCapitalisation, period, published, 1000m, "USD", "b"),
            ]);

        Assert.Equal(ShariahEligibility.DisputedNeedsReview, result.Outcome);

        // Nothing was computed: a ratio reported beside a refusal is a ratio somebody will quote.
        Assert.Null(result.Value);
    }

    /// <summary>An executable rule still refuses when the evidence it needs is absent.</summary>
    /// <remarks>
    /// Clause 3/4/2 is mechanically transcribed and could run today, and cannot, because market
    /// capitalisation is unreconstructable in this installation: no share-count evidence exists.
    /// The refusal is the honest answer and the coverage gap is recorded in the declaration.
    /// </remarks>
    [Fact]
    public void An_executable_rule_refuses_when_its_evidence_is_missing()
    {
        var rule = Seal(Declaration()).FinancialRules
            .Single(candidate => string.Equals(candidate.Source!.Clause, "3/4/2", StringComparison.Ordinal));

        Assert.True(rule.IsExecutable);

        var cutoff = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var period = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);

        var result = ShariahScreenEngine.Evaluate(
            rule,
            "0000000001",
            cutoff,
            [
                new ShariahFinancialInput(
                    ShariahFinancialConcept.TotalDebt, period, period.AddHours(12), 100m, "USD", "a"),
            ]);

        Assert.NotEqual(ShariahEligibility.Eligible, result.Outcome);
        Assert.Null(result.Value);
    }

    /// <summary>Purification is required, and no amount is computed.</summary>
    /// <remarks>
    /// Clause 3/4/6 makes elimination obligatory and clause 3/4/6/4 gives the basis, which needs
    /// the corporation's total prohibited income and its share count. This installation holds
    /// neither, so the obligation is carried and the arithmetic is not attempted. An amount
    /// computed from inputs nobody has is a number a user would act on.
    /// </remarks>
    [Fact]
    public void Purification_is_obligatory_and_no_amount_is_computed()
    {
        var purification = Seal(Declaration()).Purification;

        Assert.True(purification.Required);
        Assert.Equal("3/4/6", purification.SourceClause);
        Assert.Contains("NO AMOUNT IS COMPUTED", purification.BasisDescription, StringComparison.Ordinal);

        // Nothing in the compliance layer can produce one: there is no purification calculator.
        Assert.DoesNotContain(
            typeof(ShariahMethodologyDefinition).Assembly.GetTypes(),
            type => type.Name.Contains("Purification", StringComparison.Ordinal)
                && type != typeof(PurificationPolicy));
    }

    // ---- the declaration says what it does not know --------------------------------------------

    /// <summary>
    /// The unverified Arabic translation is stated as unverified, in the file and in the statement.
    /// </summary>
    /// <remarks>
    /// The Arabic PDF has no extractable text layer, so the two official editions could not be
    /// compared. That is a limitation of this transcription and not a property of the standard,
    /// and a reader who never opens the JSON still has to meet it.
    /// </remarks>
    [Fact]
    public void The_unverified_translation_is_declared_rather_than_glossed_over()
    {
        Assert.Contains("UNVERIFIED", Seal(Declaration()).Statement, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(RawDeclaration());

        var arabic = document.RootElement
            .GetProperty("Sources").GetProperty("Dependencies")[0];

        Assert.False(arabic.GetProperty("MachineReadable").GetBoolean());
        Assert.Equal("UNVERIFIED", arabic.GetProperty("ComparisonStatus").GetString());

        Assert.Contains(
            document.RootElement.GetProperty("InterpretiveReviewItems").EnumerateArray(),
            item => string.Equals(
                item.GetProperty("Reason").GetString(), "TranslationDiscrepancy", StringComparison.Ordinal));
    }

    /// <summary>
    /// Nothing in the declaration is assessable today, and it says so rule by rule.
    /// </summary>
    /// <remarks>
    /// Sealing the methodology did not make the platform able to apply it. Every rule is blocked
    /// on evidence this installation does not hold, and the manifest records which concept blocks
    /// which rule so the gap is a work item rather than a surprise.
    /// </remarks>
    [Fact]
    public void The_data_manifest_states_that_no_rule_is_assessable_yet()
    {
        using var document = JsonDocument.Parse(RawDeclaration());

        var manifest = document.RootElement.GetProperty("DataRequirementManifest").EnumerateArray().ToList();

        Assert.Equal(6, manifest.Count);

        Assert.All(manifest, entry =>
        {
            Assert.False(entry.GetProperty("CurrentAssessmentPossible").GetBoolean());
            Assert.False(entry.GetProperty("HistoricalAssessmentPossible").GetBoolean());
        });

        // Every rule the methodology carries appears in the manifest, so a rule cannot be added
        // without somebody saying what evidence it would need.
        var declared = Seal(Declaration()).ActivityRules.Select(rule => rule.RuleKey)
            .Concat(Seal(Declaration()).FinancialRules.Select(rule => rule.RuleKey))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        Assert.Equal<string>(
            declared,
            manifest.Select(entry => entry.GetProperty("RuleKey").GetString()!)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToList());
    }

    // ---- what the reader refuses ----------------------------------------------------------------

    /// <summary>A declaration written for a different schema is not read under this one.</summary>
    [Fact]
    public void A_declaration_of_another_schema_is_refused()
    {
        var other = RawDeclaration().Replace(
            "\"Schema\": \"shariah-methodology@1\"",
            "\"Schema\": \"shariah-methodology@2\"",
            StringComparison.Ordinal);

        Assert.Throws<DomainValidationException>(() => ShariahMethodologyDeclaration.Parse(other));
    }

    /// <summary>An enum stated as a number is refused rather than cast.</summary>
    /// <remarks>
    /// <c>Enum.Parse</c> turns "3" into whichever member is third. In a file that decides religious
    /// outcomes, that would let reordering an enum change a ruling with no diff in the declaration.
    /// </remarks>
    [Fact]
    public void An_enum_written_as_a_number_is_refused()
    {
        var numeric = RawDeclaration().Replace(
            "\"Comparison\": \"AtOrBelow\"",
            "\"Comparison\": \"2\"",
            StringComparison.Ordinal);

        Assert.Throws<DomainValidationException>(() => ShariahMethodologyDeclaration.Parse(numeric));
    }

    /// <summary>
    /// A tolerated revenue share that is simply absent is refused, and null is not.
    /// </summary>
    /// <remarks>
    /// Null and absent are different claims. Null says the methodology tolerates no exposure at
    /// all, which is what AAOIFI's clause 3/2 says; absent says nobody recorded an answer. Letting
    /// absent mean null would turn every omission into a stated ruling.
    /// </remarks>
    [Fact]
    public void An_omitted_tolerance_is_refused_while_an_explicit_null_is_read()
    {
        Assert.All(
            Seal(Declaration()).ActivityRules,
            rule => Assert.Null(rule.ToleratedRevenueShare));

        var omitted = RawDeclaration().Replace(
            "      \"ToleratedRevenueShare\": null,\n",
            string.Empty,
            StringComparison.Ordinal);

        Assert.NotEqual(RawDeclaration(), omitted);

        Assert.Throws<DomainValidationException>(() => ShariahMethodologyDeclaration.Parse(omitted));
    }

    /// <summary>A rule that needs review and gives no reason is refused by the domain.</summary>
    [Fact]
    public void A_review_flag_with_no_reason_is_refused()
    {
        var unreasoned = RawDeclaration().Replace(
            "\"ReviewReason\": \"MethodologyTextAmbiguous\"",
            "\"ReviewReason\": \"None\"",
            StringComparison.Ordinal);

        var error = Assert.Throws<DomainRuleViolationException>(
            () => ShariahMethodologyDeclaration.Parse(unreasoned));

        Assert.Equal("ShariahRule.ReviewWithoutReason", error.Rule);
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static ShariahMethodologyDefinition Seal(ShariahMethodologyDeclaration declaration) =>
        declaration.Seal(declaration.RequiredSources
            .Select(source => new SealedSourceFile(source.Sha256, source.Bytes)));

    private static ShariahMethodologyDeclaration Declaration() =>
        ShariahMethodologyDeclaration.Parse(RawDeclaration());

    private static string RawDeclaration() => File.ReadAllText(
        Path.Combine(
            RepositoryRoot(),
            ShariahMethodologyDeclaration.RelativePath.Replace('/', Path.DirectorySeparatorChar)))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepositoryRoot() => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}
