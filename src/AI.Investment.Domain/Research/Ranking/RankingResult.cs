using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// The four populations a rank must be read against, all of them required.
/// </summary>
/// <remarks>
/// <para>
/// <strong>"Rank 12" is not a fact until the denominator is attached, and the wrong denominator is
/// worse than none.</strong> Reporting twelfth of four hundred when only two hundred and
/// seventy-six subjects could be ranked at all overstates the field by a third and hides the
/// eligibility story completely. The four numbers are different and each answers a question
/// somebody will ask: how big is the sealed universe, how much of it existed at this cutoff, how
/// much of that could be scored, and how much was.
/// </para>
/// <para>
/// They are constructor parameters on the result rather than optional properties, so a ranking
/// that does not carry them cannot be constructed. That is the only way an omission stays
/// impossible rather than merely discouraged.
/// </para>
/// </remarks>
/// <param name="SealedUniverseMembers">Everyone the sealed manifest names, at any time in the window.</param>
/// <param name="UniverseAtCutoff">Those whose membership span covers the cutoff.</param>
/// <param name="RankingEligible">Those with every required component computed.</param>
/// <param name="Ranked">Those actually given a position. Equal to <paramref name="RankingEligible"/>
/// whenever scoring succeeds for every eligible subject, and reported separately so that the two
/// cannot silently merge.</param>
public sealed record RankingDenominators(
    int SealedUniverseMembers,
    int UniverseAtCutoff,
    int RankingEligible,
    int Ranked)
{
    public static RankingDenominators Of(
        int sealedUniverseMembers,
        int universeAtCutoff,
        int rankingEligible,
        int ranked)
    {
        if (sealedUniverseMembers < 0 || universeAtCutoff < 0 || rankingEligible < 0 || ranked < 0)
        {
            throw new DomainValidationException(
                nameof(sealedUniverseMembers), "A population cannot be negative.");
        }

        if (universeAtCutoff > sealedUniverseMembers)
        {
            throw new DomainRuleViolationException(
                "RankingDenominators.UniverseExceedsSealed",
                $"{universeAtCutoff} members at the cutoff exceeds the {sealedUniverseMembers} the "
                + "manifest seals. A cutoff population larger than the universe means the two were "
                + "read from different sources.");
        }

        if (rankingEligible > universeAtCutoff)
        {
            throw new DomainRuleViolationException(
                "RankingDenominators.EligibleExceedsUniverse",
                $"{rankingEligible} eligible subjects exceeds the {universeAtCutoff} in the universe "
                + "at the cutoff. Something outside the universe was scored.");
        }

        if (ranked > rankingEligible)
        {
            throw new DomainRuleViolationException(
                "RankingDenominators.RankedExceedsEligible",
                $"{ranked} ranked exceeds {rankingEligible} eligible. A subject was ranked without "
                + "being found eligible first.");
        }

        return new RankingDenominators(sealedUniverseMembers, universeAtCutoff, rankingEligible, ranked);
    }

    public CoverageRatio EligibleOfUniverse =>
        CoverageRatio.Of(RankingEligible, UniverseAtCutoff, "UniverseAtCutoff");

    public CoverageRatio UniverseOfSealed =>
        CoverageRatio.Of(UniverseAtCutoff, SealedUniverseMembers, "SealedUniverseMembers");

    public IReadOnlyList<string> Canonical() =>
    [
        $"sealed-universe-members={SealedUniverseMembers.ToString(CultureInfo.InvariantCulture)}",
        $"universe-at-cutoff={UniverseAtCutoff.ToString(CultureInfo.InvariantCulture)}",
        $"ranking-eligible={RankingEligible.ToString(CultureInfo.InvariantCulture)}",
        $"ranked={Ranked.ToString(CultureInfo.InvariantCulture)}",
    ];

    public override string ToString() =>
        $"{Ranked} ranked, {EligibleOfUniverse}, {UniverseOfSealed}";
}

/// <summary>
/// One component's contribution for one subject: the feature's own value, its position within the
/// population, and what that contributed to the score.
/// </summary>
/// <remarks>
/// All three are carried because each answers a different question. The raw value is what the
/// filing said; the normalised value is where that put the subject among its peers; the
/// contribution is how much of the final score came from here. A score reported without them is
/// one nobody can take apart.
/// </remarks>
/// <param name="FeatureKey">The feature, by key.</param>
/// <param name="Direction">The direction this score declared for it.</param>
/// <param name="Weight">The declared weight.</param>
/// <param name="Raw">The feature's own computed value.</param>
/// <param name="Normalised">Its position in the comparison population, in the open interval (0, 1).</param>
/// <param name="Contribution">Weight times normalised position.</param>
public sealed record ScoredComponent(
    string FeatureKey,
    ScoreDirection Direction,
    decimal Weight,
    MetricValue Raw,
    decimal Normalised,
    decimal Contribution)
{
    public IReadOnlyList<string> Canonical() =>
    [
        $"component={FeatureKey}",
        $"direction={Direction}",
        $"weight={FeatureNumericPolicy.Canonical(Weight)}",
        $"raw={FeatureNumericPolicy.Canonical(Raw)}",
        $"normalised={FeatureNumericPolicy.Canonical(Normalised)}",
        $"contribution={FeatureNumericPolicy.Canonical(Contribution)}",
    ];

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{FeatureKey}: raw {Raw}, p={Normalised:0.####}, +{Contribution:0.####}");
}

/// <summary>
/// One subject's outcome: a position and a score, or a stated reason there is neither.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The score is null unless the subject was ranked</strong>, and there is no factory that
/// takes a bare number. A refused subject carrying a zero score would sort below every measured
/// subject and be indistinguishable from one measured and found poor, which is the single most
/// consequential mistake a ranking layer can make.
/// </para>
/// <para>
/// Evidence confidence is present on every outcome, ranked or not, and is never folded into
/// <see cref="ResearchOpportunityScore"/>.
/// </para>
/// </remarks>
public sealed record ResearchRankingOutcome
{
    private readonly List<ScoredComponent> _components;

    private ResearchRankingOutcome(
        string subjectKey,
        RankingEligibilityResult eligibility,
        EvidenceConfidenceResult confidence,
        decimal? score,
        int? rank,
        List<ScoredComponent> components)
    {
        SubjectKey = subjectKey;
        Eligibility = eligibility;
        Confidence = confidence;
        ResearchOpportunityScore = score;
        ResearchRank = rank;
        _components = components;
    }

    /// <summary>The portable business key. Never a surrogate, never a ticker.</summary>
    public string SubjectKey { get; }

    public RankingEligibilityResult Eligibility { get; }

    /// <summary>How broadly corroborated the evidence is. Never multiplied into the score.</summary>
    public EvidenceConfidenceResult Confidence { get; }

    /// <summary>
    /// The deterministic research score under the named definition, or null when not ranked.
    /// </summary>
    /// <remarks>
    /// A research quantity, not a recommendation, not an expected return and not a probability.
    /// </remarks>
    public decimal? ResearchOpportunityScore { get; }

    /// <summary>The competition rank within the ranked population, or null when not ranked.</summary>
    public int? ResearchRank { get; }

    public IReadOnlyList<ScoredComponent> Components => _components;

    public bool IsRanked => ResearchRank is not null;

    internal static ResearchRankingOutcome Refused(
        RankingEligibilityResult eligibility,
        EvidenceConfidenceResult confidence) =>
        new(eligibility.SubjectKey, eligibility, confidence, null, null, []);

    internal static ResearchRankingOutcome Scored(
        RankingEligibilityResult eligibility,
        EvidenceConfidenceResult confidence,
        decimal score,
        int rank,
        List<ScoredComponent> components) =>
        new(eligibility.SubjectKey, eligibility, confidence, score, rank, components);

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"subject={SubjectKey}",
            $"eligibility={Eligibility.Eligibility}",
            $"decided-by={Eligibility.DecidedByFeature}",
            $"confidence={Confidence.Confidence}",
            $"families={Confidence.AdmissibleFamilies?.ToString(CultureInfo.InvariantCulture) ?? "refused"}",
            $"score={(ResearchOpportunityScore is null ? "none" : FeatureNumericPolicy.Canonical(ResearchOpportunityScore.Value))}",
            $"rank={ResearchRank?.ToString(CultureInfo.InvariantCulture) ?? "none"}",
        };

        lines.AddRange(_components.SelectMany(component => component.Canonical()));

        return lines;
    }

    public override string ToString() => IsRanked
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"{SubjectKey}: rank {ResearchRank}, score {ResearchOpportunityScore:0.####}, {Confidence.Confidence}")
        : $"{SubjectKey}: {Eligibility.Eligibility}";
}

/// <summary>
/// A whole ranking: the question, what it stood on, what it found, and every denominator.
/// </summary>
/// <remarks>
/// The three digests mirror the three INT-1A and INT-1B established, at the ranking layer.
/// <see cref="DefinitionDigest"/> is what was asked, <see cref="InputDigest"/> is what it stood on,
/// <see cref="ResultDigest"/> is what it found - and none of them binds a run id, an execution
/// instant, a machine, a database name or a surrogate key.
/// </remarks>
public sealed record ResearchRanking
{
    private readonly List<ResearchRankingOutcome> _outcomes;

    internal ResearchRanking(
        ResearchScoreDefinition definition,
        KnowledgeCutoff cutoff,
        string universeScope,
        RankingDenominators denominators,
        List<ResearchRankingOutcome> outcomes,
        string inputDigest)
    {
        Definition = definition;
        Cutoff = cutoff;
        UniverseScope = universeScope;
        Denominators = denominators;
        _outcomes = outcomes;
        InputDigest = inputDigest;
    }

    public ResearchScoreDefinition Definition { get; }

    public KnowledgeCutoff Cutoff { get; }

    /// <summary>The universe's stable name, never a surrogate id.</summary>
    public string UniverseScope { get; }

    /// <summary>All four populations. Required, so omission is unrepresentable.</summary>
    public RankingDenominators Denominators { get; }

    /// <summary>Every subject in the universe at the cutoff, ranked or refused, in key order.</summary>
    public IReadOnlyList<ResearchRankingOutcome> Outcomes => _outcomes;

    public string DefinitionDigest => Definition.Digest();

    /// <summary>The semantic identity of exactly the feature evidence the ranking stood on.</summary>
    public string InputDigest { get; }

    /// <summary>Ranked subjects, best rank first, ties broken for display only by subject key.</summary>
    public IReadOnlyList<ResearchRankingOutcome> Ranked => _outcomes
        .Where(outcome => outcome.IsRanked)
        .OrderBy(outcome => outcome.ResearchRank!.Value)
        .ThenBy(outcome => outcome.SubjectKey, StringComparer.Ordinal)
        .ToList();

    /// <summary>How many subjects fell to each eligibility verdict.</summary>
    public IReadOnlyDictionary<RankingEligibility, int> ByEligibility => _outcomes
        .GroupBy(outcome => outcome.Eligibility.Eligibility)
        .ToDictionary(group => group.Key, group => group.Count());

    /// <summary>How many subjects fell to each confidence tier.</summary>
    public IReadOnlyDictionary<EvidenceConfidence, int> ByConfidence => _outcomes
        .GroupBy(outcome => outcome.Confidence.Confidence)
        .ToDictionary(group => group.Key, group => group.Count());

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"definition={DefinitionDigest}",
            $"cutoff={Cutoff}",
            $"universe={UniverseScope}",
        };

        lines.AddRange(Denominators.Canonical());

        // Ordered by subject key, never by rank or by enumeration: two runs that differ only in
        // the order the database returned rows must produce one digest.
        foreach (var outcome in _outcomes.OrderBy(entry => entry.SubjectKey, StringComparer.Ordinal))
        {
            lines.AddRange(outcome.Canonical().Select(line => $"outcome|{line}"));
        }

        return lines;
    }

    /// <summary>The semantic identity of what the ranking found.</summary>
    public string ResultDigest() => ResearchDigest.Of("int1c-ranking-result@1", Canonical());

    /// <summary>Whether another ranking answered the same question over the same evidence the same way.</summary>
    public bool ReproducedBy(ResearchRanking other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return string.Equals(DefinitionDigest, other.DefinitionDigest, StringComparison.Ordinal)
            && string.Equals(InputDigest, other.InputDigest, StringComparison.Ordinal)
            && string.Equals(ResultDigest(), other.ResultDigest(), StringComparison.Ordinal);
    }

    public override string ToString() => $"{Definition.Key} @ {Cutoff}: {Denominators}";
}
