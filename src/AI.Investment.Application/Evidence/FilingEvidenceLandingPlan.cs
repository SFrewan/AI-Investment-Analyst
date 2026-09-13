using System.Globalization;
using System.Text;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;

namespace AI.Investment.Application.Evidence;

/// <summary>Why a document's evidence was not landed. Exactly one reason.</summary>
public enum FilingLandingRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>The filing index states no acceptance instant, so there is no honest as-of or publication instant.</summary>
    NoAcceptanceInstant = 1,

    /// <summary>The fact-set canonical text exceeds the existing 8,000-character determination limit.</summary>
    FactSetTooLarge = 2,

    /// <summary>A breach × document link's canonical text exceeds the existing 8,000-character limit.</summary>
    LinkTooLarge = 3,

    /// <summary>A fact-set seal for the same CIK, accession and primary document is held for different bytes.</summary>
    ConflictingBytes = 4,

    /// <summary>A held seal has this seal's reproducibility key and a different output. Never overwritten.</summary>
    SealConflict = 5,

    /// <summary>
    /// The same breach is supplied more than once with different values that change the result - today, different
    /// knowable instants. Refused whatever the order; never first-wins. F8.
    /// </summary>
    ConflictingBreachInput = 6,

    /// <summary>
    /// The document states a cover fact, a registered-class fact or an XBRL context more than once with different
    /// values. Refused before anything is composed; never first-wins. F8.
    /// </summary>
    ConflictingDocumentStatements = 7,
}

/// <summary>Everything one document's landing would record, before anything held is consulted.</summary>
public sealed record FilingEvidenceLandingSet(
    FilingDocumentEvidence Evidence,
    SealSpecification FactSetSeal,
    IReadOnlyList<SealSpecification> BreachSeals,
    IReadOnlyList<BreachDocumentLink> Links,
    IReadOnlyList<Observation> Observations)
{
    /// <summary>Every seal, fact set first, then breaches, then links.</summary>
    public IReadOnlyList<SealSpecification> Seals =>
        new[] { FactSetSeal }.Concat(BreachSeals).Concat(Links.Select(l => l.Seal)).ToList().AsReadOnly();
}

/// <summary>A composed landing set, or the refusal.</summary>
public sealed record FilingEvidenceComposition(FilingEvidenceLandingSet? Set, FilingLandingRefusal Refusal, string? Detail)
{
    public bool IsComposed => Set is not null;
}

/// <summary>What a landing set adds to what is already held.</summary>
public sealed record FilingEvidenceLandingPlan(
    FilingEvidenceLandingSet Set,
    IReadOnlyList<SealSpecification> SealsToRecord,
    IReadOnlyList<Observation> ObservationsToRecord,
    int SealsAlreadyHeld,
    int ObservationsAlreadyHeld)
{
    public bool IsEmpty => SealsToRecord.Count == 0 && ObservationsToRecord.Count == 0;

    /// <summary>
    /// The digest of exactly what this plan writes: the landing's idempotency identity.
    /// </summary>
    /// <remarks>
    /// Two plans with the same digest write the same rows, so claiming the digest once is claiming the write once.
    /// A plan that writes something different - a new parser version, a newly bound company - has a different
    /// digest and is not suppressed by an earlier landing of the same document.
    /// </remarks>
    public ContentHash Digest
    {
        get
        {
            var lines = SealsToRecord
                .Select(s => string.Concat(
                    "seal|", s.RuleId, "|", s.RuleVersion, "|",
                    s.AsOfUtc.ToString("O", CultureInfo.InvariantCulture), "|",
                    s.InputsHash.Value, "|", s.OutputContentHash.Value))
                .Concat(ObservationsToRecord.Select(o => "observation|" + FilingEvidenceLandingPlanner.ObservationKey(o)))
                .OrderBy(l => l, StringComparer.Ordinal);

            var text = string.Join(
                '\n',
                new[] { "filing-evidence-landing-plan@1", "document=" + Set.Evidence.Key.Identifier, "document-sha256=" + Set.Evidence.DocumentHash.Value }
                    .Concat(lines));

            return ContentHash.Compute(Encoding.UTF8.GetBytes(text));
        }
    }
}

/// <summary>A plan, or the refusal found while comparing with what is held.</summary>
public sealed record FilingEvidenceDiff(FilingEvidenceLandingPlan? Plan, FilingLandingRefusal Refusal, string? Detail, ContentHash? HeldDocumentHash)
{
    public bool IsPlanned => Plan is not null;
}

/// <summary>
/// Composes a document's landing set and compares it with held rows. Pure; records nothing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Only document-stated facts become observations.</strong> <c>filing-document.*</c> attributes land;
/// <c>filing.*</c> index metadata (form, dates, acceptance instant, index item codes) already has its own
/// observations from the submissions normaliser and stays inside the fact-set seal only (F6z §5).
/// </para>
/// <para>
/// <strong>Never overwrite.</strong> A held seal with the same key and output is already landed; the same key with a
/// different output is a <see cref="FilingLandingRefusal.SealConflict"/>. A fact-set seal held for the same document
/// identity with a different document hash is <see cref="FilingLandingRefusal.ConflictingBytes"/>. Neither writes.
/// </para>
/// <para>
/// <strong>Oversize is refused, never truncated.</strong> The determination store's 8,000-character limit is
/// checked here so the refusal is a deterministic outcome rather than a database exception.
/// </para>
/// </remarks>
public static class FilingEvidenceLandingPlanner
{
    /// <summary>The attribute prefix of the facts that land as observations.</summary>
    public const string ObservedAttributePrefix = "filing-document.";

    public static FilingEvidenceComposition Compose(
        FilingDocumentEvidence evidence,
        DateTime retrievedAtUtc,
        IReadOnlyList<KnowableBreach> breaches,
        CompanyLinkResult companyLink,
        IReadOnlyList<SecurityLink> securityLinks)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(breaches);
        ArgumentNullException.ThrowIfNull(companyLink);
        ArgumentNullException.ThrowIfNull(securityLinks);

        var factSet = FilingFactSetSeal.Compose(evidence);

        if (factSet is null)
        {
            return new FilingEvidenceComposition(null, FilingLandingRefusal.NoAcceptanceInstant, "The filing index states no acceptance instant.");
        }

        if (!factSet.FitsStore)
        {
            return new FilingEvidenceComposition(
                null,
                FilingLandingRefusal.FactSetTooLarge,
                Invariant($"The fact set is {factSet.OutputCanonical.Length} characters; the determination limit is {Determination.MaxOutputLength}."));
        }

        // F8: one breach id, one value. The breach id already fixes the CIK, series payload and sessions; the knowable
        // instant is the only other value a link or breach seal is computed from, so two instants for one breach are a
        // conflict. The vendor series key is provenance outside the id and outside every output, so repetitions that
        // differ only there are the same breach. Grouping and sorting make the answer independent of input order.
        var byBreach = breaches
            .Where(b => string.Equals(b.Breach.Cik, evidence.Key.Cik, StringComparison.Ordinal))
            .GroupBy(b => b.Breach.Id.Value, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var conflicting = byBreach
            .Where(g => g.Select(b => b.KnowableAtUtc).Distinct().Count() > 1)
            .Select(g => g.Key + " knowable at " + string.Join(", ", g.Select(b => b.KnowableAtUtc).Distinct().Order().Select(t => t.ToString("O", CultureInfo.InvariantCulture))))
            .ToList();

        if (conflicting.Count > 0)
        {
            return new FilingEvidenceComposition(
                null,
                FilingLandingRefusal.ConflictingBreachInput,
                "The same breach is supplied with different knowable instants: " + string.Join("; ", conflicting) + ". Nothing is composed.");
        }

        var ofIssuer = byBreach
            .Select(g => new KnowableBreach(
                g.Select(b => b.Breach).OrderBy(b => b.SeriesKey, StringComparer.Ordinal).First(),
                g.Select(b => b.KnowableAtUtc).Distinct().Single()))
            .ToList();

        var breachSeals = ofIssuer.Select(BreachSeal.Compose).ToList();
        var links = ofIssuer.Select(b => BreachDocumentLinker.Compose(b, evidence, companyLink, securityLinks)).ToList();

        var oversize = links.FirstOrDefault(l => !l.Seal.FitsStore);

        if (oversize is not null)
        {
            return new FilingEvidenceComposition(
                null,
                FilingLandingRefusal.LinkTooLarge,
                Invariant($"A breach-document link is {oversize.Seal.OutputCanonical.Length} characters; the determination limit is {Determination.MaxOutputLength}."));
        }

        if (breachSeals.FirstOrDefault(s => !s.FitsStore) is { } breachOversize)
        {
            return new FilingEvidenceComposition(
                null,
                FilingLandingRefusal.LinkTooLarge,
                Invariant($"A breach seal is {breachOversize.OutputCanonical.Length} characters; the determination limit is {Determination.MaxOutputLength}."));
        }

        var observations = FilingEvidenceFacts.ToObservations(evidence, retrievedAtUtc)
            .Where(o => o.Attribute.StartsWith(ObservedAttributePrefix, StringComparison.Ordinal))
            .ToList()
            .AsReadOnly();

        return new FilingEvidenceComposition(
            new FilingEvidenceLandingSet(evidence, factSet, breachSeals.AsReadOnly(), links.AsReadOnly(), observations),
            FilingLandingRefusal.None,
            null);
    }

    /// <param name="set">The composed set.</param>
    /// <param name="heldSealsOfDocument">Held fact-set seals, of any version, whose output states this document's identity.</param>
    /// <param name="heldWithMatchingInputs">Held determinations whose inputs digest equals any of the set's seals'.</param>
    /// <param name="heldObservations">Held observations of this document's subject.</param>
    public static FilingEvidenceDiff Diff(
        FilingEvidenceLandingSet set,
        IReadOnlyList<Determination> heldSealsOfDocument,
        IReadOnlyList<Determination> heldWithMatchingInputs,
        IReadOnlyList<Observation> heldObservations)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(heldSealsOfDocument);
        ArgumentNullException.ThrowIfNull(heldWithMatchingInputs);
        ArgumentNullException.ThrowIfNull(heldObservations);

        var identity = FilingFactSetSeal.IdentityLines(set.Evidence.Key);

        var otherBytes = heldSealsOfDocument
            .Where(d => string.Equals(d.RuleId, set.FactSetSeal.RuleId, StringComparison.Ordinal))
            .Where(d => StatesIdentity(d, identity))
            .FirstOrDefault(d => d.Inputs.Count != 1 || d.Inputs[0] != set.Evidence.DocumentHash);

        if (otherBytes is not null)
        {
            var held = otherBytes.Inputs.Count > 0 ? otherBytes.Inputs[0] : null;

            return new FilingEvidenceDiff(
                null,
                FilingLandingRefusal.ConflictingBytes,
                $"Document {set.Evidence.Key.Identifier} is sealed for bytes {held?.Value ?? "(none)"}; these bytes are {set.Evidence.DocumentHash.Value}. Nothing is sealed and nothing is overwritten.",
                held);
        }

        var toRecord = new List<SealSpecification>();
        var alreadyHeld = 0;

        // Two seals of one set sharing a reproducibility key with different outputs could never both be recorded, and
        // keeping either would silently drop the other. Identical ones are the same seal twice and collapse.
        var collision = set.Seals
            .GroupBy(s => (s.RuleId, s.RuleVersion, s.AsOfUtc, s.InputsHash.Value))
            .FirstOrDefault(g => g.Select(s => s.OutputContentHash.Value).Distinct(StringComparer.Ordinal).Count() > 1);

        if (collision is not null)
        {
            return new FilingEvidenceDiff(
                null,
                FilingLandingRefusal.SealConflict,
                $"Two {collision.Key.RuleId}@{collision.Key.RuleVersion} seals of this document share a reproducibility key with different outputs. Nothing is recorded.",
                null);
        }

        foreach (var seal in set.Seals.DistinctBy(s => (s.RuleId, s.RuleVersion, s.AsOfUtc, s.InputsHash.Value, s.OutputContentHash.Value)))
        {
            var held = heldWithMatchingInputs.FirstOrDefault(seal.HasKeyOf);

            if (held is null)
            {
                toRecord.Add(seal);
                continue;
            }

            if (held.OutputContentHash != seal.OutputContentHash)
            {
                return new FilingEvidenceDiff(
                    null,
                    FilingLandingRefusal.SealConflict,
                    $"A held {seal.RuleId}@{seal.RuleVersion} determination has this reproducibility key and output {held.OutputContentHash.Value}; this computation produced {seal.OutputContentHash.Value}. Nothing is overwritten.",
                    null);
            }

            alreadyHeld++;
        }

        var heldKeys = heldObservations.Select(ObservationKey).ToHashSet(StringComparer.Ordinal);
        var observations = set.Observations.Where(o => !heldKeys.Contains(ObservationKey(o))).ToList().AsReadOnly();

        return new FilingEvidenceDiff(
            new FilingEvidenceLandingPlan(set, toRecord.AsReadOnly(), observations, alreadyHeld, set.Observations.Count - observations.Count),
            FilingLandingRefusal.None,
            null,
            null);
    }

    /// <summary>The F6z §13 observation identity: subject, attribute, value, source, record, as-of and publication.</summary>
    public static string ObservationKey(Observation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        return string.Join(
            '\t',
            observation.Subject.Kind,
            observation.Subject.Identifier ?? string.Empty,
            observation.Attribute,
            observation.Value.Kind.ToString(),
            observation.Value.Canonical,
            observation.Provenance.SourceId.Value,
            observation.Provenance.SourceRecordId ?? string.Empty,
            observation.Provenance.AsOfUtc.ToString("O", CultureInfo.InvariantCulture),
            observation.Provenance.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>Whether a determination's output states every identity line as a whole line.</summary>
    public static bool StatesIdentity(Determination determination, IReadOnlyList<string> identityLines)
    {
        ArgumentNullException.ThrowIfNull(determination);
        ArgumentNullException.ThrowIfNull(identityLines);

        var lines = determination.OutputCanonical.Split('\n').ToHashSet(StringComparer.Ordinal);

        return identityLines.All(lines.Contains);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
