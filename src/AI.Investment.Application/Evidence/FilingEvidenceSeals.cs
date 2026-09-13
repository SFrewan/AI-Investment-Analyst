using System.Text;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Evidence;

/// <summary>Whether an item's stated dates may serve as Gate-6 temporal evidence.</summary>
public enum TemporalAdmissibility
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>An item body statement: its event and effective dates may be compared with a breach.</summary>
    Admissible = 1,

    /// <summary>
    /// An Item 9.01 exhibit index (F6y D2). The item stays a fact; its dates are never Gate-6 temporal evidence.
    /// </summary>
    InadmissibleExhibitIndex = 2,
}

/// <summary>The F6y D2 admissibility rule, applied to one parsed item.</summary>
/// <remarks>
/// An exhibit index describes documents the platform does not hold, so a date inside one labels an attachment
/// rather than stating when anything happened. Nothing about exhibit content is inferred: the item is
/// classified by its number alone, and its dates are excluded from every correspondence.
/// </remarks>
public static class GateSixTemporalAdmissibility
{
    /// <summary>The canonical text a link line carries for each admissibility.</summary>
    public static string CanonicalText(TemporalAdmissibility admissibility) => admissibility switch
    {
        TemporalAdmissibility.Admissible => "admissible",
        TemporalAdmissibility.InadmissibleExhibitIndex => "inadmissible-f6y-d2",
        _ => throw new ArgumentOutOfRangeException(nameof(admissibility), admissibility, "Admissibility must be stated."),
    };

    public static TemporalAdmissibility Of(ItemEvidence item)
    {
        ArgumentNullException.ThrowIfNull(item);

        return item.Category == FilingItemCategory.FinancialStatementsAndExhibits
            ? TemporalAdmissibility.InadmissibleExhibitIndex
            : TemporalAdmissibility.Admissible;
    }
}

/// <summary>A sealed calculation ready to become an append-only determination.</summary>
/// <param name="RuleId">The rule that produced it.</param>
/// <param name="RuleVersion">The rule's version.</param>
/// <param name="Inputs">Content hashes, in the order the rule consumed them.</param>
/// <param name="OutputCanonical">The exact text a recomputation must reproduce.</param>
/// <param name="AsOfUtc">The instant the result describes. Never the wall clock.</param>
public sealed record SealSpecification(
    string RuleId,
    string RuleVersion,
    IReadOnlyList<ContentHash> Inputs,
    string OutputCanonical,
    DateTime AsOfUtc)
{
    /// <summary>SHA-256 of <see cref="OutputCanonical"/> — what the determination stores as its output hash.</summary>
    public ContentHash OutputContentHash => ContentHash.Compute(Encoding.UTF8.GetBytes(OutputCanonical));

    /// <summary>The order-sensitive digest of the inputs — the fourth part of the reproducibility key.</summary>
    public ContentHash InputsHash => Determination.ComputeInputsHash(Inputs);

    /// <summary>Whether the output fits the determination store's existing limit. Never truncated to fit.</summary>
    public bool FitsStore => OutputCanonical.Length <= Determination.MaxOutputLength;

    /// <summary>Whether a stored determination carries this seal's reproducibility key.</summary>
    public bool HasKeyOf(Determination determination)
    {
        ArgumentNullException.ThrowIfNull(determination);

        return string.Equals(determination.RuleId, RuleId, StringComparison.Ordinal)
            && string.Equals(determination.RuleVersion, RuleVersion, StringComparison.Ordinal)
            && determination.AsOfUtc == AsOfUtc
            && string.Equals(determination.InputsHash, InputsHash.Value, StringComparison.Ordinal);
    }

    /// <summary>Records it as a calculation. The only way these seals become rows.</summary>
    public Determination ToDetermination(DeterminationId id, DateTime recordedAtUtc) =>
        Determination.Record(id, ClaimKind.Calculation, RuleId, RuleVersion, Inputs, OutputCanonical, AsOfUtc, recordedAtUtc);
}

/// <summary>
/// The fact-set seal: one per document and parser version (F6z §5.2).
/// </summary>
/// <remarks>
/// Inputs are the document's SHA-256 alone. The output is <see cref="FilingFactDigest.CanonicalText"/> exactly, so
/// the stored output hash equals <see cref="FilingDocumentEvidence.FactSetDigest"/>. The as-of instant is the
/// filing's acceptance instant; a filing without one has no honest instant and is not sealed.
/// </remarks>
public static class FilingFactSetSeal
{
    /// <summary>The fact lines every seal of one document carries, whatever its bytes or parser version.</summary>
    public static IReadOnlyList<string> IdentityLines(FilingDocumentKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return
        [
            FilingFact.OfText("filing-document.cik", key.Cik).CanonicalLine,
            FilingFact.OfText("filing-document.accession-number", key.AccessionNumber).CanonicalLine,
            FilingFact.OfText("filing-document.primary-document", key.PrimaryDocument).CanonicalLine,
        ];
    }

    /// <summary>Splits a parser id such as <c>sec-8k-document-evidence@1</c> into the seal's rule and version.</summary>
    public static (string RuleId, string RuleVersion) RuleOf(string parserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parserId);

        var at = parserId.LastIndexOf('@');

        if (at <= 0 || at == parserId.Length - 1)
        {
            throw new ArgumentException($"A parser id names its version after '@'. Received '{parserId}'.", nameof(parserId));
        }

        return (parserId[..at], parserId[(at + 1)..]);
    }

    /// <returns>The seal, or null when the filing states no acceptance instant.</returns>
    public static SealSpecification? Compose(FilingDocumentEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        if (evidence.Filing.AcceptedAtUtc is not { } accepted)
        {
            return null;
        }

        var (ruleId, ruleVersion) = RuleOf(evidence.ParserId);

        return new SealSpecification(
            ruleId,
            ruleVersion,
            [evidence.DocumentHash],
            FilingFactDigest.CanonicalText(evidence.Facts),
            accepted);
    }
}

/// <summary>The breach seal (F6z §11.2): its output hash is <see cref="BreachReference.Id"/>.</summary>
public static class BreachSeal
{
    public const string RuleId = "gate6.breach";

    public const string RuleVersion = "1";

    public static SealSpecification Compose(KnowableBreach breach)
    {
        ArgumentNullException.ThrowIfNull(breach);

        return new SealSpecification(
            RuleId,
            RuleVersion,
            [breach.Breach.SeriesPayloadHash],
            breach.Breach.CanonicalText,
            breach.KnowableAtUtc);
    }
}

/// <summary>A breach, with the instant its closing session became public.</summary>
public sealed record KnowableBreach
{
    /// <param name="breach">The breach.</param>
    /// <param name="knowableAtUtc">
    /// The <c>PublishedAtUtc</c> of the breach's <c>t1</c> close observation. Supplied, never read from a clock.
    /// </param>
    public KnowableBreach(BreachReference breach, DateTime knowableAtUtc)
    {
        ArgumentNullException.ThrowIfNull(breach);

        if (knowableAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("The instant must be UTC.", nameof(knowableAtUtc));
        }

        Breach = breach;
        KnowableAtUtc = knowableAtUtc;
    }

    public BreachReference Breach { get; }

    public DateTime KnowableAtUtc { get; }
}

/// <summary>One registered-class statement and its security binding.</summary>
public sealed record SecurityLink(RegisteredClassStatement Statement, SecurityBindingResult Binding);

/// <summary>One item line of a link: the item, whether its dates are admissible, and the comparison when they are.</summary>
public sealed record LinkedItem(ItemEvidence Item, TemporalAdmissibility Admissibility, TemporalLinkResult? Temporal);

/// <summary>A composed breach × document link.</summary>
public sealed record BreachDocumentLink(
    SealSpecification Seal,
    BreachEvidenceState State,
    CompanyLinkResult CompanyLink,
    IReadOnlyList<SecurityLink> SecurityLinks,
    IReadOnlyList<LinkedItem> Items);

/// <summary>
/// Link rule version 2 (F6z §11): one immutable link per breach × document, every item a line.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why per breach × document.</strong> F6w's version 1 made one link per item, all with the same inputs;
/// recorded as determinations they would share one reproducibility key and all but the first would be refused.
/// </para>
/// <para>
/// <strong>Inputs</strong> are <c>[breach series payload, breach id, document, fact-set digest]</c>, and the as-of
/// instant is the later of the acceptance instant and the breach's knowable instant (F6z §11.2).
/// </para>
/// <para>
/// <strong>Why the breach id is an input, which F6z §11.2 did not list.</strong> Every breach of one issuer is read
/// from the same series payload, so <c>[series, document, fact set]</c> is identical for all of them, and whenever the
/// acceptance instant is later than the breach closes the as-of instant is identical too. The F7 ten-document replay
/// measured the consequence: 80 links composed, 75 distinct reproducibility keys, so five links could never have been
/// recorded beside the others. The breach id is the breach seal's own output hash - content, not a row reference - so
/// adding it keeps the no-foreign-key design and gives every breach × document link its own key.
/// </para>
/// <para>
/// <strong>Item 9.01.</strong> Its line is written <c>relation=NotEvaluated|dates=|admissibility=inadmissible-f6y-d2</c>:
/// its dates are not compared at all, so no reader can find an exhibit-index date marked inside an interval,
/// and it never raises the state (F6y D2).
/// </para>
/// <para>
/// <strong>No state beyond S4.</strong> The state vocabulary is F6w's <see cref="BreachEvidenceState"/>; this rule
/// never produces <see cref="BreachEvidenceState.Candidate"/> and nothing can express resolution.
/// </para>
/// </remarks>
public static class BreachDocumentLinker
{
    public const string RuleId = GateSixResolutionContract.BreachEvidenceLinkRuleId;

    public const string RuleVersion = "2";

    /// <summary>The relation text of an item whose dates were excluded rather than compared.</summary>
    public const string NotEvaluated = "NotEvaluated";

    public static BreachDocumentLink Compose(
        KnowableBreach breach,
        FilingDocumentEvidence evidence,
        CompanyLinkResult companyLink,
        IReadOnlyList<SecurityLink> securityLinks)
    {
        ArgumentNullException.ThrowIfNull(breach);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(companyLink);
        ArgumentNullException.ThrowIfNull(securityLinks);

        if (!string.Equals(breach.Breach.Cik, evidence.Key.Cik, StringComparison.Ordinal))
        {
            throw new ArgumentException("A breach links only to documents of its own issuer.", nameof(evidence));
        }

        if (evidence.Filing.AcceptedAtUtc is not { } accepted)
        {
            throw new ArgumentException("A document without an acceptance instant is not sealed, so it is not linked.", nameof(evidence));
        }

        var items = evidence.Items
            .Select(item =>
            {
                var admissibility = GateSixTemporalAdmissibility.Of(item);

                var temporal = admissibility == TemporalAdmissibility.Admissible
                    ? TemporalLinkEvaluator.Evaluate(
                        TemporalLinkPurpose.BreachCorrespondence,
                        breach.Breach.Interval,
                        TemporalEvidence.Of(evidence.Filing, item))
                    : null;

                return new LinkedItem(item, admissibility, temporal);
            })
            .ToList()
            .AsReadOnly();

        var state = !companyLink.IsResolved
            ? BreachEvidenceState.EvidencedEvent
            : items.Any(i => i.Admissibility == TemporalAdmissibility.Admissible
                    && i.Temporal?.Correspondence == TemporalCorrespondence.InsideInterval)
                ? BreachEvidenceState.TemporallyLinked
                : BreachEvidenceState.CompanyBound;

        var lines = new List<string>
        {
            RuleId + "@" + RuleVersion,
            "contract=" + GateSixResolutionContract.Digest,
            "breach=" + breach.Breach.Id.Value,
            "document=" + evidence.Key.Identifier,
            "document-sha256=" + evidence.DocumentHash.Value,
            "fact-set-digest=" + evidence.FactSetDigest.Value,
            CompanyLine(evidence, companyLink),
        };

        lines.AddRange(securityLinks.Select(SecurityLine).OrderBy(l => l, StringComparer.Ordinal));
        lines.AddRange(items.Select(ItemLine));
        lines.Add("state=" + state);

        var seal = new SealSpecification(
            RuleId,
            RuleVersion,
            [breach.Breach.SeriesPayloadHash, breach.Breach.Id, evidence.DocumentHash, evidence.FactSetDigest],
            string.Join('\n', lines),
            accepted > breach.KnowableAtUtc ? accepted : breach.KnowableAtUtc);

        return new BreachDocumentLink(seal, state, companyLink, securityLinks, items);
    }

    private static string CompanyLine(FilingDocumentEvidence evidence, CompanyLinkResult link) =>
        string.Concat(
            "company-link=", link.IsResolved ? "resolved" : "unresolved",
            "|cik=", evidence.Key.Cik,
            "|cover-cik=", evidence.Cover.CentralIndexKey ?? string.Empty,
            "|company=", link.CompanyId?.ToString() ?? string.Empty,
            "|reason=", link.Failure.ToString());

    private static string SecurityLine(SecurityLink link) =>
        string.Concat(
            "security-link[class=", CanonicalValue.EscapeComponent(link.Statement.Title),
            "]=", link.Binding.IsResolved ? "resolved" : link.Binding.IsAmbiguous ? "ambiguous" : "unresolved",
            "|security=", link.Binding.SecurityId?.ToString() ?? string.Empty,
            "|reason=", link.Binding.Failure.ToString());

    private static string ItemLine(LinkedItem linked)
    {
        var relation = linked.Temporal is null ? NotEvaluated : linked.Temporal.Correspondence.ToString();

        var dates = linked.Temporal is null
            ? string.Empty
            : string.Join(',', linked.Temporal.DatesUsed.Select(d => d.Role + ":" + CanonicalDate.Text(d.Date)));

        return string.Concat(
            "item=", linked.Item.Code,
            "|scope=", FilingItemCatalogue.ScopeOf(linked.Item.Code).ToString(),
            "|purpose=", nameof(TemporalLinkPurpose.BreachCorrespondence),
            "|relation=", relation,
            "|dates=", dates,
            "|admissibility=", GateSixTemporalAdmissibility.CanonicalText(linked.Admissibility));
    }
}
