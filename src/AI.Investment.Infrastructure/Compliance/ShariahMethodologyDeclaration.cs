using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Infrastructure.Compliance;

/// <summary>
/// One source document the declaration binds, as the declaration states it.
/// </summary>
/// <param name="Role">Why this document is bound: the primary standard, or a dependency.</param>
/// <param name="CitationReference">A citation a human can follow to the document.</param>
/// <param name="Publisher">Who issued it.</param>
/// <param name="Issued">When they issued it.</param>
/// <param name="StandardNumber">The standard number, as its issuer numbers it.</param>
/// <param name="Language">The language of this edition.</param>
/// <param name="Sha256">SHA-256 of the document's bytes, lower-case hex.</param>
/// <param name="Bytes">The document's length, as a second and independent check.</param>
/// <param name="OfficialLocator">Where the issuer publishes it.</param>
public sealed record DeclaredMethodologySource(
    string Role,
    string CitationReference,
    string Publisher,
    DateOnly Issued,
    string StandardNumber,
    string Language,
    string Sha256,
    long Bytes,
    string OfficialLocator);

/// <summary>
/// A source document as it was actually found in the durable store, by digest and length.
/// </summary>
/// <remarks>
/// The caller hashes the file and supplies this. The loader never touches the filesystem, so the
/// store can live anywhere - and in this installation it must, because the standard is
/// copyrighted and is deliberately not in the repository.
/// </remarks>
/// <param name="Sha256">SHA-256 of the bytes the caller actually read, lower-case hex.</param>
/// <param name="Bytes">How many bytes the caller actually read.</param>
public sealed record SealedSourceFile(string Sha256, long Bytes);

/// <summary>
/// The sealed AAOIFI methodology declaration: parsed from content, and refused unless the
/// documents it cites are the documents the durable store actually holds.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why the methodology is a file and not code.</strong> A Shariah threshold is a religious
/// ruling. SHAR-1A's architecture guard forbids any numeric constant in the compliance namespace
/// for exactly that reason, and sealing an authoritative source does not retire the guard - it
/// makes it satisfiable. The numbers now live in a declaration that cites the clause each came
/// from, and the domain still ships no methodology instance of its own.
/// </para>
/// <para>
/// <strong>What Seal actually verifies.</strong> Every document the declaration binds must be
/// present in the store with a matching digest <em>and</em> a matching length. A revision of the
/// standard published at the same URL produces different bytes, so it produces a different digest,
/// so it refuses here rather than silently restating every determination already made. A document
/// that is simply absent refuses too: a methodology whose source nobody can produce is a set of
/// numbers with a citation attached.
/// </para>
/// <para>
/// <strong>It parses content and reads no files</strong>, which is the shape <c>StrategyRegister</c>
/// and <c>SecurityIdentityDeclaration</c> established. The caller owns file access, this owns
/// verification, and every branch is reachable from a test with no repository layout.
/// </para>
/// </remarks>
public sealed class ShariahMethodologyDeclaration
{
    /// <summary>Where the declaration lives, relative to the repository root.</summary>
    public const string RelativePath = "declarations/shariah-methodology-aaoifi-ss21.json";

    /// <summary>The schema the declaration must state.</summary>
    public const string Schema = "shariah-methodology@1";

    /// <summary>
    /// The declaration's dependent-sources field.
    /// </summary>
    /// <remarks>
    /// A named constant rather than a literal, and deliberately not <c>nameof(Dependencies)</c>:
    /// the JSON field name and this class's <see cref="Dependencies"/> property are different
    /// things that happen to share a spelling. Tying one to the other would mean renaming a C#
    /// property silently changed which part of a sealed file is read.
    /// </remarks>
    private const string DependenciesField = "Dependencies";

    private readonly List<BusinessActivityRule> _activityRules;
    private readonly List<FinancialScreenRule> _financialRules;
    private readonly List<DeclaredMethodologySource> _dependencies;

    private ShariahMethodologyDeclaration(
        string key,
        CalculationVersion version,
        DateOnly effectiveFrom,
        DateOnly? effectiveTo,
        MissingEvidencePolicy missingEvidence,
        DisputePolicy disputes,
        string statement,
        PurificationPolicy purification,
        DeclaredMethodologySource primary,
        List<DeclaredMethodologySource> dependencies,
        List<BusinessActivityRule> activityRules,
        List<FinancialScreenRule> financialRules)
    {
        Key = key;
        Version = version;
        EffectiveFrom = effectiveFrom;
        EffectiveTo = effectiveTo;
        MissingEvidence = missingEvidence;
        Disputes = disputes;
        Statement = statement;
        Purification = purification;
        Primary = primary;
        _dependencies = dependencies;
        _activityRules = activityRules;
        _financialRules = financialRules;
    }

    public string Key { get; }

    public CalculationVersion Version { get; }

    public DateOnly EffectiveFrom { get; }

    public DateOnly? EffectiveTo { get; }

    public MissingEvidencePolicy MissingEvidence { get; }

    public DisputePolicy Disputes { get; }

    public string Statement { get; }

    public PurificationPolicy Purification { get; }

    /// <summary>The standard itself.</summary>
    public DeclaredMethodologySource Primary { get; }

    /// <summary>Other documents bound by digest - here, the official Arabic edition.</summary>
    public IReadOnlyList<DeclaredMethodologySource> Dependencies => _dependencies;

    /// <summary>Every document that must be present in the store for this to seal.</summary>
    public IReadOnlyList<DeclaredMethodologySource> RequiredSources =>
        [Primary, .. _dependencies];

    /// <summary>The rules as transcribed, before the source check that permits their use.</summary>
    public IReadOnlyList<BusinessActivityRule> ActivityRules => _activityRules;

    /// <summary>The screens as transcribed, before the source check that permits their use.</summary>
    public IReadOnlyList<FinancialScreenRule> FinancialRules => _financialRules;

    /// <summary>Reads the declaration. Refuses anything it cannot read exactly.</summary>
    public static ShariahMethodologyDeclaration Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var document = JsonDocument.Parse(json);

        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new DomainValidationException(
                nameof(json), "The methodology declaration is a single object.");
        }

        var schema = Text(root, "Schema");

        if (!string.Equals(schema, Schema, StringComparison.Ordinal))
        {
            throw new DomainValidationException(
                nameof(json),
                $"The declaration states schema '{schema}' and this reader understands only "
                + $"'{Schema}'. Reading a sealed file under a rule it was not written for would "
                + "change what the file is taken to have said.");
        }

        var sources = Child(root, "Sources");
        var primary = ReadSource(Child(sources, "Primary"));

        var dependencies = new List<DeclaredMethodologySource>();

        if (sources.TryGetProperty(DependenciesField, out var declared)
            && declared.ValueKind == JsonValueKind.Array)
        {
            foreach (var dependency in declared.EnumerateArray())
            {
                dependencies.Add(ReadSource(dependency));
            }
        }

        var bound = dependencies
            .Select(dependency => dependency.Sha256)
            .Append(primary.Sha256)
            .ToHashSet(StringComparer.Ordinal);

        var activity = ReadActivityRules(root, primary, bound);
        var financial = ReadFinancialRules(root, primary, bound);

        var versionElement = Child(root, "Version");

        return new ShariahMethodologyDeclaration(
            Text(root, "MethodologyKey"),
            CalculationVersion.Create(
                Integer32(versionElement, "Major"), Integer32(versionElement, "Minor")),
            Date(root, "EffectiveFrom"),
            OptionalDate(root, "EffectiveTo"),
            Choice<MissingEvidencePolicy>(root, "MissingEvidencePolicy"),
            Choice<DisputePolicy>(root, "DisputePolicy"),
            Text(root, "Statement"),
            ReadPurification(Child(root, "Purification")),
            primary,
            dependencies,
            activity,
            financial);
    }

    /// <summary>
    /// Verifies every bound document against the store, then constructs the methodology.
    /// </summary>
    /// <remarks>
    /// Digest and length are both checked. The digest is what makes the check meaningful; the
    /// length is a second, cheaper witness that catches a store entry indexed under a digest it
    /// does not actually have.
    /// </remarks>
    /// <param name="store">What the caller found, keyed by the digest it hashed.</param>
    /// <exception cref="DomainRuleViolationException">
    /// When a bound document is missing from the store, or is present with a different length.
    /// </exception>
    public ShariahMethodologyDefinition Seal(IEnumerable<SealedSourceFile> store)
    {
        ArgumentNullException.ThrowIfNull(store);

        var found = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var file in store)
        {
            found[Normalise(file.Sha256)] = file.Bytes;
        }

        var missing = new List<string>();
        var mismatched = new List<string>();

        foreach (var required in RequiredSources)
        {
            if (!found.TryGetValue(required.Sha256, out var bytes))
            {
                missing.Add($"{required.Role} ({required.Language}) {required.Sha256}");
                continue;
            }

            if (bytes != required.Bytes)
            {
                var declaredLength = required.Bytes.ToString(CultureInfo.InvariantCulture);
                var actualLength = bytes.ToString(CultureInfo.InvariantCulture);

                mismatched.Add(
                    $"{required.Role} declares {declaredLength} bytes and the store holds {actualLength}");
            }
        }

        if (missing.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ShariahMethodologyDeclaration.SourceNotInStore",
                "A methodology cannot be sealed while a document it cites is absent. A citation "
                + "nobody can produce is a set of thresholds with a footnote. Missing: "
                + string.Join("; ", missing) + ".");
        }

        if (mismatched.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ShariahMethodologyDeclaration.SourceLengthDiffers",
                "A document in the store is indexed under a digest whose declared length it does "
                + "not have, so the store cannot be trusted to hold what it says. Found: "
                + string.Join("; ", mismatched) + ".");
        }

        return ShariahMethodologyDefinition.Create(
            Key,
            Version,
            MethodologyProvenance.AuthoritativeSource,
            ToDomain(Primary),
            EffectiveFrom,
            _activityRules,
            _financialRules,
            MissingEvidence,
            Disputes,
            Purification,
            Statement,
            EffectiveTo,
            _dependencies.Select(ToDomain));
    }

    private static MethodologySource ToDomain(DeclaredMethodologySource declared) =>
        MethodologySource.Create(
            declared.CitationReference, declared.Sha256, declared.Publisher, declared.Issued);

    private static DeclaredMethodologySource ReadSource(JsonElement element) =>
        new(
            Text(element, "Role"),
            Text(element, "CitationReference"),
            Text(element, "Publisher"),
            Date(element, "IssuedDate"),
            Text(element, "StandardNumber"),
            Text(element, "Language"),
            Normalise(Text(element, "Sha256")),
            Integer(element, "Bytes"),
            Text(element, "OfficialLocator"));

    private static PurificationPolicy ReadPurification(JsonElement element) =>
        new(
            Flag(element, "Required"),
            Text(element, "BasisDescription"),
            Text(element, "SourceClause"));

    private static List<BusinessActivityRule> ReadActivityRules(
        JsonElement root, DeclaredMethodologySource primary, HashSet<string> bound)
    {
        var rules = new List<BusinessActivityRule>();

        foreach (var element in Array(root, "BusinessActivityRules"))
        {
            var key = Text(element, "RuleKey");

            rules.Add(BusinessActivityRule.Create(
                key,
                CalculationVersion.Create(1, 0),
                Text(element, "Statement"),
                Text(element, "ActivityCategory"),
                OptionalNumber(element, "ToleratedRevenueShare"),
                Choice<ThresholdComparison>(element, "Comparison"),
                Flag(element, "Required"),
                ReadClause(element, key, primary, bound),
                Choice<RuleInterpretationStatus>(element, "Interpretation"),
                Choice<ShariahReviewRequiredReason>(element, "ReviewReason")));
        }

        return rules;
    }

    private static List<FinancialScreenRule> ReadFinancialRules(
        JsonElement root, DeclaredMethodologySource primary, HashSet<string> bound)
    {
        var rules = new List<FinancialScreenRule>();

        foreach (var element in Array(root, "FinancialScreenRules"))
        {
            var key = Text(element, "RuleKey");

            rules.Add(FinancialScreenRule.Create(
                key,
                CalculationVersion.Create(1, 0),
                Text(element, "Statement"),
                ReadTerms(element, "Numerator"),
                ReadTerms(element, "Denominator"),
                Number(element, "Threshold"),
                Choice<ThresholdComparison>(element, "Comparison"),
                Integer32(element, "ResultScale"),
                Flag(element, "Required"),
                ReadClause(element, key, primary, bound),
                Choice<RuleInterpretationStatus>(element, "Interpretation"),
                Choice<ShariahReviewRequiredReason>(element, "ReviewReason")));
        }

        return rules;
    }

    private static List<ScreenTerm> ReadTerms(JsonElement element, string name)
    {
        var terms = new List<ScreenTerm>();

        foreach (var term in Array(element, name))
        {
            terms.Add(new ScreenTerm(
                Choice<ShariahFinancialConcept>(term, "Concept"),
                Choice<AggregationMethod>(term, "Aggregation"),
                Integer32(term, "TrailingPeriods"),
                Flag(term, "Subtract")));
        }

        return terms;
    }

    /// <summary>
    /// Builds a rule's clause reference, refusing a clause read from a document nothing binds.
    /// </summary>
    /// <remarks>
    /// The domain enforces this too, and deliberately so: this check names the offending rule and
    /// the field it came from, which is what a person editing the declaration needs, while the
    /// domain's check holds for every methodology however it was built.
    /// </remarks>
    private static ClauseReference ReadClause(
        JsonElement element, string ruleKey, DeclaredMethodologySource primary, HashSet<string> bound)
    {
        // A clause may name the edition it was read from; the primary standard is the default,
        // because that is the document the transcription work was done against.
        var digest = element.TryGetProperty("SourceContentDigest", out var stated)
            && stated.ValueKind == JsonValueKind.String
                ? Normalise(stated.GetString()!)
                : primary.Sha256;

        if (!bound.Contains(digest))
        {
            throw new DomainRuleViolationException(
                "ShariahMethodologyDeclaration.ClauseFromUnboundDocument",
                $"Rule '{ruleKey}' cites a clause read from document {digest}, which this "
                + "declaration does not bind as its primary source or as a dependency.");
        }

        return ClauseReference.Create(
            Text(element, "StandardNumber", primary.StandardNumber),
            Text(element, "Clause"),
            digest,
            Text(element, "Language"),
            Text(element, "Transcription"));
    }

    // ---- reading, with no defaults anybody has to guess at --------------------------------------

    private static JsonElement Child(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var child) || child.ValueKind != JsonValueKind.Object)
        {
            throw new DomainValidationException(
                name, $"The declaration must contain the object '{name}'.");
        }

        return child;
    }

    private static List<JsonElement> Array(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            throw new DomainValidationException(
                name, $"The declaration must contain the list '{name}'.");
        }

        return array.EnumerateArray().ToList();
    }

    private static string Text(JsonElement element, string name, string? fallback = null)
    {
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();

            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return fallback
            ?? throw new DomainValidationException(
                name, $"'{name}' must be a non-empty string in the methodology declaration.");
    }

    private static bool Flag(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new DomainValidationException(
                name,
                $"'{name}' must be stated as true or false. A religious rule does not get a "
                + "default for whether it is required.");
        }

        return value.GetBoolean();
    }

    private static long Integer(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var number))
        {
            throw new DomainValidationException(name, $"'{name}' must be a whole number.");
        }

        return number;
    }

    private static int Integer32(JsonElement element, string name)
    {
        var number = Integer(element, name);

        if (number is < int.MinValue or > int.MaxValue)
        {
            throw new DomainValidationException(name, $"'{name}' is out of range.");
        }

        return (int)number;
    }

    private static decimal Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var number))
        {
            throw new DomainValidationException(
                name,
                $"'{name}' must be a number. A threshold this reader could not parse is one the "
                + "screen would silently run without.");
        }

        return number;
    }

    private static decimal? OptionalNumber(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            throw new DomainValidationException(
                name,
                $"'{name}' must be stated, as a number or as null. Absent and null are different "
                + "claims: null says the methodology tolerates nothing, absent says nobody looked.");
        }

        return value.ValueKind == JsonValueKind.Null ? null : Number(element, name);
    }

    private static DateOnly Date(JsonElement element, string name) =>
        DateOnly.TryParseExact(
            Text(element, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new DomainValidationException(name, $"'{name}' must be a date as yyyy-MM-dd.");

    private static DateOnly? OptionalDate(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            throw new DomainValidationException(
                name, $"'{name}' must be stated, as a date or as null.");
        }

        return value.ValueKind == JsonValueKind.Null ? null : Date(element, name);
    }

    /// <summary>
    /// Reads an enum by name only.
    /// </summary>
    /// <remarks>
    /// Case-sensitive, and a numeric string is refused rather than cast. <c>Enum.Parse</c> will
    /// happily turn "3" into whichever member happens to be third, and in this subsystem that
    /// would let a renumbering change a ruling.
    /// </remarks>
    private static T Choice<T>(JsonElement element, string name)
        where T : struct, Enum
    {
        var text = Text(element, name);

        if (char.IsAsciiDigit(text[0]) || text[0] == '-')
        {
            throw new DomainValidationException(
                name,
                $"'{name}' must name a {typeof(T).Name} member rather than its number. A number "
                + "would keep parsing after somebody reordered the enum.");
        }

        if (!Enum.TryParse<T>(text, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new DomainValidationException(
                name, $"'{text}' is not a {typeof(T).Name}.");
        }

        return parsed;
    }

    private static string Normalise(string digest) =>
        (digest ?? string.Empty).Trim().ToLowerInvariant();
}
