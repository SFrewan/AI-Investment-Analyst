using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// Whether one breach × document pair carries a candidate explanation of one classification, and if not, why not.
/// Exactly one value per classification.
/// </summary>
/// <remarks>
/// Interpretation metadata, never a breach state. <see cref="BreachEvidenceState"/> stays S1-S4 and nothing here
/// feeds Gate 6.
/// </remarks>
public enum CandidateExplanationStatus
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>
    /// Item 1.03 states the classification, and that item's admissible dates all lie inside the breach interval.
    /// A candidate for a human reading the evidence; not a cause, and not a change to any breach.
    /// </summary>
    CandidateExplanation = 1,

    /// <summary>The document did not bind to exactly one company by CIK.</summary>
    CompanyNotBound = 2,

    /// <summary>No item of the document states the classification.</summary>
    NoAdmissibleStatement = 3,

    /// <summary>
    /// The classification is stated only outside Item 1.03. The phrase rules carry no modality, so there it is evidence
    /// only (F8.2 §5.1).
    /// </summary>
    StatementOutsideAdmissibleItem = 4,

    /// <summary>The document holds more than one Item 1.03 section and they state different things. None is chosen.</summary>
    ConflictingAdmissibleItems = 5,

    /// <summary>Item 1.03 states several distinct "On <em>date</em>" dates, so no event date exists and none is chosen.</summary>
    SeveralStatedDates = 6,

    /// <summary>Item 1.03 states no admissible date. Filing, report and acceptance dates never substitute.</summary>
    NoAdmissibleDate = 7,

    /// <summary>Item 1.03's admissible dates all lie outside the breach interval. Evidence for that breach only.</summary>
    OutsideInterval = 8,

    /// <summary>Item 1.03's admissible dates fall both inside and outside the interval.</summary>
    AmbiguousDates = 9,
}

/// <summary>
/// One classification of one breach × filing document under the F8.2 candidate-explanation contract.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Company level only.</strong> The two admissible classifications are issuer events (F6v §9). The result names
/// the company binding and nothing about any security, listing or corporate action, and it creates none.
/// </para>
/// <para>
/// <strong>Evidence references are the document's own facts</strong> - the statement lines for this classification and,
/// when Item 1.03 carries it, that item's date lines - so a reader can find exactly what the classification rests on in
/// the landed fact set.
/// </para>
/// </remarks>
public sealed record CandidateExplanationClassification
{
    internal CandidateExplanationClassification(
        BreachReference breach,
        FilingDocumentEvidence evidence,
        CompanyLinkResult companyLink,
        StatementClassification classification,
        string? itemCode,
        TemporalLinkResult? temporal,
        CandidateExplanationStatus status,
        IReadOnlyList<FilingFact> factReferences)
    {
        BreachId = breach.Id;
        Document = evidence.Key;
        DocumentHash = evidence.DocumentHash;
        FactSetDigest = evidence.FactSetDigest;
        ParserId = evidence.ParserId;
        CompanyLink = companyLink;
        Classification = classification;
        ItemCode = itemCode;
        Temporal = temporal;
        Status = status;
        FactReferences = factReferences;
    }

    public ContentHash BreachId { get; }

    public FilingDocumentKey Document { get; }

    public ContentHash DocumentHash { get; }

    public ContentHash FactSetDigest { get; }

    public string ParserId { get; }

    public CompanyLinkResult CompanyLink { get; }

    /// <summary>One of <see cref="CandidateExplanationClassifier.AdmissibleClassifications"/>.</summary>
    public StatementClassification Classification { get; }

    /// <summary><c>1.03</c> when Item 1.03 states the classification; otherwise absent.</summary>
    public string? ItemCode { get; }

    /// <summary>The comparison of Item 1.03's admissible dates with the breach interval, when one was made.</summary>
    public TemporalLinkResult? Temporal { get; }

    public CandidateExplanationStatus Status { get; }

    public IReadOnlyList<FilingFact> FactReferences { get; }

    public bool IsCandidateExplanation => Status == CandidateExplanationStatus.CandidateExplanation;

    /// <summary>The text a recomputation must reproduce byte-for-byte. Carries no breach state.</summary>
    public string CanonicalOutput =>
        string.Join(
            '\n',
            new[]
            {
                CandidateExplanationClassifier.RuleId + "@" + CandidateExplanationClassifier.RuleVersion,
                "decision=" + CandidateExplanationClassifier.DecisionDigest,
                "vocabulary=" + CandidateExplanationClassifier.VocabularyId,
                "contract=" + GateSixResolutionContract.Digest,
                "parser=" + ParserId,
                "breach=" + BreachId.Value,
                "document=" + Document.Identifier,
                "document-sha256=" + DocumentHash.Value,
                "fact-set-digest=" + FactSetDigest.Value,
                "company=" + (CompanyLink.IsResolved ? "bound:" + CompanyLink.CompanyId : "not-bound:" + CompanyLink.Failure),
                "classification=" + Classification,
                "item=" + (ItemCode ?? string.Empty),
                "temporal=" + (Temporal?.Correspondence.ToString() ?? string.Empty),
                "temporal-dates=" + (Temporal is null
                    ? string.Empty
                    : string.Join(',', Temporal.DatesUsed.Select(d => d.Role + ":" + CanonicalDate.Text(d.Date)))),
            }
            .Concat(FactReferences.Select(f => "fact=" + f.CanonicalLine.Replace('\t', '|')))
            .Append("status=" + Status));
}

/// <summary>Every classification of a set of breaches and documents, and the documents refused as conflicting.</summary>
/// <param name="Classifications">Ordered by breach id, document identifier, then classification.</param>
/// <param name="ConflictingDocuments">
/// Document identities supplied more than once with different bytes, facts or company binding. Nothing is classified
/// for them, whatever the order they arrived in.
/// </param>
public sealed record CandidateExplanationSet(
    IReadOnlyList<CandidateExplanationClassification> Classifications,
    IReadOnlyList<FilingDocumentKey> ConflictingDocuments);

/// <summary>
/// The F8.2 candidate-explanation rule: a closed, deterministic reading of parsed filing evidence against a breach.
/// Pure; records nothing; changes no breach.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Closed vocabulary.</strong> Only <see cref="StatementClassification.BankruptcyPetition"/> and
/// <see cref="StatementClassification.CessationOfOperations"/>, and only where Item 1.03 - "Bankruptcy or Receivership" -
/// states them. The parser's phrase rules run in every item and record no modality, negation or subject, so the same
/// phrase in a loan's default terms under Item 1.01, 2.03 or 2.04 is evidence and never a candidate. Every other
/// statement and item stays evidence only.
/// </para>
/// <para>
/// <strong>No date precedence.</strong> Item 1.03's own event date and effective dates are compared through
/// <see cref="TemporalLinkEvaluator"/> exactly as S4 compares them. Nothing falls back to the filing, report or
/// acceptance date; nothing is read from Item 9.01 or another item; and an item stating several "On" dates has no event
/// date, so it is refused rather than given one.
/// </para>
/// <para>
/// <strong>Never first-wins.</strong> Identical repetitions collapse. Two different Item 1.03 sections in one document,
/// or one document identity supplied with different evidence, are reported as conflicts.
/// </para>
/// <para>
/// <strong>Downstream of Gate 6 and nothing more.</strong> A candidate explanation is not S5a, S5b or S6, clears no
/// breach and says nothing about trading, listing or price.
/// </para>
/// </remarks>
public static class CandidateExplanationClassifier
{
    public const string RuleId = "gate6.candidate-explanation";

    public const string RuleVersion = "1";

    public const string VocabularyId = "gate6.candidate-explanation-vocabulary@1";

    /// <summary>
    /// SHA-256 of the owner-accepted F8.2 canonical decision record
    /// (<c>artifacts/verify/stage-f8.2-candidate-explanation-contract-decision-reverification.md</c> §19).
    /// </summary>
    public const string DecisionDigest = "2e619f3620fa6b00f4c1206ed0c2f9266a776acbe16bea0631b6da01d20167ae";

    /// <summary>The only item whose statements can be candidate explanations.</summary>
    public const string AdmissibleItemCode = "1.03";

    /// <summary>The closed admissible classifications, in enum order.</summary>
    public static IReadOnlyList<StatementClassification> AdmissibleClassifications { get; } =
        new[] { StatementClassification.CessationOfOperations, StatementClassification.BankruptcyPetition }.AsReadOnly();

    /// <summary>Both admissible classifications of one breach against one document of the same issuer.</summary>
    public static IReadOnlyList<CandidateExplanationClassification> Classify(
        BreachReference breach,
        FilingDocumentEvidence evidence,
        CompanyLinkResult companyLink)
    {
        ArgumentNullException.ThrowIfNull(breach);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(companyLink);

        if (!string.Equals(breach.Cik, evidence.Key.Cik, StringComparison.Ordinal))
        {
            throw new ArgumentException("A breach is classified only against documents of its own issuer.", nameof(evidence));
        }

        return AdmissibleClassifications
            .Select(classification => ClassifyOne(breach, evidence, companyLink, classification))
            .ToList()
            .AsReadOnly();
    }

    /// <summary>
    /// Every breach against every document of its issuer. The answer does not depend on input order or on identical
    /// repetitions of a breach or a document.
    /// </summary>
    public static CandidateExplanationSet Classify(
        IEnumerable<BreachReference> breaches,
        IEnumerable<(FilingDocumentEvidence Evidence, CompanyLinkResult CompanyLink)> documents)
    {
        ArgumentNullException.ThrowIfNull(breaches);
        ArgumentNullException.ThrowIfNull(documents);

        // A breach id fixes the CIK and the interval, the only breach values this rule reads; the vendor series key is
        // provenance outside the id, so repetitions differing only there are one breach.
        var byBreach = breaches
            .GroupBy(b => b.Id.Value, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(b => b.SeriesKey, StringComparer.Ordinal).First())
            .ToList();

        var byDocument = documents
            .GroupBy(d => d.Evidence.Key.Identifier, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var conflicting = byDocument
            .Where(g => g.Select(d => (d.Evidence.DocumentHash.Value, d.Evidence.FactSetDigest.Value, d.CompanyLink)).Distinct().Count() > 1)
            .Select(g => g.First().Evidence.Key)
            .ToList();

        var usable = byDocument
            .Where(g => !conflicting.Any(c => string.Equals(c.Identifier, g.Key, StringComparison.Ordinal)))
            .Select(g => g.First())
            .ToList();

        var classifications = byBreach
            .SelectMany(breach => usable
                .Where(d => string.Equals(d.Evidence.Key.Cik, breach.Cik, StringComparison.Ordinal))
                .SelectMany(d => Classify(breach, d.Evidence, d.CompanyLink)))
            .ToList()
            .AsReadOnly();

        return new CandidateExplanationSet(classifications, conflicting.AsReadOnly());
    }

    private static CandidateExplanationClassification ClassifyOne(
        BreachReference breach,
        FilingDocumentEvidence evidence,
        CompanyLinkResult companyLink,
        StatementClassification classification)
    {
        var stating = evidence.Items.Where(i => i.Statements.Any(s => s.Classification == classification)).ToList();
        var admissibleSections = evidence.Items.Where(IsAdmissibleItem).ToList();
        var inAdmissibleItem = stating.Any(IsAdmissibleItem);

        var references = evidence.Facts
            .Where(f => IsStatementFact(f, classification) || (inAdmissibleItem && IsAdmissibleItemDateFact(f)))
            .ToList()
            .AsReadOnly();

        CandidateExplanationClassification Result(CandidateExplanationStatus status, TemporalLinkResult? temporal = null) =>
            new(breach, evidence, companyLink, classification, inAdmissibleItem ? AdmissibleItemCode : null, temporal, status, references);

        if (!companyLink.IsResolved)
        {
            return Result(CandidateExplanationStatus.CompanyNotBound);
        }

        if (stating.Count == 0)
        {
            return Result(CandidateExplanationStatus.NoAdmissibleStatement);
        }

        if (!inAdmissibleItem)
        {
            return Result(CandidateExplanationStatus.StatementOutsideAdmissibleItem);
        }

        // Fact attributes are keyed by item number, so two different 1.03 sections would state two sets of dates for one
        // item. Identical repetitions are one section; different ones are refused rather than one of them chosen.
        if (admissibleSections.Select(SectionContent).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return Result(CandidateExplanationStatus.ConflictingAdmissibleItems);
        }

        var item = admissibleSections[0];

        if (GateSixTemporalAdmissibility.Of(item) != TemporalAdmissibility.Admissible)
        {
            return Result(CandidateExplanationStatus.NoAdmissibleDate);
        }

        if (item.EventDate is null && item.StatedDates.Distinct().Count() > 1)
        {
            return Result(CandidateExplanationStatus.SeveralStatedDates);
        }

        var temporal = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.BreachCorrespondence,
            breach.Interval,
            TemporalEvidence.Of(evidence.Filing, item));

        var status = temporal.Correspondence switch
        {
            TemporalCorrespondence.InsideInterval => CandidateExplanationStatus.CandidateExplanation,
            TemporalCorrespondence.OutsideInterval => CandidateExplanationStatus.OutsideInterval,
            TemporalCorrespondence.Ambiguous => CandidateExplanationStatus.AmbiguousDates,
            _ => CandidateExplanationStatus.NoAdmissibleDate,
        };

        return Result(status, temporal);
    }

    private static bool IsAdmissibleItem(ItemEvidence item) =>
        string.Equals(item.Code, AdmissibleItemCode, StringComparison.Ordinal)
        && item.Category == FilingItemCategory.BankruptcyOrReceivership;

    private static bool IsStatementFact(FilingFact fact, StatementClassification classification) =>
        fact.Attribute.StartsWith("filing-document.item.", StringComparison.Ordinal)
        && fact.Attribute.EndsWith(".statement", StringComparison.Ordinal)
        && fact.Value.StartsWith(classification + "|", StringComparison.Ordinal);

    private static bool IsAdmissibleItemDateFact(FilingFact fact) =>
        fact.Attribute is "filing-document.item.1.03.event-date"
            or "filing-document.item.1.03.stated-date"
            or "filing-document.item.1.03.effective-date";

    /// <summary>What a section states, as the fact set records it: dates and statement rules, never excerpts.</summary>
    private static string SectionContent(ItemEvidence item) =>
        string.Join(
            '\n',
            item.Code,
            item.Category.ToString(),
            item.EventDate is { } eventDate ? CanonicalDate.Text(eventDate) : string.Empty,
            string.Join(',', item.StatedDates.Distinct().Order().Select(CanonicalDate.Text)),
            string.Join(',', item.EffectiveDates.Select(e => CanonicalDate.Text(e.Date) + "|" + e.Qualifier).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
            string.Join(',', item.Statements.Select(s => s.Classification + "|" + s.RuleId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
}
