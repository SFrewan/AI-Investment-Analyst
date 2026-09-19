using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Whether the platform holds what a Shariah screen would need for one company at one cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Readiness is not eligibility, and the vocabulary keeps them apart on purpose.</strong>
/// Nothing in this type says a company is permissible. It says whether the evidence exists to ask
/// the question at all - which is the only thing that can honestly be measured while no
/// authoritative methodology is sealed. A reader who mistakes one for the other would be reading
/// a religious finding out of a data census.
/// </para>
/// </remarks>
public enum ShariahEvidenceReadiness
{
    /// <summary>Not assessed. The zero value.</summary>
    NotAssessed = 0,

    /// <summary>Every concept a screen would need is present and point-in-time usable.</summary>
    Ready = 1,

    /// <summary>Some required concepts are present and others are not.</summary>
    Partial = 2,

    /// <summary>None of the required evidence is available.</summary>
    Insufficient = 3,

    /// <summary>
    /// Evidence exists but only as current-state data with no historical validity, so it can
    /// answer a question about today and not one about a past cutoff.
    /// </summary>
    CurrentStateOnly = 4,
}

/// <summary>
/// What one company's evidence would support, measured rather than assumed.
/// </summary>
/// <remarks>
/// Every sealed member receives one of these; none is omitted. The financial concepts are
/// reported individually rather than as a single verdict, because "we have total assets but no
/// receivables" and "we have nothing" call for different acquisition work.
/// </remarks>
public sealed record CompanyEvidenceReadiness
{
    private readonly Dictionary<ShariahFinancialConcept, bool> _concepts;

    public CompanyEvidenceReadiness(
        string subjectKey,
        DateTime cutoffUtc,
        ShariahEvidenceReadiness businessActivity,
        ShariahEvidenceReadiness financial,
        ShariahEvidenceReadiness denominator,
        Dictionary<ShariahFinancialConcept, bool> concepts,
        bool historicalAssessmentPossible,
        string detail)
    {
        SubjectKey = subjectKey;
        CutoffUtc = cutoffUtc;
        BusinessActivity = businessActivity;
        Financial = financial;
        Denominator = denominator;
        _concepts = concepts;
        HistoricalAssessmentPossible = historicalAssessmentPossible;
        Detail = detail;
    }

    public string SubjectKey { get; }

    public DateTime CutoffUtc { get; }

    /// <summary>Whether what the company does could be established from evidence.</summary>
    public ShariahEvidenceReadiness BusinessActivity { get; }

    /// <summary>Whether the financial concepts a screen would need are present.</summary>
    public ShariahEvidenceReadiness Financial { get; }

    /// <summary>Whether a ratio denominator could be reconstructed point-in-time.</summary>
    public ShariahEvidenceReadiness Denominator { get; }

    /// <summary>Which individual concepts were found, so a gap names itself.</summary>
    public IReadOnlyDictionary<ShariahFinancialConcept, bool> Concepts => _concepts;

    /// <summary>
    /// Whether a screen at this cutoff could use only evidence knowable then.
    /// </summary>
    public bool HistoricalAssessmentPossible { get; }

    public string Detail { get; }

    /// <summary>
    /// Whether every layer a screen needs is present. Still not a statement about permissibility.
    /// </summary>
    public bool FullyScreenable =>
        BusinessActivity == ShariahEvidenceReadiness.Ready
        && Financial == ShariahEvidenceReadiness.Ready
        && Denominator == ShariahEvidenceReadiness.Ready;

    public IReadOnlyList<string> Canonical() =>
    [
        $"subject={SubjectKey}",
        $"cutoff={CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
        $"activity={BusinessActivity}",
        $"financial={Financial}",
        $"denominator={Denominator}",
        $"historical-possible={HistoricalAssessmentPossible}",
        .. _concepts
            .OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal)
            .Select(pair => $"concept={pair.Key}:{pair.Value}"),
    ];

    public override string ToString() =>
        $"{SubjectKey}: activity {BusinessActivity}, financial {Financial}, denominator {Denominator}";
}

/// <summary>
/// The readiness census over a whole universe at one cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A census, never a screen.</strong> It reports what could be asked, and the language is
/// chosen so no line of it reads as a ruling: <em>screenable</em> rather than <em>eligible</em>,
/// <em>evidence ready</em> rather than <em>compliant</em>. Until an authoritative methodology is
/// sealed there is nothing else that can be said truthfully.
/// </para>
/// </remarks>
public sealed record ShariahReadinessCensus
{
    private readonly List<CompanyEvidenceReadiness> _companies;

    public ShariahReadinessCensus(
        DateTime cutoffUtc,
        int sealedUniverseMembers,
        int universeAtCutoff,
        List<CompanyEvidenceReadiness> companies,
        string methodologyDigest,
        bool methodologyCanonical)
    {
        CutoffUtc = cutoffUtc;
        SealedUniverseMembers = sealedUniverseMembers;
        UniverseAtCutoff = universeAtCutoff;
        _companies = companies;
        MethodologyDigest = methodologyDigest;
        MethodologyCanonical = methodologyCanonical;
    }

    public DateTime CutoffUtc { get; }

    public int SealedUniverseMembers { get; }

    public int UniverseAtCutoff { get; }

    public IReadOnlyList<CompanyEvidenceReadiness> Companies => _companies;

    /// <summary>The methodology whose concept requirements the census was measured against.</summary>
    public string MethodologyDigest { get; }

    /// <summary>
    /// Whether that methodology is authoritative. When false, the census measures readiness
    /// against a fixture's concept list and says nothing about any real ruling.
    /// </summary>
    public bool MethodologyCanonical { get; }

    public int BusinessActivityReady =>
        _companies.Count(entry => entry.BusinessActivity == ShariahEvidenceReadiness.Ready);

    public int BusinessActivityInsufficient =>
        _companies.Count(entry => entry.BusinessActivity == ShariahEvidenceReadiness.Insufficient);

    public int FinancialReady =>
        _companies.Count(entry => entry.Financial == ShariahEvidenceReadiness.Ready);

    public int FinancialPartial =>
        _companies.Count(entry => entry.Financial == ShariahEvidenceReadiness.Partial);

    public int FinancialInsufficient =>
        _companies.Count(entry => entry.Financial == ShariahEvidenceReadiness.Insufficient);

    public int DenominatorReady =>
        _companies.Count(entry => entry.Denominator == ShariahEvidenceReadiness.Ready);

    public int DenominatorInsufficient =>
        _companies.Count(entry => entry.Denominator == ShariahEvidenceReadiness.Insufficient);

    public int HistoricalAssessmentPossible =>
        _companies.Count(entry => entry.HistoricalAssessmentPossible);

    /// <summary>
    /// Members whose evidence would support every layer of a screen. Not a count of eligible
    /// companies, and never to be reported as one.
    /// </summary>
    public int FullyScreenable => _companies.Count(entry => entry.FullyScreenable);

    public int NotScreenableYet => _companies.Count - FullyScreenable;

    /// <summary>How many concepts were found, across the whole universe.</summary>
    public IReadOnlyDictionary<ShariahFinancialConcept, int> ConceptCoverage => _companies
        .SelectMany(entry => entry.Concepts)
        .Where(pair => pair.Value)
        .GroupBy(pair => pair.Key)
        .ToDictionary(group => group.Key, group => group.Count());

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"cutoff={CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            $"methodology={MethodologyDigest}",
            $"methodology-canonical={MethodologyCanonical}",
            $"sealed-universe-members={SealedUniverseMembers.ToString(CultureInfo.InvariantCulture)}",
            $"universe-at-cutoff={UniverseAtCutoff.ToString(CultureInfo.InvariantCulture)}",
            $"activity-ready={BusinessActivityReady.ToString(CultureInfo.InvariantCulture)}",
            $"financial-ready={FinancialReady.ToString(CultureInfo.InvariantCulture)}",
            $"financial-partial={FinancialPartial.ToString(CultureInfo.InvariantCulture)}",
            $"financial-insufficient={FinancialInsufficient.ToString(CultureInfo.InvariantCulture)}",
            $"denominator-ready={DenominatorReady.ToString(CultureInfo.InvariantCulture)}",
            $"historical-possible={HistoricalAssessmentPossible.ToString(CultureInfo.InvariantCulture)}",
            $"fully-screenable={FullyScreenable.ToString(CultureInfo.InvariantCulture)}",
        };

        foreach (var entry in _companies.OrderBy(company => company.SubjectKey, StringComparer.Ordinal))
        {
            lines.AddRange(entry.Canonical().Select(line => $"company|{line}"));
        }

        return lines;
    }

    /// <summary>The semantic identity of the census.</summary>
    public string Digest() => SemanticDigest.Of("shar1a-readiness-census@1", Canonical());

    public override string ToString() =>
        $"{CutoffUtc:yyyy-MM-dd}: {FullyScreenable}/{UniverseAtCutoff} screenable "
        + $"of {SealedUniverseMembers} sealed";
}
