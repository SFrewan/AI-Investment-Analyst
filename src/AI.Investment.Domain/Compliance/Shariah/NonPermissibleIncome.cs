namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// The evidence state of one income amount under the sealed research methodology. These are
/// states of evidence, not religious judgments made by software.
/// </summary>
public enum IncomeEvidenceClass
{
    /// <summary>Not classified. The zero value, and never counted.</summary>
    NotClassified = 0,

    /// <summary>A category an authority has classified as permissible income.</summary>
    ExplicitlyIdentifiedPermissibleIncome = 1,

    /// <summary>A category an authority has classified as non-permissible income.</summary>
    ExplicitlyIdentifiedNonPermissibleIncome = 2,

    /// <summary>One amount combining income of different classes that cannot be separated.</summary>
    MixedIncome = 3,

    /// <summary>Income no authority has classified.</summary>
    UnclassifiedIncome = 4,

    /// <summary>An accounting concept that may bear on the question; accounting evidence, not a classification.</summary>
    AccountingCandidateOnly = 5,

    /// <summary>The disclosure does not state enough to classify or quantify the amount.</summary>
    InsufficientDisclosure = 6,

    /// <summary>Disclosures of equal authority disagree.</summary>
    ConflictingDisclosure = 7,
}

/// <summary>
/// Where a classification may come from. There is deliberately no member for software, a model
/// or an AI system: no such output can ever become the authority for an income class.
/// </summary>
public enum ClassificationAuthorityKind
{
    /// <summary>No authority. The zero value; anything carrying it is never counted.</summary>
    None = 0,

    /// <summary>Exact language of the sealed methodology.</summary>
    SealedMethodologyLanguage = 1,

    /// <summary>An already-sealed, versioned owner research interpretation that classifies mechanically.</summary>
    SealedOwnerResearchInterpretation = 2,

    /// <summary>A ruling of a qualified external Shariah authority, supplied as a sealed artifact.</summary>
    ExternalQualifiedShariahRuling = 3,
}

/// <summary>A classification authority reference, bound by digest.</summary>
public sealed record ClassificationAuthority(ClassificationAuthorityKind Kind, string Reference, string Digest)
{
    /// <summary>True only for one of the three admissible kinds with a reference and a digest.</summary>
    public bool IsAdmissible => Kind is ClassificationAuthorityKind.SealedMethodologyLanguage
            or ClassificationAuthorityKind.SealedOwnerResearchInterpretation
            or ClassificationAuthorityKind.ExternalQualifiedShariahRuling
        && !string.IsNullOrWhiteSpace(Reference)
        && !string.IsNullOrWhiteSpace(Digest);
}

/// <summary>One income category and the class an authority assigns it.</summary>
public sealed record NpiCategoryRule(string CategoryKey, IncomeEvidenceClass Class, ClassificationAuthority Authority);

/// <summary>
/// What the numerator of clause 3/4/4 is, as far as sealed authority establishes it.
/// </summary>
/// <param name="Categories">The classified categories.</param>
/// <param name="CategoryUniverseClosed">
/// True only when an authority establishes that the categories listed are every category that can
/// contribute. Without it no sum of discovered categories can be complete.
/// </param>
/// <param name="UniverseAuthority">The authority that closes the universe, if any.</param>
/// <param name="NettingRuleAuthority">The authority for offsetting losses against income, if any.</param>
/// <param name="Status">A plain statement of where the definition stands.</param>
public sealed record NonPermissibleIncomeDefinition(
    IReadOnlyList<NpiCategoryRule> Categories,
    bool CategoryUniverseClosed,
    ClassificationAuthority? UniverseAuthority,
    ClassificationAuthority? NettingRuleAuthority,
    string Status)
{
    /// <summary>
    /// The definition the sealed sources support today: no category is classified, the universe is
    /// open, and no netting rule exists.
    /// </summary>
    /// <remarks>
    /// Clause 3/4/4 names income "generated from a prohibited component … by a prohibited activity,
    /// by ownership of a prohibited asset, or in some other way". It classifies no accounting
    /// category, and its universe is open by its own words. No owner interpretation classifies income
    /// either. So nothing is accepted, and the numerator cannot be complete.
    /// </remarks>
    public static NonPermissibleIncomeDefinition SealedToday { get; } = new(
        [], false, null, null, "NonPermissibleIncomeSemanticReviewRequired");

    /// <summary>True only if every rule and the universe itself trace to admissible authority.</summary>
    public bool IsExecutable => CategoryUniverseClosed
        && UniverseAuthority is { IsAdmissible: true }
        && Categories.All(c => c.Authority.IsAdmissible);
}

/// <summary>How an evidence amount came to exist.</summary>
public enum NpiProvenance
{
    /// <summary>Not stated. The zero value.</summary>
    None = 0,

    /// <summary>Stated by the filer as an amount.</summary>
    DirectReported = 1,

    /// <summary>Calculated from reported amounts under a sealed rule.</summary>
    Calculated = 2,
}

/// <summary>One piece of income evidence, with everything that decides whether it may be used.</summary>
public sealed record NonPermissibleIncomeEvidence(
    string CompanyReference,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateTime PublishedAtUtc,
    string CategoryKey,
    decimal? Amount,
    string? Currency,
    string SourceDigest,
    IncomeEvidenceClass Class,
    ClassificationAuthority? Authority,
    NpiProvenance Provenance,
    bool IsAggregateOfWholeNumerator);

/// <summary>Why the numerator is or is not established at a cutoff.</summary>
public enum NpiNumeratorStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Every category of a closed universe is covered, or an authoritative aggregate states the whole.</summary>
    Complete = 1,

    /// <summary>An authoritative statement that the whole numerator is zero.</summary>
    ExplicitZeroNonPermissibleIncome = 2,

    /// <summary>The definition is not executable: no sealed authority closes the category universe.</summary>
    SemanticReviewRequired = 3,

    /// <summary>Some categories are known, others could exist.</summary>
    IncompleteCategoryUniverse = 4,

    /// <summary>No non-permissible income evidence. Never zero.</summary>
    NoNonPermissibleIncomeEvidence = 5,

    /// <summary>An amount mixes classes that cannot be separated.</summary>
    MixedIncomeUnresolved = 6,

    /// <summary>A negative amount would need a netting rule no authority states.</summary>
    NettingUndefined = 7,

    /// <summary>Equal-authority disclosures disagree.</summary>
    ConflictingDisclosure = 8,

    /// <summary>Evidence exists, none published by the cutoff.</summary>
    NotYetPublished = 9,
}

/// <summary>The numerator at a cutoff.</summary>
public sealed record NpiNumerator(NpiNumeratorStatus Status, decimal? Amount, string? Currency, DateOnly? PeriodEnd, string Reason)
{
    /// <summary>True only when an amount is established.</summary>
    public bool IsEstablished => Status is NpiNumeratorStatus.Complete or NpiNumeratorStatus.ExplicitZeroNonPermissibleIncome;
}

/// <summary>
/// Establishes the clause 3/4/4 numerator from classified evidence, failing closed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Absence is never zero.</strong> A company that discloses no prohibited income has
/// told us nothing about it; only an authoritative statement that the whole numerator is zero is
/// zero. <strong>Nothing is counted without authority</strong>, and the only authorities are the
/// sealed methodology, a sealed owner interpretation, or a supplied qualified ruling - never a model.
/// </para>
/// <para>
/// <strong>Nothing is completed by summing what was found.</strong> Without an authority closing
/// the category universe, a sum of discovered categories is incomplete. A mixed line is not taken
/// whole "to be conservative", and a loss is not netted without a stated netting rule.
/// </para>
/// </remarks>
public static class NonPermissibleIncomeNumerator
{
    /// <summary>The evaluator identity.</summary>
    public const string EvaluatorId = "research.shariah.non-permissible-income-numerator@1";

    /// <summary>Evaluates the numerator for the latest knowable period at a cutoff.</summary>
    public static NpiNumerator Evaluate(
        NonPermissibleIncomeDefinition definition, IReadOnlyList<NonPermissibleIncomeEvidence> evidence, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(evidence);

        if (!definition.IsExecutable)
        {
            return new NpiNumerator(NpiNumeratorStatus.SemanticReviewRequired, null, null, null,
                "no sealed authority classifies the income categories or closes their universe: " + definition.Status);
        }

        var knowable = evidence.Where(e => e.PublishedAtUtc <= cutoffUtc).ToList();

        if (knowable.Count == 0)
        {
            return evidence.Count == 0
                ? new NpiNumerator(NpiNumeratorStatus.NoNonPermissibleIncomeEvidence, null, null, null,
                    "no evidence; absence is not zero")
                : new NpiNumerator(NpiNumeratorStatus.NotYetPublished, null, null, null,
                    "evidence exists but none was published by the cutoff");
        }

        // The latest knowable period; a restatement is the newest publication for that period.
        var period = knowable.Max(e => e.PeriodEnd);
        var inPeriod = knowable.Where(e => e.PeriodEnd == period).ToList();
        var newest = inPeriod.Max(e => DateOnly.FromDateTime(e.PublishedAtUtc));
        var state = inPeriod.Where(e => DateOnly.FromDateTime(e.PublishedAtUtc) == newest).ToList();

        // Only evidence carrying an admissible authority is classification; the rest is candidate evidence.
        var classified = state.Where(e => e.Authority is { IsAdmissible: true }).ToList();

        if (classified.Any(e => e.Class == IncomeEvidenceClass.MixedIncome))
        {
            return new NpiNumerator(NpiNumeratorStatus.MixedIncomeUnresolved, null, null, period,
                "a mixed amount cannot be separated, and is never taken whole");
        }

        if (classified.Any(e => e.Class == IncomeEvidenceClass.ConflictingDisclosure))
        {
            return new NpiNumerator(NpiNumeratorStatus.ConflictingDisclosure, null, null, period, "disclosures disagree");
        }

        var prohibited = classified.Where(e => e.Class == IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome).ToList();

        if (prohibited.Any(e => e.Amount < 0m) && definition.NettingRuleAuthority is not { IsAdmissible: true })
        {
            return new NpiNumerator(NpiNumeratorStatus.NettingUndefined, null, null, period,
                "a negative amount would need a netting rule no authority states");
        }

        if (prohibited.Select(e => e.Currency).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return new NpiNumerator(NpiNumeratorStatus.ConflictingDisclosure, null, null, period,
                "prohibited income is stated in more than one currency; nothing is converted");
        }

        var aggregate = prohibited.Where(e => e.IsAggregateOfWholeNumerator && e.Amount is not null).ToList();

        if (aggregate.Count > 0)
        {
            if (aggregate.Select(e => e.Amount).Distinct().Count() > 1)
            {
                return new NpiNumerator(NpiNumeratorStatus.ConflictingDisclosure, null, null, period, "two aggregates disagree");
            }

            var whole = aggregate[0];

            return whole.Amount == 0m
                ? new NpiNumerator(NpiNumeratorStatus.ExplicitZeroNonPermissibleIncome, 0m, whole.Currency, period,
                    "an authoritative aggregate states the whole numerator is zero")
                : new NpiNumerator(NpiNumeratorStatus.Complete, whole.Amount, whole.Currency, period,
                    "an authoritative aggregate states the whole numerator");
        }

        var required = definition.Categories
            .Where(c => c.Class == IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome)
            .Select(c => c.CategoryKey).ToHashSet(StringComparer.Ordinal);
        var covered = prohibited.Where(e => e.Amount is not null).Select(e => e.CategoryKey).ToHashSet(StringComparer.Ordinal);

        if (required.Count == 0 || !required.IsSubsetOf(covered))
        {
            return prohibited.Count == 0
                ? new NpiNumerator(NpiNumeratorStatus.NoNonPermissibleIncomeEvidence, null, null, period,
                    "no classified prohibited income evidence for the period; absence is not zero")
                : new NpiNumerator(NpiNumeratorStatus.IncompleteCategoryUniverse, null, null, period,
                    "some prohibited categories are stated, others are not");
        }

        var sum = prohibited.Where(e => required.Contains(e.CategoryKey)).Sum(e => e.Amount!.Value);

        return new NpiNumerator(NpiNumeratorStatus.Complete, sum, prohibited[0].Currency, period,
            "every category of a closed universe is stated");
    }
}

/// <summary>The outcome of the research implementation of clause 3/4/4.</summary>
public enum RuleThreeFourFourOutcome
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Satisfied on this evidence under this research implementation. Not a verdict.</summary>
    Pass = 1,

    /// <summary>Not satisfied on this evidence.</summary>
    Fail = 2,

    /// <summary>The numerator is not established.</summary>
    NumeratorNotEstablished = 3,

    /// <summary>The denominator is not established.</summary>
    DenominatorNotEstablished = 4,

    /// <summary>The denominator is zero or below.</summary>
    DenominatorNotPositive = 5,

    /// <summary>Numerator and denominator currencies differ; nothing is converted.</summary>
    FxRequired = 6,
}

/// <summary>One evaluation of clause 3/4/4.</summary>
public sealed record RuleThreeFourFourResult(RuleThreeFourFourOutcome Outcome, decimal? Ratio, string Reason)
{
    /// <summary>Evaluates the sealed comparison; refuses unless both sides are established.</summary>
    public static RuleThreeFourFourResult Evaluate(
        NpiNumerator numerator, decimal? denominator, string? denominatorCurrency, decimal threshold,
        ThresholdComparison comparison, int scale)
    {
        ArgumentNullException.ThrowIfNull(numerator);

        if (comparison == ThresholdComparison.Unjudged)
        {
            throw new ArgumentOutOfRangeException(nameof(comparison), "the sealed comparison is not stated");
        }

        if (!numerator.IsEstablished)
        {
            return new RuleThreeFourFourResult(RuleThreeFourFourOutcome.NumeratorNotEstablished, null, numerator.Status.ToString());
        }

        if (denominator is not { } d)
        {
            return new RuleThreeFourFourResult(RuleThreeFourFourOutcome.DenominatorNotEstablished, null, "no denominator");
        }

        if (d <= 0m)
        {
            return new RuleThreeFourFourResult(RuleThreeFourFourOutcome.DenominatorNotPositive, null, "denominator not positive");
        }

        if (!string.Equals(numerator.Currency, denominatorCurrency, StringComparison.Ordinal))
        {
            return new RuleThreeFourFourResult(RuleThreeFourFourOutcome.FxRequired, null, "currencies differ");
        }

        var ratio = Math.Round(numerator.Amount!.Value / d, scale, MidpointRounding.ToEven);

        var passes = comparison switch
        {
            ThresholdComparison.StrictlyBelow => ratio < threshold,
            ThresholdComparison.AtOrBelow => ratio <= threshold,
            ThresholdComparison.StrictlyAbove => ratio > threshold,
            _ => ratio >= threshold,
        };

        return new RuleThreeFourFourResult(passes ? RuleThreeFourFourOutcome.Pass : RuleThreeFourFourOutcome.Fail,
            ratio, "sealed comparison " + comparison);
    }
}

/// <summary>One income amount for one fiscal period, as published.</summary>
public sealed record IncomePeriodPoint(DateOnly PeriodEnd, DateTime PublishedAtUtc, decimal Amount, string Currency, string Accession);

/// <summary>Why a denominator was or was not selected.</summary>
public enum IncomeDenominatorStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>The latest knowable period's amount was selected.</summary>
    Selected = 1,

    /// <summary>No evidence of any period.</summary>
    NoEvidence = 2,

    /// <summary>Evidence exists, none published by the cutoff.</summary>
    NotYetPublished = 3,

    /// <summary>Equal-authority amounts for the latest period disagree.</summary>
    ConflictingFacts = 4,

    /// <summary>The latest period's amount is zero or below.</summary>
    NotPositive = 5,
}

/// <summary>The denominator at a cutoff.</summary>
public sealed record IncomeDenominator(IncomeDenominatorStatus Status, IncomePeriodPoint? Point, string Reason);

/// <summary>
/// <c>LatestKnowablePeriod</c> for an income amount: the latest fiscal period published by the
/// cutoff, the newest publication of it winning a restatement, and nothing projected backward.
/// </summary>
public static class LatestKnowableIncomePeriod
{
    /// <summary>The selector identity.</summary>
    public const string SelectorId = "research.shariah.latest-knowable-income-period@1";

    /// <summary>Selects the denominator at a cutoff.</summary>
    public static IncomeDenominator Select(IReadOnlyList<IncomePeriodPoint> points, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count == 0)
        {
            return new IncomeDenominator(IncomeDenominatorStatus.NoEvidence, null, "no income evidence");
        }

        var knowable = points.Where(p => p.PublishedAtUtc <= cutoffUtc).ToList();

        if (knowable.Count == 0)
        {
            return new IncomeDenominator(IncomeDenominatorStatus.NotYetPublished, null, "none published by the cutoff");
        }

        var period = knowable.Max(p => p.PeriodEnd);
        var atPeriod = knowable.Where(p => p.PeriodEnd == period).ToList();
        var newest = atPeriod.Max(p => DateOnly.FromDateTime(p.PublishedAtUtc));
        var winners = atPeriod.Where(p => DateOnly.FromDateTime(p.PublishedAtUtc) == newest).ToList();

        if (winners.Select(p => (p.Amount, p.Currency)).Distinct().Count() > 1)
        {
            return new IncomeDenominator(IncomeDenominatorStatus.ConflictingFacts, null, "same-day amounts for the latest period disagree");
        }

        var chosen = winners.OrderBy(p => p.Accession, StringComparer.Ordinal).First();

        return chosen.Amount > 0m
            ? new IncomeDenominator(IncomeDenominatorStatus.Selected, chosen, "latest knowable fiscal period")
            : new IncomeDenominator(IncomeDenominatorStatus.NotPositive, chosen, "the latest period's amount is not positive");
    }
}
