using System.Text;
using DomainCik = AI.Investment.Domain.Companies.Cik;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// One Gate-6 breach, named by what it was computed from rather than by any symbol.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The key is content, not a ticker.</strong> <see cref="Id"/> is SHA-256 over the issuer CIK
/// the filing pointers are keyed by, the archived price payload the series was read from, the two
/// session dates, and the inherited threshold and comparison. The vendor series key is kept as
/// <see cref="SeriesKey"/> for a human reading a report, and is outside the id: a symbol that was
/// recycled or renamed cannot change which breach this is.
/// </para>
/// <para>
/// <strong>Not yet a security.</strong> F6v targets a <c>SecurityId</c> subject. None of the six
/// breach members holds a bound security in the evidence database, so the issuer CIK is the subject
/// available today - which is enough for filing lookup and company binding, and never for a
/// security-level state.
/// </para>
/// </remarks>
public sealed record BreachReference
{
    /// <summary>The breach id scheme's header line.</summary>
    public const string IdHeader = "gate6-breach@1";

    public BreachReference(string cik, string seriesKey, ContentHash seriesPayloadHash, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(seriesPayloadHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesKey);

        if (!DomainCik.TryCreate(cik, out var parsed))
        {
            throw new ArgumentException("A breach names its issuer by a ten-digit CIK.", nameof(cik));
        }

        Cik = parsed.Value;
        SeriesKey = seriesKey.Trim();
        SeriesPayloadHash = seriesPayloadHash;
        Interval = new BreachInterval(from, to);
        Id = ContentHash.Compute(Encoding.UTF8.GetBytes(CanonicalText));
    }

    /// <summary>The issuer, ten digits. The key filing pointers are looked up by.</summary>
    public string Cik { get; }

    /// <summary>The vendor series key. Provenance for a reader; never part of <see cref="Id"/>.</summary>
    public string SeriesKey { get; }

    /// <summary>The archived price payload the refused series was read from.</summary>
    public ContentHash SeriesPayloadHash { get; }

    /// <summary>The refused session pair as a closed interval.</summary>
    public BreachInterval Interval { get; }

    /// <summary>Stable identity of this breach.</summary>
    public ContentHash Id { get; }

    /// <summary>The exact text <see cref="Id"/> is computed over.</summary>
    public string CanonicalText =>
        string.Join(
            '\n',
            IdHeader,
            "cik=" + Cik,
            "series-payload-sha256=" + SeriesPayloadHash.Value,
            "from=" + CanonicalDate.Text(Interval.From),
            "to=" + CanonicalDate.Text(Interval.To),
            "unexplained-move-ratio=" + GateSixResolutionContract.UnexplainedMoveRatioCanonical,
            "refusal=strictly-greater-than-ratio");
}

/// <summary>
/// How far a breach-to-evidence link has progressed. F6v S1-S4, and deliberately nothing beyond.
/// </summary>
/// <remarks>
/// <strong>There is no resolved member, and there cannot be one here.</strong> F6v defines resolution as
/// S5a - a bound price-adjusting action that the sealed split-adjustment rule re-evaluates - or S5b with
/// S6, both unavailable. Neither is reachable from filing evidence alone, so this type cannot express
/// either, and a test asserts the absence.
/// </remarks>
public enum BreachEvidenceState
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>S1 - a filing filing's report date lies in the interval. Reachability only.</summary>
    Candidate = 1,

    /// <summary>S2 - the document was read and states an item. Evidence, not a cause.</summary>
    EvidencedEvent = 2,

    /// <summary>S3 at company level - the evidence is bound to exactly one company by CIK.</summary>
    CompanyBound = 3,

    /// <summary>S4 - company-bound, and a stated event or effective date lies in the interval.</summary>
    TemporallyLinked = 4,
}

/// <summary>
/// The association between one breach and one filing (or one item of it), and nothing more.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Breach → evidence → temporal correspondence.</strong> It records which breach, which
/// document, which facts, which item, the company binding and the date comparison - and the state those
/// together reach. It never records that the breach is explained or resolved, because nothing in it can
/// establish either.
/// </para>
/// <para>
/// <strong>Shaped for the existing determination store, and not written to it.</strong>
/// <see cref="RuleId"/>, <see cref="RuleVersion"/>, <see cref="Inputs"/> and <see cref="CanonicalOutput"/>
/// are exactly what <c>Determination.Record</c> takes for a <c>Calculation</c>. This stage records
/// nothing; the shape exists so the stage that does needs no new model.
/// </para>
/// </remarks>
public sealed record BreachEvidenceLink
{
    internal BreachEvidenceLink(
        BreachReference breach,
        FilingDocumentKey document,
        ContentHash? documentHash,
        ContentHash? factSetDigest,
        string? itemCode,
        BreachEvidenceState state,
        CompanyLinkResult? companyLink,
        TemporalLinkResult temporal)
    {
        Breach = breach;
        Document = document;
        DocumentHash = documentHash;
        FactSetDigest = factSetDigest;
        ItemCode = itemCode;
        State = state;
        CompanyLink = companyLink;
        Temporal = temporal;
    }

    public BreachReference Breach { get; }

    public FilingDocumentKey Document { get; }

    /// <summary>Absent for a candidate: no document has been read.</summary>
    public ContentHash? DocumentHash { get; }

    /// <summary>Absent for a candidate.</summary>
    public ContentHash? FactSetDigest { get; }

    /// <summary>The item the correspondence concerns. Absent for a candidate.</summary>
    public string? ItemCode { get; }

    public BreachEvidenceState State { get; }

    /// <summary>Absent for a candidate.</summary>
    public CompanyLinkResult? CompanyLink { get; }

    public TemporalLinkResult Temporal { get; }

    public static string RuleId => GateSixResolutionContract.BreachEvidenceLinkRuleId;

    public static string RuleVersion => GateSixResolutionContract.BreachEvidenceLinkRuleVersion;

    /// <summary>Content hashes, in the order the rule consumed them: breach series, document, facts.</summary>
    public IReadOnlyList<ContentHash> Inputs =>
        new[] { Breach.SeriesPayloadHash, DocumentHash, FactSetDigest }
            .Where(h => h is not null)
            .Select(h => h!)
            .ToList()
            .AsReadOnly();

    /// <summary>The canonical text a recomputation must reproduce byte-for-byte.</summary>
    public string CanonicalOutput =>
        string.Join(
            '\n',
            RuleId + "@" + RuleVersion,
            "contract=" + GateSixResolutionContract.Digest,
            "breach=" + Breach.Id.Value,
            "document=" + Document.Identifier,
            "document-sha256=" + (DocumentHash?.Value ?? string.Empty),
            "fact-set-digest=" + (FactSetDigest?.Value ?? string.Empty),
            "item=" + (ItemCode ?? string.Empty),
            "company-link=" + (CompanyLink is null
                ? string.Empty
                : CompanyLink.IsResolved ? "resolved:" + CompanyLink.CompanyId!.Value : "unresolved:" + CompanyLink.Failure),
            "temporal-purpose=" + Temporal.Purpose,
            "temporal=" + Temporal.Correspondence,
            "temporal-dates=" + string.Join(',', Temporal.DatesUsed.Select(d => d.Role + ":" + CanonicalDate.Text(d.Date))),
            "state=" + State);
}

/// <summary>
/// Builds breach-to-evidence links. Pure; records nothing; resolves nothing.
/// </summary>
public static class BreachEvidenceLinker
{
    /// <summary>
    /// S1 for a filing whose report date lies in the breach interval; <c>null</c> when it does not.
    /// </summary>
    public static BreachEvidenceLink? Candidate(BreachReference breach, FilingPointer filing)
    {
        ArgumentNullException.ThrowIfNull(breach);
        ArgumentNullException.ThrowIfNull(filing);

        if (!string.Equals(breach.Cik, filing.Key.Cik, StringComparison.Ordinal))
        {
            return null;
        }

        var temporal = TemporalLinkEvaluator.Evaluate(
            TemporalLinkPurpose.Selection,
            breach.Interval,
            TemporalEvidence.Of(filing));

        return temporal.Correspondence == TemporalCorrespondence.InsideInterval
            ? new BreachEvidenceLink(breach, filing.Key, null, null, null, BreachEvidenceState.Candidate, null, temporal)
            : null;
    }

    /// <summary>
    /// One link per item of a read document from the breach's issuer: S2, S3 when the company binds, S4
    /// when it also binds and a stated date lies in the interval.
    /// </summary>
    public static IReadOnlyList<BreachEvidenceLink> Evidence(
        BreachReference breach,
        FilingDocumentEvidence evidence,
        CompanyLinkResult companyLink)
    {
        ArgumentNullException.ThrowIfNull(breach);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(companyLink);

        if (!string.Equals(breach.Cik, evidence.Key.Cik, StringComparison.Ordinal))
        {
            return [];
        }

        return evidence.Items
            .Select(item =>
            {
                var temporal = TemporalLinkEvaluator.Evaluate(
                    TemporalLinkPurpose.BreachCorrespondence,
                    breach.Interval,
                    TemporalEvidence.Of(evidence.Filing, item));

                var state = !companyLink.IsResolved
                    ? BreachEvidenceState.EvidencedEvent
                    : temporal.Correspondence == TemporalCorrespondence.InsideInterval
                        ? BreachEvidenceState.TemporallyLinked
                        : BreachEvidenceState.CompanyBound;

                return new BreachEvidenceLink(
                    breach,
                    evidence.Key,
                    evidence.DocumentHash,
                    evidence.FactSetDigest,
                    item.Code,
                    state,
                    companyLink,
                    temporal);
            })
            .ToList()
            .AsReadOnly();
    }
}
