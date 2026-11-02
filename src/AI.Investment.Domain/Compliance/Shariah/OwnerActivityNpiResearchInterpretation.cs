using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// The prohibited activities SS21 2/1 and 3/4/1 name, in the human-verified Arabic. The text gives them
/// as examples; this list is closed only because RA-Q1-A2 refuses to extend it.
/// </summary>
public enum NamedProhibitedActivity
{
    /// <summary>No named category. The zero value; never a classification.</summary>
    None = 0,

    /// <summary>«تصنيع الخمور» (2/1).</summary>
    LiquorManufacture = 1,

    /// <summary>«الاتجار في الخنازير» (2/1), «كالخنزير» (3/4/1).</summary>
    Swine = 2,

    /// <summary>«التعامل بالربا» (2/1, 3/4/1). Overlaps the NPI-INTEREST family.</summary>
    Riba = 3,
}

/// <summary>
/// The state one revenue source can reach under RA-Q1-A2. There is deliberately no permissible state:
/// the verified text supplies no permissibility basis, so this authority can never produce one.
/// </summary>
public enum ActivitySourceState
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>A curated entry attributes the source, for its exact period, to one named prohibited activity.</summary>
    ProhibitedNamedCategory = 1,

    /// <summary>No curated entry, or a curated activity outside the named categories. Never permissible, never zero.</summary>
    Unclassified = 2,

    /// <summary>The source combines a named activity with another and the evidence does not separate them.</summary>
    Mixed = 3,

    /// <summary>Curated entries for the same source disagree.</summary>
    Conflict = 4,
}

/// <summary>What a curated member-to-category entry says about one revenue member.</summary>
public enum ActivityTableEntryKind
{
    /// <summary>Not stated. The zero value; an entry carrying it is refused.</summary>
    NotStated = 0,

    /// <summary>The member is exactly one named prohibited activity.</summary>
    NamedCategory = 1,

    /// <summary>The member is an activity that is none of the named categories. It stays Unclassified.</summary>
    NotNamedActivity = 2,

    /// <summary>The member combines a named activity with another, unseparated.</summary>
    Mixed = 3,

    /// <summary>The member is a residual, unallocated, corporate, reconciling or eliminations member.</summary>
    ResidualOrUnallocated = 4,
}

/// <summary>Who curated a table entry. An AI or model is not a curator.</summary>
public enum ActivityTableCurator
{
    /// <summary>Not stated. The zero value; refused.</summary>
    NotStated = 0,

    /// <summary>The project owner, recording an owner research curation. Not a scholar.</summary>
    ProjectOwnerResearchCuration = 1,

    /// <summary>An AI or model. Never accepted.</summary>
    ArtificialIntelligence = 2,
}

/// <summary>
/// One human-curated, exact-key table entry: issuer, axis, member and period end, as the source states
/// them. Nothing is normalised, matched by similarity or inferred from a label.
/// </summary>
public sealed record ActivityTableEntry(
    string Issuer,
    string Axis,
    string Member,
    DateOnly PeriodEnd,
    ActivityTableEntryKind Kind,
    NamedProhibitedActivity Category,
    ActivityTableCurator Curator,
    string Basis);

/// <summary>One revenue member with an explicit source amount.</summary>
public sealed record ActivityRevenueLine(string Issuer, string Axis, string Member, DateOnly PeriodEnd, decimal Amount, string Currency);

/// <summary>
/// The activity-family result for one issuer and period under RA-Q1-A2 and RA-Q2-A2. There is
/// deliberately no explicit-zero state: RA-Q4-A is unreachable under RA-Q1-A2.
/// </summary>
public enum ActivityFamilyState
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>At least one named prohibited amount is established - a lower bound of the family, never its whole.</summary>
    KnownPositiveProhibitedActivityRevenue = 1,

    /// <summary>The breakdown is complete and curated, no named activity appears, and the residual is still unknown.</summary>
    NoNamedProhibitedActivityEvidenceButResidualUnknown = 2,

    /// <summary>A named activity is mixed with another and unseparated: neither whole nor zero.</summary>
    MixedActivityRevenueUnallocatable = 3,

    /// <summary>At least one member has no curated entry.</summary>
    ActivityClassificationIncomplete = 4,

    /// <summary>The breakdown does not reconcile, or a member is curated residual or unallocated.</summary>
    RevenueBreakdownIncomplete = 5,

    /// <summary>Curated entries conflict.</summary>
    Conflict = 6,
}

/// <summary>The activity amounts a numerator lower bound may add, with riba de-duplicated against interest.</summary>
public sealed record ActivityNumeratorContribution(decimal InterestAndRiba, decimal LiquorManufacture, decimal Swine)
{
    /// <summary>The single contribution: interest and riba once, plus the other named activities.</summary>
    public decimal Total => InterestAndRiba + LiquorManufacture + Swine;
}

/// <summary>
/// The owner-adopted research selection for the activity side of clause 3/4/4's residual
/// («ممارسة نشاط محرم»), sealed in SHAR-REVIEW-NPI-B-R-SEAL: RA-Q1 = RA-Q1-A2, RA-Q2 = RA-Q2-A2.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What it can do.</strong> Establish named prohibited-activity revenue for a member that a human
/// has attributed, by exact key and period, to liquor manufacture, swine or riba; and decide whether a
/// revenue breakdown is structurally complete.
/// </para>
/// <para>
/// <strong>What it can never do.</strong> Classify any revenue permissible; establish a zero activity
/// residual (RA-Q4-A); close the activity or ownership family; authorise execution. Like the other owner
/// research interpretations, its authorisation properties are static and false and the execution gate
/// cannot reference it. It is not a fatwa, a scholar's decision or an AAOIFI interpretation.
/// </para>
/// </remarks>
public sealed class OwnerActivityNpiResearchInterpretation
{
    /// <summary>The disclaimer bound into the digest.</summary>
    public const string Disclaimer =
        "This is an owner-adopted research selection for the activity side of AAOIFI SS21 clause 3/4/4, used "
        + "only for offline historical research. It is not an official AAOIFI interpretation, fatwa, qualified "
        + "scholar decision, Shari'ah board ruling, or authorization for paper trading, live trading or capital "
        + "deployment. It never classifies any activity as permissible.";

    /// <summary>The only option this type represents for RA-Q1.</summary>
    public const string RaQ1Option = "RA-Q1-A2";

    /// <summary>The only option this type represents for RA-Q2.</summary>
    public const string RaQ2Option = "RA-Q2-A2";

    /// <summary>The named categories, closed: absence from them establishes nothing.</summary>
    public static IReadOnlyList<NamedProhibitedActivity> NamedCategories { get; } =
        [NamedProhibitedActivity.LiquorManufacture, NamedProhibitedActivity.Swine, NamedProhibitedActivity.Riba];

    private OwnerActivityNpiResearchInterpretation(
        string baseMethodologyDigest,
        string activityArabicVerificationDigest,
        string activityOptionMatrixDigest,
        string parentInterpretationDigest,
        int interpretationVersion)
    {
        BaseMethodologyDigest = baseMethodologyDigest;
        ActivityArabicVerificationDigest = activityArabicVerificationDigest;
        ActivityOptionMatrixDigest = activityOptionMatrixDigest;
        ParentInterpretationDigest = parentInterpretationDigest;
        InterpretationVersion = interpretationVersion;
    }

    public string BaseMethodologyDigest { get; }

    /// <summary>The human verification of the Arabic of 2/1 and 3/4/1.</summary>
    public string ActivityArabicVerificationDigest { get; }

    /// <summary>The re-derived RA-Q1/RA-Q2 option matrix the selection was made from.</summary>
    public string ActivityOptionMatrixDigest { get; }

    /// <summary>The owner NPI research interpretation (V1) this extends without changing.</summary>
    public string ParentInterpretationDigest { get; }

    public int InterpretationVersion { get; }

    /// <summary>The sealed selections.</summary>
    public static IReadOnlyDictionary<string, string> Selections { get; } =
        new SortedDictionary<string, string>(StringComparer.Ordinal) { ["RA-Q1"] = RaQ1Option, ["RA-Q2"] = RaQ2Option };

    /// <summary>Always <see cref="ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation"/>.</summary>
    public static ShariahResearchAuthorityType AuthorityType =>
        ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation;

    /// <summary>The classification authority kind a named-category amount carries.</summary>
    public static ClassificationAuthorityKind ClassificationAuthority => ClassificationAuthorityKind.SealedOwnerResearchInterpretation;

    /// <summary>Always false. RA-Q1-A2 supplies no permissibility basis.</summary>
    public static bool PermissibleClassificationPossible => false;

    /// <summary>Always false. RA-Q4-A needs RA-Q1-B or RA-Q1-EXTERNAL.</summary>
    public static bool RaQ4Executable => false;

    /// <summary>Always false. A complete breakdown is not a zero residual.</summary>
    public static bool ExplicitZeroActivityResidualPossible => false;

    /// <summary>Always false. The activity family is never complete under this selection.</summary>
    public static bool ActivityFamilyComplete => false;

    /// <summary>Always false.</summary>
    public static bool ExecutionAuthorized => false;

    /// <summary>Always false.</summary>
    public static bool PaperTradingAuthorized => false;

    /// <summary>Always false.</summary>
    public static bool LiveTradingAuthorized => false;

    /// <summary>Always true.</summary>
    public static bool ExternalQualifiedReviewRequiredForExecution => true;

    /// <summary>The activities it may support.</summary>
    public static IReadOnlyList<string> PermittedActivities { get; } =
        ["evidence-classification-for-research", "historical-screening", "backtesting", "scenario-analysis"];

    /// <summary>The activities it may never support.</summary>
    public static IReadOnlyList<string> ForbiddenActivities { get; } =
    [
        "shariah-execution-approval",
        "paper-trading",
        "live-trading",
        "capital-deployment",
        "broker-order-creation",
        "aaoifi-certification-claim",
        "scholar-approval-claim",
        "permissible-activity-classification",
        "explicit-zero-activity-residual",
    ];

    /// <summary>
    /// Creates the interpretation. Both questions must be selected explicitly, and only RA-Q1-A2 with
    /// RA-Q2-A2 is representable here; nothing is defaulted and no other option is accepted.
    /// </summary>
    public static OwnerActivityNpiResearchInterpretation Create(
        string baseMethodologyDigest,
        string activityArabicVerificationDigest,
        string activityOptionMatrixDigest,
        string parentInterpretationDigest,
        IReadOnlyDictionary<string, string?> selections,
        int interpretationVersion)
    {
        ArgumentNullException.ThrowIfNull(selections);

        if (interpretationVersion < 1)
        {
            throw new DomainValidationException(nameof(interpretationVersion), "must be 1 or greater.");
        }

        if (selections.Keys.Any(k => !Selections.ContainsKey(k)))
        {
            throw new DomainValidationException(nameof(selections), "only RA-Q1 and RA-Q2 may be selected.");
        }

        foreach (var (question, option) in Selections)
        {
            if (!selections.TryGetValue(question, out var chosen) || string.IsNullOrWhiteSpace(chosen))
            {
                throw new DomainRuleViolationException(
                    "OwnerActivityNpi.SelectionMissing",
                    $"{question} has no selection. There is no default and no first-option fallback.");
            }

            if (!string.Equals(chosen, option, StringComparison.Ordinal))
            {
                throw new DomainRuleViolationException(
                    "OwnerActivityNpi.SelectionNotRepresentable",
                    $"{question} = '{chosen}' is not representable by this interpretation, which implements {option} only.");
            }
        }

        return new OwnerActivityNpiResearchInterpretation(
            ShariahInterpretationQuestion.Digest64(baseMethodologyDigest, nameof(baseMethodologyDigest)),
            ShariahInterpretationQuestion.Digest64(activityArabicVerificationDigest, nameof(activityArabicVerificationDigest)),
            ShariahInterpretationQuestion.Digest64(activityOptionMatrixDigest, nameof(activityOptionMatrixDigest)),
            ShariahInterpretationQuestion.Digest64(parentInterpretationDigest, nameof(parentInterpretationDigest)),
            interpretationVersion);
    }

    /// <summary>
    /// Classifies one revenue source by exact key against the curated table. A source with no entry is
    /// Unclassified; disagreeing entries are a Conflict; an entry from an AI, without a basis, naming no
    /// category, or naming one for a non-category kind is refused.
    /// </summary>
    public static ActivitySourceState Classify(ActivityRevenueLine line, IEnumerable<ActivityTableEntry> table)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(table);

        var entries = table.Where(e => Matches(e, line)).ToList();

        foreach (var entry in entries)
        {
            Validate(entry);
        }

        if (entries.Count == 0)
        {
            return ActivitySourceState.Unclassified;
        }

        if (entries.Select(e => (e.Kind, e.Category)).Distinct().Count() > 1)
        {
            return ActivitySourceState.Conflict;
        }

        return entries[0].Kind switch
        {
            ActivityTableEntryKind.NamedCategory => ActivitySourceState.ProhibitedNamedCategory,
            ActivityTableEntryKind.Mixed => ActivitySourceState.Mixed,
            _ => ActivitySourceState.Unclassified,
        };
    }

    /// <summary>
    /// RA-Q2-A2 structural completeness: the axis reconciles at source precision (supplied by the
    /// reader), every member carries a curated entry, and no member is curated residual or unallocated.
    /// Residual status comes only from the curated entry, never from a label. It says nothing about
    /// whether any member is permissible.
    /// </summary>
    public static bool RevenueBreakdownComplete(bool reconciledAtSourcePrecision, IEnumerable<ActivityRevenueLine> members, IEnumerable<ActivityTableEntry> table)
    {
        var lines = members.ToList();
        var entries = table.ToList();

        return reconciledAtSourcePrecision
            && lines.Count > 0
            && lines.All(line => entries.Any(e => Matches(e, line)))
            && !lines.Any(line => entries.Any(e => Matches(e, line) && e.Kind == ActivityTableEntryKind.ResidualOrUnallocated));
    }

    /// <summary>The activity-family state for one issuer and period. Never an explicit zero.</summary>
    public static ActivityFamilyState Family(bool reconciledAtSourcePrecision, IReadOnlyList<ActivityRevenueLine> members, IReadOnlyList<ActivityTableEntry> table)
    {
        var states = members.Select(m => (Line: m, State: Classify(m, table))).ToList();

        if (states.Any(s => s.State == ActivitySourceState.Conflict))
        {
            return ActivityFamilyState.Conflict;
        }

        if (states.Any(s => s.State == ActivitySourceState.ProhibitedNamedCategory))
        {
            return ActivityFamilyState.KnownPositiveProhibitedActivityRevenue;
        }

        if (states.Any(s => s.State == ActivitySourceState.Mixed))
        {
            return ActivityFamilyState.MixedActivityRevenueUnallocatable;
        }

        if (members.Any(m => !table.Any(e => Matches(e, m))))
        {
            return ActivityFamilyState.ActivityClassificationIncomplete;
        }

        return RevenueBreakdownComplete(reconciledAtSourcePrecision, members, table)
            ? ActivityFamilyState.NoNamedProhibitedActivityEvidenceButResidualUnknown
            : ActivityFamilyState.RevenueBreakdownIncomplete;
    }

    /// <summary>
    /// The named prohibited activity amounts, by category, for one issuer and period: explicit source
    /// amounts of members classified ProhibitedNamedCategory, in the line's own currency. Mixed and
    /// unclassified members contribute nothing - neither whole nor zero is asserted for them.
    /// </summary>
    public static IReadOnlyDictionary<NamedProhibitedActivity, decimal> NamedAmounts(IReadOnlyList<ActivityRevenueLine> members, IReadOnlyList<ActivityTableEntry> table)
    {
        var amounts = new SortedDictionary<NamedProhibitedActivity, decimal>();

        foreach (var member in members.Where(m => Classify(m, table) == ActivitySourceState.ProhibitedNamedCategory))
        {
            var category = table.First(e => Matches(e, member)).Category;
            amounts[category] = amounts.TryGetValue(category, out var sum) ? sum + member.Amount : member.Amount;
        }

        return amounts;
    }

    /// <summary>
    /// Interest de-duplication. Riba named in 2/1 and 3/4/1 is the same economic source as the NPI-INTEREST
    /// family, whose lower bound is never summed. A riba-attributed activity amount and the interest lower
    /// bound are two lower bounds of overlapping amounts, so they contribute once: the larger of the two.
    /// Liquor and swine are separate sources and are added.
    /// </summary>
    public static ActivityNumeratorContribution Contribution(decimal? interestLowerBound, IReadOnlyDictionary<NamedProhibitedActivity, decimal> named)
    {
        ArgumentNullException.ThrowIfNull(named);

        var riba = named.TryGetValue(NamedProhibitedActivity.Riba, out var r) ? r : 0m;

        return new ActivityNumeratorContribution(
            Math.Max(interestLowerBound ?? 0m, riba),
            named.TryGetValue(NamedProhibitedActivity.LiquorManufacture, out var l) ? l : 0m,
            named.TryGetValue(NamedProhibitedActivity.Swine, out var s) ? s : 0m);
    }

    /// <summary>The OwnerActivityNpiResearchInterpretationDigest. No machine, path or timestamp.</summary>
    public string Digest() => SemanticDigest.Of("shar-review-npi-b-r-owner-activity-npi-research@1", Canonical());

    private List<string> Canonical() =>
    [
        $"methodologyDigest={BaseMethodologyDigest}",
        $"activityArabicVerification={ActivityArabicVerificationDigest}",
        $"activityOptionMatrix={ActivityOptionMatrixDigest}",
        $"parentInterpretation={ParentInterpretationDigest}",
        $"version={InterpretationVersion}",
        .. Selections.Select(kv => $"selection|{kv.Key}={kv.Value}"),
        .. NamedCategories.Select(c => $"namedCategory={c}"),
        $"authority={AuthorityType}",
        $"classificationAuthority={ClassificationAuthority}",
        $"permissibleClassificationPossible={PermissibleClassificationPossible}",
        $"raQ4Executable={RaQ4Executable}",
        $"explicitZeroActivityResidualPossible={ExplicitZeroActivityResidualPossible}",
        $"activityFamilyComplete={ActivityFamilyComplete}",
        "interestDeduplication=riba-and-interest-once-max",
        $"executionAuthorized={ExecutionAuthorized}",
        $"paperTradingAuthorized={PaperTradingAuthorized}",
        $"liveTradingAuthorized={LiveTradingAuthorized}",
        $"externalReviewRequired={ExternalQualifiedReviewRequiredForExecution}",
        $"disclaimer={Disclaimer}",
        .. ForbiddenActivities.Select(a => $"forbidden={a}"),
    ];

    private static bool Matches(ActivityTableEntry entry, ActivityRevenueLine line) =>
        string.Equals(entry.Issuer, line.Issuer, StringComparison.Ordinal)
        && string.Equals(entry.Axis, line.Axis, StringComparison.Ordinal)
        && string.Equals(entry.Member, line.Member, StringComparison.Ordinal)
        && entry.PeriodEnd == line.PeriodEnd;

    private static void Validate(ActivityTableEntry entry)
    {
        if (entry.Curator != ActivityTableCurator.ProjectOwnerResearchCuration)
        {
            throw new DomainRuleViolationException(
                "OwnerActivityNpi.CuratorNotPermitted",
                $"An entry curated by '{entry.Curator}' is not authority. Only a human owner research curation is.");
        }

        if (string.IsNullOrWhiteSpace(entry.Basis))
        {
            throw new DomainRuleViolationException("OwnerActivityNpi.BasisMissing", "Every curated entry states its basis.");
        }

        var namesCategory = entry.Category != NamedProhibitedActivity.None;

        if (entry.Kind == ActivityTableEntryKind.NotStated
            || (entry.Kind == ActivityTableEntryKind.NamedCategory) != namesCategory
            || (namesCategory && !NamedCategories.Contains(entry.Category)))
        {
            throw new DomainRuleViolationException(
                "OwnerActivityNpi.EntryMalformed",
                "A NamedCategory entry names exactly one of the named categories; no other kind names one.");
        }
    }
}
