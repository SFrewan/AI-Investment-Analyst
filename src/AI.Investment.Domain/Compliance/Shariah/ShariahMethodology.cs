using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Where a methodology's rules come from, and therefore what it may be used for.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the most important distinction in the whole subsystem.</strong> A religious
/// eligibility rule is not a modelling choice the platform is entitled to make. It comes from a
/// scholar, a board or a published standard, and a threshold that arrived any other way - from a
/// developer's memory, from a model, from an undocumented comment, from another screener whose
/// method nobody has read - is an invented ruling wearing the authority of a computation.
/// </para>
/// <para>
/// So provenance is a field, it is bound into the digest, and only one value permits a canonical
/// determination. Everything else can be executed for testing and can never be reported as a
/// religious finding.
/// </para>
/// </remarks>
public enum MethodologyProvenance
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Bound to a tracked authoritative source document by reference and content digest. The only
    /// provenance under which a determination may be reported as a religious eligibility result.
    /// </summary>
    AuthoritativeSource = 1,

    /// <summary>
    /// A test fixture. Its thresholds are arbitrary and exist only to exercise the arithmetic,
    /// the boundaries and the refusals. It can never become canonical, and anything computed
    /// under it is a mechanism check rather than a ruling.
    /// </summary>
    SyntheticTestFixture = 2,
}

/// <summary>
/// The authoritative document a methodology's rules were taken from.
/// </summary>
/// <remarks>
/// Reference and content digest together, because a reference alone names a document that may
/// have changed and a digest alone names bytes nobody can find. A methodology whose source
/// document is revised produces a different digest and therefore a different methodology, which
/// is the point: a ruling that changed without its identity changing would silently restate every
/// determination already made under it.
/// </remarks>
public sealed record MethodologySource
{
    public const int MaxReferenceLength = 400;

    private MethodologySource(string reference, string contentDigest, string publisher, DateOnly issued)
    {
        Reference = reference;
        ContentDigest = contentDigest;
        Publisher = publisher;
        Issued = issued;
    }

    /// <summary>A citation a human can follow to the document itself.</summary>
    public string Reference { get; }

    /// <summary>SHA-256 of the document's bytes, lower-case hex.</summary>
    public string ContentDigest { get; }

    /// <summary>Who issued the ruling. A standard body, a board, a named scholar.</summary>
    public string Publisher { get; }

    public DateOnly Issued { get; }

    public static MethodologySource Create(
        string reference,
        string contentDigest,
        string publisher,
        DateOnly issued)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new DomainValidationException(
                nameof(reference),
                "An authoritative methodology must cite the document its rules came from. A rule "
                + "with no citation cannot be checked against what was actually ruled.");
        }

        if (string.IsNullOrWhiteSpace(publisher))
        {
            throw new DomainValidationException(
                nameof(publisher),
                "An authoritative methodology must name who issued it. 'Commonly used' is not an "
                + "issuer, and a ruling with no author is one nobody can question.");
        }

        var digest = (contentDigest ?? string.Empty).Trim().ToLowerInvariant();

        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
        {
            throw new DomainValidationException(
                nameof(contentDigest),
                "An authoritative methodology must bind its source document by SHA-256 content "
                + "digest. Without it the citation names a document that may since have been "
                + "revised, and every determination made under it would silently change meaning.");
        }

        var trimmed = reference.Trim();

        return new MethodologySource(
            trimmed.Length <= MaxReferenceLength ? trimmed : trimmed[..MaxReferenceLength],
            digest,
            publisher.Trim(),
            issued);
    }

    public IReadOnlyList<string> Canonical() =>
    [
        $"source-reference={Reference}",
        $"source-digest={ContentDigest}",
        $"source-publisher={Publisher}",
        $"source-issued={Issued.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
    ];

    public override string ToString() => $"{Publisher}: {Reference} ({ContentDigest[..12]}…)";
}

/// <summary>How a screen behaves when the evidence it needs is not there.</summary>
/// <remarks>
/// Only one value is permitted, and the others exist so their absence is visible. "Assume
/// permissible" is the single most dangerous option in this subsystem: it converts every gap in
/// the platform's data into a religious permission nobody granted.
/// </remarks>
public enum MissingEvidencePolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Refuse, naming what was missing. The only policy permitted.</summary>
    RefuseAndReport = 1,

    /// <summary>Treat absence as compliance. Never permitted.</summary>
    AssumePermissible = 2,

    /// <summary>Treat absence as exclusion. Not permitted: it reports a ruling nobody made.</summary>
    AssumeImpermissible = 3,
}

/// <summary>How a screen behaves when the evidence disagrees with itself.</summary>
public enum DisputePolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Refer for human review and refuse automatic execution. The only policy permitted.</summary>
    ReferForReview = 1,

    /// <summary>Take the permissive reading. Never permitted.</summary>
    ResolvePermissive = 2,

    /// <summary>Take the restrictive reading. Not permitted: it states a ruling nobody made.</summary>
    ResolveRestrictive = 3,
}

/// <summary>
/// A Shariah screening methodology, declared as versioned data rather than written into code.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Recognised methodologies differ, and the architecture must not pretend otherwise.</strong>
/// Standards disagree about the denominator - total assets against a trailing average market
/// capitalisation - about which liabilities count as interest-bearing debt, about how incidental
/// impermissible income is measured and at what share it becomes disqualifying, and about whether
/// purification is required. A system built around one set of constants cannot represent that
/// disagreement, and would quietly present one school's ruling as arithmetic.
/// </para>
/// <para>
/// <strong>No threshold is written here.</strong> This type is the shape a methodology takes;
/// the numbers arrive with an authoritative source or they do not arrive at all.
/// </para>
/// </remarks>
public sealed record ShariahMethodologyDefinition
{
    /// <summary>
    /// The prefix every synthetic fixture's key must carry.
    /// </summary>
    /// <remarks>
    /// Loud on purpose. A fixture whose key could be mistaken for a real standard is a fixture
    /// that will eventually be quoted as one.
    /// </remarks>
    public const string SyntheticKeyPrefix = "SYNTHETIC-TEST-ONLY.";

    private readonly List<BusinessActivityRule> _activityRules;
    private readonly List<FinancialScreenRule> _financialRules;

    private ShariahMethodologyDefinition(
        string key,
        CalculationVersion version,
        MethodologyProvenance provenance,
        MethodologySource? source,
        DateOnly effectiveFrom,
        DateOnly? effectiveTo,
        List<BusinessActivityRule> activityRules,
        List<FinancialScreenRule> financialRules,
        List<MethodologySource> dependencies,
        MissingEvidencePolicy missingEvidence,
        DisputePolicy disputes,
        PurificationPolicy purification,
        string statement)
    {
        Key = key;
        Version = version;
        Provenance = provenance;
        Source = source;
        EffectiveFrom = effectiveFrom;
        EffectiveTo = effectiveTo;
        _activityRules = activityRules;
        _financialRules = financialRules;
        Dependencies = dependencies;
        MissingEvidence = missingEvidence;
        Disputes = disputes;
        Purification = purification;
        Statement = statement;
    }

    public string Key { get; }

    public CalculationVersion Version { get; }

    public MethodologyProvenance Provenance { get; }

    /// <summary>The authoritative document, or null for a synthetic fixture.</summary>
    public MethodologySource? Source { get; }

    public DateOnly EffectiveFrom { get; }

    public DateOnly? EffectiveTo { get; }

    public IReadOnlyList<BusinessActivityRule> ActivityRules => _activityRules;

    public IReadOnlyList<FinancialScreenRule> FinancialRules => _financialRules;

    /// <summary>
    /// Other standards this methodology depends on for a definition or a rule.
    /// </summary>
    /// <remarks>
    /// Sealed by content digest like the primary source, because a rule whose meaning comes from
    /// another document is only as stable as that document. A clause may cite any of these.
    /// </remarks>
    public IReadOnlyList<MethodologySource> Dependencies { get; }

    public MissingEvidencePolicy MissingEvidence { get; }

    public DisputePolicy Disputes { get; }

    public PurificationPolicy Purification { get; }

    /// <summary>What the methodology claims, in words, including what it does not settle.</summary>
    public string Statement { get; }

    /// <summary>
    /// Whether a determination under this methodology may be reported as a religious finding.
    /// </summary>
    /// <remarks>
    /// Derived, never stored, so it cannot be set to true by a caller who wishes it were. Requires
    /// an authoritative source bound by content digest, and at least one rule to apply.
    /// </remarks>
    public bool IsCanonical =>
        Provenance == MethodologyProvenance.AuthoritativeSource
        && Source is not null
        && (_activityRules.Count > 0 || _financialRules.Count > 0);

    /// <summary>Whether this methodology is in force at a date.</summary>
    public bool AppliesOn(DateOnly date) =>
        date >= EffectiveFrom && (EffectiveTo is null || date <= EffectiveTo);

    public static ShariahMethodologyDefinition Create(
        string key,
        CalculationVersion version,
        MethodologyProvenance provenance,
        MethodologySource? source,
        DateOnly effectiveFrom,
        IEnumerable<BusinessActivityRule> activityRules,
        IEnumerable<FinancialScreenRule> financialRules,
        MissingEvidencePolicy missingEvidence,
        DisputePolicy disputes,
        PurificationPolicy purification,
        string statement,
        DateOnly? effectiveTo = null,
        IEnumerable<MethodologySource>? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(activityRules);
        ArgumentNullException.ThrowIfNull(financialRules);
        ArgumentNullException.ThrowIfNull(purification);

        // Materialised once. Everything below inspects them more than once, and an IEnumerable
        // enumerated twice can yield different rules the second time.
        var activity = activityRules.OrderBy(rule => rule.RuleKey, StringComparer.Ordinal).ToList();
        var financial = financialRules.OrderBy(rule => rule.RuleKey, StringComparer.Ordinal).ToList();

        var dependencySources = (dependencies ?? [])
            .OrderBy(dependency => dependency.ContentDigest, StringComparer.Ordinal)
            .ToList();

        var dependencyDigests = dependencySources
            .Select(dependency => dependency.ContentDigest)
            .ToHashSet(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DomainValidationException(nameof(key), "A methodology must have a stable key.");
        }

        if (string.IsNullOrWhiteSpace(statement))
        {
            throw new DomainValidationException(
                nameof(statement),
                "A methodology must say what it screens for and what it leaves unsettled. A set of "
                + "thresholds with no stated meaning cannot be reviewed by the people whose ruling "
                + "it claims to implement.");
        }

        if (!Enum.IsDefined(provenance) || provenance == MethodologyProvenance.Unjudged)
        {
            throw new DomainValidationException(
                nameof(provenance),
                "A methodology must say where its rules came from. An unattributed religious rule "
                + "is an invented one.");
        }

        Require(missingEvidence, MissingEvidencePolicy.RefuseAndReport, nameof(missingEvidence));
        Require(disputes, DisputePolicy.ReferForReview, nameof(disputes));

        var trimmedKey = key.Trim();

        // The two halves of the isolation rule, enforced in both directions so neither a mislabelled
        // fixture nor a fixture-keyed authority can exist.
        if (provenance == MethodologyProvenance.SyntheticTestFixture)
        {
            if (!trimmedKey.StartsWith(SyntheticKeyPrefix, StringComparison.Ordinal))
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.SyntheticMustBeLabelled",
                    $"A synthetic methodology's key must begin with '{SyntheticKeyPrefix}'. A "
                    + "fixture whose key could pass for a real standard is one that will eventually "
                    + "be quoted as one.");
            }

            if (source is not null)
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.SyntheticCannotCiteAuthority",
                    "A synthetic fixture may not cite an authoritative source. Its thresholds are "
                    + "arbitrary, and attaching a citation to them would misrepresent a ruling.");
            }
        }
        else
        {
            if (trimmedKey.StartsWith(SyntheticKeyPrefix, StringComparison.Ordinal))
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.SyntheticKeyCannotBeAuthoritative",
                    $"'{trimmedKey}' carries the synthetic prefix and claims authoritative "
                    + "provenance. A fixture cannot be promoted by changing one field.");
            }

            if (source is null)
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.AuthorityRequiresSource",
                    "An authoritative methodology must bind the document its rules came from, by "
                    + "reference and content digest. Rules with no source are rules somebody made "
                    + "up, and this subsystem exists so that cannot happen quietly.");
            }

            // Clause traceability, enforced rather than encouraged. A threshold whose clause
            // nobody recorded cannot be checked against what was actually ruled, and checking is
            // the only thing separating an implementation from an invention.
            var untraceable = activity.Select(rule => (rule.RuleKey, rule.Source))
                .Concat(financial.Select(rule => (rule.RuleKey, rule.Source)))
                .Where(entry => entry.Source is null)
                .Select(entry => entry.RuleKey)
                .ToList();

            if (untraceable.Count > 0)
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.RuleNotTraceableToClause",
                    $"An authoritative methodology's every rule must cite the clause it came from. "
                    + $"Untraceable: {string.Join(", ", untraceable)}.");
            }

            // And each clause must have been read from a document this methodology actually
            // binds, so a rule cannot cite a clause of some other edition.
            var foreign = activity.Select(rule => rule.Source!)
                .Concat(financial.Select(rule => rule.Source!))
                .Where(clause => !string.Equals(
                    clause.SourceContentDigest, source.ContentDigest, StringComparison.Ordinal)
                    && !dependencyDigests.Contains(clause.SourceContentDigest))
                .Select(clause => clause.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (foreign.Count > 0)
            {
                throw new DomainRuleViolationException(
                    "ShariahMethodology.ClauseFromUnboundDocument",
                    $"A rule cites a clause read from a document this methodology does not bind: "
                    + $"{string.Join(", ", foreign)}. A citation the methodology cannot vouch for "
                    + "is a citation nobody can follow.");
            }
        }

        if (effectiveTo is not null && effectiveTo < effectiveFrom)
        {
            throw new DomainValidationException(
                nameof(effectiveTo), "A methodology cannot cease before it takes effect.");
        }

        var duplicates = activity.Select(rule => rule.RuleKey)
            .Concat(financial.Select(rule => rule.RuleKey))
            .GroupBy(ruleKey => ruleKey, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicates.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ShariahMethodology.DuplicateRule",
                $"A rule key may appear once. Repeated: {string.Join(", ", duplicates)}.");
        }

        return new ShariahMethodologyDefinition(
            trimmedKey, version, provenance, source, effectiveFrom, effectiveTo,
            activity, financial, dependencySources, missingEvidence, disputes, purification,
            statement.Trim());
    }

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"methodology={Key}",
            $"version={Version}",
            $"provenance={Provenance}",
            $"effective-from={EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            $"effective-to={EffectiveTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "open"}",
            $"missing-evidence={MissingEvidence}",
            $"disputes={Disputes}",
            $"statement={Statement}",
            $"activity-rule-count={_activityRules.Count.ToString(CultureInfo.InvariantCulture)}",
            $"financial-rule-count={_financialRules.Count.ToString(CultureInfo.InvariantCulture)}",
        };

        lines.AddRange(Source?.Canonical() ?? ["source=none"]);
        lines.AddRange(Dependencies.SelectMany(dependency => dependency.Canonical()).Select(line => $"dependency|{line}"));
        lines.AddRange(Purification.Canonical());
        lines.AddRange(_activityRules.SelectMany(rule => rule.Canonical()).Select(line => $"activity|{line}"));
        lines.AddRange(_financialRules.SelectMany(rule => rule.Canonical()).Select(line => $"financial|{line}"));

        return lines;
    }

    /// <summary>The semantic identity of the whole methodology.</summary>
    public string Digest() => SemanticDigest.Of("shar1a-methodology@1", Canonical());

    public override string ToString() =>
        $"{Key} {Version} ({Provenance}, {(IsCanonical ? "canonical" : "not canonical")})";

    private static void Require<T>(T declared, T permitted, string parameter)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(declared))
        {
            throw new DomainValidationException(parameter, $"'{declared}' is not a {typeof(T).Name}.");
        }

        if (!declared.Equals(permitted))
        {
            throw new DomainRuleViolationException(
                $"ShariahMethodology.{typeof(T).Name}NotPermitted",
                $"'{declared}' is nameable so that its absence is visible, but this build permits "
                + $"only {permitted}. A screen that resolves uncertainty in either direction states "
                + "a ruling nobody made.");
        }
    }
}

/// <summary>
/// Whether, and on what basis, a methodology requires purification of incidental income.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Modelled now and computed by nothing.</strong> Several methodologies permit a company
/// with a small share of impermissible income and require the investor to give away the
/// corresponding portion of their return. That is a real obligation, it is methodology-specific,
/// and a system that forgot it would leave its user unknowingly in breach.
/// </para>
/// <para>
/// So the concept is carried on every methodology and every assessment, and no amount is
/// calculated: an amount computed without a sealed basis would be a number the user might act on.
/// </para>
/// </remarks>
public sealed record PurificationPolicy(
    bool Required,
    string BasisDescription,
    string SourceClause)
{
    /// <summary>The state before any authoritative methodology exists: unknown, not "not required".</summary>
    public static PurificationPolicy Undetermined { get; } = new(
        false,
        "Undetermined. No authoritative methodology is sealed, so whether purification is required "
        + "and on what basis it would be computed are both unknown. This is not a finding that "
        + "purification is unnecessary.",
        "none");

    public IReadOnlyList<string> Canonical() =>
    [
        $"purification-required={Required}",
        $"purification-basis={BasisDescription}",
        $"purification-clause={SourceClause}",
    ];
}
