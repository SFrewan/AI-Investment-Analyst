namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// Every feature this build ships, split by the kind of subject it is about.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two catalogues, because a universe has one kind of member.</strong> Company features are
/// keyed by CIK and security features by the vendor symbol the platform acquired under; a single
/// catalogue run against a CIK universe would report every security feature as missing for every
/// member, which is a coverage report about a join rather than about the evidence.
/// </para>
/// <para>
/// <strong>Ten computable features, one refused on purpose.</strong> The refused one -
/// <see cref="PriceChangeOneYearFeature"/> - is what keeps the corporate-action gate honest: a
/// guard against split-sensitive features is trivially satisfied by a catalogue that has none, and
/// a refusal nobody exercises is a refusal nobody has tested.
/// </para>
/// <para>
/// A plain list, declared here. Nothing scans the assembly for features: a registry that discovers
/// its own members makes the set of things the platform computes a property of what happened to be
/// compiled, and a digest over that is not a digest over a question anyone asked.
/// </para>
/// </remarks>
public static class ResearchFeatureCatalogue
{
    /// <summary>Features about a filer, keyed by CIK. All dependency-free.</summary>
    public static IReadOnlyList<IResearchFeature> Company { get; } =
    [
        new FinancialAttributeCountFeature(),
        new FinancialPeriodCountFeature(),
        new LatestFinancialAgeFeature(),
        new EvidenceFamilyCountFeature(),
        new LatestRevenueFeature(),
        new RevenueGrowthYearOverYearFeature(),
        AnnualRatioFeature.NetMargin,
        AnnualRatioFeature.CurrentRatio,
    ];

    /// <summary>
    /// Features about a listed instrument, keyed by the acquisition symbol.
    /// </summary>
    /// <remarks>
    /// Two descriptive features that splits cannot distort, and one that they can - carried,
    /// declared <see cref="CorporateActionsDependency.Required"/>, and never computed.
    /// </remarks>
    public static IReadOnlyList<IResearchFeature> Security { get; } =
    [
        new SessionsObservedFeature(),
        new LatestCloseAgeFeature(),
        new PriceChangeOneYearFeature(),
    ];

    /// <summary>Everything, for the guards and the catalogue report.</summary>
    public static IReadOnlyList<IResearchFeature> All { get; } = [.. Company, .. Security];

    /// <summary>Those that may produce a value in this build.</summary>
    public static IReadOnlyList<IResearchFeature> Computable { get; } =
        All.Where(feature => feature.Definition.IsComputableInThisBuild).ToList();
}
