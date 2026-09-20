using System.Globalization;
using System.Reflection;
using AI.Investment.Infrastructure.Normalization;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-DATA-1A″'s structural rules: the constitutional reading path reaches nothing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Normalization must be replayable from durable bytes with the network shut.</strong> §21
/// of the stage requires the whole normalization to run twice with zero dispatches and produce
/// identical semantic digests, and a path that could reach a provider would make that a property
/// of how the run happened to go rather than of what the code can do. The same applies to the
/// database: this stage writes no production row, and §28 forbids one even if the evidence
/// stabilises.
/// </para>
/// <para>
/// These are asserted over IL rather than over signatures, so a dependency inside a method body
/// cannot slip past a reflection scan of parameters and return types.
/// </para>
/// </remarks>
public sealed class SharData1aDoublePrimeConstitutionalRuleTests
{
    private const string NormalizationNamespace = "AI.Investment.Infrastructure.Normalization";

    /// <summary>
    /// The types that read a filed document and say what it is or what it states.
    /// </summary>
    /// <remarks>
    /// Named by shape rather than listed one by one, so a type added to this path tomorrow is
    /// covered by these rules without anybody remembering to add it. The rest of the normalization
    /// namespace is deliberately outside the scope: a provider normalizer legitimately consumes an
    /// ingestion response, and forbidding that would forbid the layer its job.
    /// </remarks>
    private const string ReadingTypes = "^(Constitutional|CorporatePurpose|BusinessDisclosureSection)";

    private static readonly Assembly InfrastructureAssembly =
        typeof(ConstitutionalDocumentClassifier).Assembly;

    /// <summary>
    /// Q: nothing on the normalization path can contact anything.
    /// </summary>
    /// <remarks>
    /// The failure this closes is a normalization that quietly re-fetches a document it could not
    /// read locally. The replay would still pass, the digests would still match, and the claim
    /// that evidence is derived from sealed durable bytes would be false.
    /// </remarks>
    [Fact]
    public void Q_the_constitutional_normalization_path_reaches_no_network()
    {
        var result = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ResideInNamespaceStartingWith(NormalizationNamespace)
            .And()
            .HaveNameMatching(ReadingTypes)
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Net.Http",
                "System.Net.Sockets",
                "System.Net.WebClient",
                "AI.Investment.Infrastructure.Ingestion.Providers",
                "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A normalization type that can reach a provider makes 'replayed with zero dispatches' a "
            + "fact about one run rather than a property of the code. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// R: nothing on the normalization path can write to a database.
    /// </summary>
    /// <remarks>
    /// §28 defers production ingestion deliberately, because REVIEW-7 and the generic-purpose
    /// question may change which normalized outputs deserve persistence at all. A classifier that
    /// could reach a <c>DbContext</c> would make that deferral a matter of nobody having called it.
    /// </remarks>
    [Fact]
    public void R_the_constitutional_normalization_path_reaches_no_database()
    {
        var result = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ResideInNamespaceStartingWith(NormalizationNamespace)
            .And()
            .HaveNameMatching(ReadingTypes)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Persistence")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "Constitutional evidence is staged, never landed, in this stage. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// S: no document kind, purpose label or temporal state can be produced by asking a model.
    /// </summary>
    /// <remarks>
    /// <strong>The classification is the evidence.</strong> A model-produced document kind would be
    /// an opinion about what a charter is, carried forward as a fact and eventually read as an
    /// input to a religious screen. The prohibition is structural rather than a policy anyone has
    /// to remember.
    /// </remarks>
    [Fact]
    public void S_no_model_can_classify_a_constitutional_document_or_label_a_purpose()
    {
        var result = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ResideInNamespaceStartingWith(NormalizationNamespace)
            .And()
            .HaveNameMatching(ReadingTypes)
            .ShouldNot()
            .HaveDependencyOnAny(
                "AI.Investment.Domain.Ai",
                "AI.Investment.Application.Ai",
                "Microsoft.Extensions.AI",
                "Microsoft.SemanticKernel",
                "OpenAI",
                "Azure.AI",
                "Anthropic")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A model-produced document kind is an opinion carried forward as a fact. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));

        var banned = new[] { "Agent", "Llm", "OpenAi", "Anthropic", "Completion", "Prompt", "ChatModel" };

        var named = InfrastructureAssembly
            .GetTypes()
            .Where(type => type.Namespace?.StartsWith(NormalizationNamespace, StringComparison.Ordinal) == true)
            .Where(type => System.Text.RegularExpressions.Regex.IsMatch(type.Name, ReadingTypes))
            .Where(type => banned.Any(word => type.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Select(type => type.Name)
            .ToList();

        Assert.True(named.Count == 0, "Found: " + string.Join(", ", named));
    }

    /// <summary>
    /// The taxonomy names instruments and drafting, never permissions.
    /// </summary>
    /// <remarks>
    /// An enum member called <c>PermissibleCharter</c> would launder a religious judgement nobody
    /// made into a stored value, and every consumer downstream would read it as one. The guard is
    /// over the member names themselves, because that is where such a value would appear first.
    /// </remarks>
    [Fact]
    public void The_constitutional_taxonomy_names_no_religious_conclusion()
    {
        var banned = new[]
        {
            "halal", "haram", "compliant", "permissible", "prohibited", "eligible", "shariah",
            "approved", "forbidden",
        };

        var names = new[]
            {
                typeof(ConstitutionalDocumentKind),
                typeof(CorporatePurposeSpecificity),
                typeof(ConstitutionalTemporalRelationship),
                typeof(ConstitutionalStateAtCutoff),
                typeof(ConstitutionalClassificationRefusal),
            }
            .SelectMany(type => Enum.GetNames(type).Select(name => $"{type.Name}.{name}"))
            .ToList();

        var offenders = names
            .Where(name => banned.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // Every taxonomy has an explicit zero that is obviously wrong, so a defaulted value can
        // never be mistaken for a measured one.
        Assert.Equal(0, (int)ConstitutionalDocumentKind.Unknown);
        Assert.Equal(0, (int)CorporatePurposeSpecificity.Unknown);
        Assert.Equal(0, (int)ConstitutionalTemporalRelationship.Unknown);
        Assert.Equal(0, (int)ConstitutionalStateAtCutoff.Unknown);
    }

    /// <summary>
    /// Bylaws are on the wrong side of the incorporation boundary, and nothing can move them.
    /// </summary>
    /// <remarks>
    /// §8's permanent invariant, asserted over the whole enum rather than over the two members
    /// that happen to be bylaws today: any future member whose name contains "Bylaw" is excluded
    /// from the incorporation set by this test, so adding one cannot quietly admit it.
    /// </remarks>
    [Fact]
    public void A_bylaw_kind_can_never_be_an_incorporation_instrument()
    {
        foreach (var kind in Enum.GetValues<ConstitutionalDocumentKind>())
        {
            if (kind.ToString().Contains("Bylaw", StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(kind));
                Assert.True(ConstitutionalDocumentKinds.IsBylawInstrument(kind));
            }
        }

        Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(ConstitutionalDocumentKind.Unknown));
        Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(
            ConstitutionalDocumentKind.SarbanesOxleyCertification));
        Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(
            ConstitutionalDocumentKind.OfficerOrSecretaryCertificate));
    }

    /// <summary>
    /// No EX-31 or EX-32 exhibit type, in any numbering a filer could use, is Article 3.
    /// </summary>
    /// <remarks>
    /// Exhaustive over the shape rather than over a list of examples: every EX-3 followed by a
    /// digit is generated and refused, so the rule cannot be weakened to a prefix match without
    /// this failing.
    /// </remarks>
    [Fact]
    public void No_ex3_prefixed_certification_type_can_ever_be_an_article_three_exhibit()
    {
        for (var digit = 0; digit <= 9; digit++)
        {
            var root = "EX-3" + digit.ToString(CultureInfo.InvariantCulture);

            Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(root));
            Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(root + ".1"));
            Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(root + ".(A)"));
            Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(root.ToLowerInvariant()));
        }

        Assert.True(ConstitutionalExhibitType.IsArticleThreeExhibit("EX-3"));
        Assert.True(ConstitutionalExhibitType.IsArticleThreeExhibit("EX-3.1"));

        Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(null));
        Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(" "));
        Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit("EX-4.1"));
        Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit("EX-21"));
    }

    /// <summary>
    /// The classifier takes content and nothing else.
    /// </summary>
    /// <remarks>
    /// The strongest available form of "metadata cannot outvote the document": there is no
    /// parameter a description, an exhibit number or a filename could arrive through, so no future
    /// edit can start weighing one without changing the signature this test names.
    /// </remarks>
    [Fact]
    public void The_classifier_accepts_content_and_no_metadata()
    {
        var classify = typeof(ConstitutionalDocumentClassifier)
            .GetMethod(nameof(ConstitutionalDocumentClassifier.Classify), BindingFlags.Public | BindingFlags.Static)!;

        var parameters = classify.GetParameters();

        Assert.Single(parameters);
        Assert.Equal(typeof(string), parameters[0].ParameterType);
        Assert.Equal("documentText", parameters[0].Name);

        // And purpose extraction takes content plus the content-derived kind, never a description.
        var extract = typeof(CorporatePurposeExtractor)
            .GetMethod(nameof(CorporatePurposeExtractor.Extract), BindingFlags.Public | BindingFlags.Static)!;

        Assert.Equal(2, extract.GetParameters().Length);
        Assert.Equal(typeof(string), extract.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(ConstitutionalDocumentKind), extract.GetParameters()[1].ParameterType);
    }
}
