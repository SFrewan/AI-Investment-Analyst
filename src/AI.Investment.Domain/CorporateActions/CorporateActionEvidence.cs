using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>
/// What a corporate action is evidence <em>from</em>: who said it, which of their records said it,
/// the archived bytes, and the rule version that read them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every field here is required, and that is a stronger rule than the one
/// <c>ListingEvent</c> follows.</strong> A listing event may carry a null evidence hash, because a
/// venue reference load legitimately has no archived document behind it. A corporate action has no
/// such case: every kind the platform can record is read out of an acquired, archived document, and
/// a corporate action is the construct whose entire purpose is to explain a price step with
/// evidence. One without a document behind it is an assertion wearing the clothes of evidence, and
/// it would be indistinguishable from a good row afterwards.
/// </para>
/// <para>
/// <strong>The bytes are referenced, never copied.</strong> The evidence archive already owns the
/// payload and is addressed by content hash, so this holds the hash and nothing else. Duplicating
/// the document into the domain row would create a second copy that could drift from the first, and
/// the first is the one the replay contract reads.
/// </para>
/// <para>
/// <strong>Why the rule version is part of the evidence and not an afterthought.</strong> The same
/// archived bytes read by two versions of a normaliser can yield two different claims. Recording
/// which version produced this one is what makes the claim reproducible, and it is the same
/// discipline <c>Determination</c> applies to its rule version.
/// </para>
/// </remarks>
public sealed record CorporateActionEvidence
{
    public const int MaxSourceRecordIdLength = 200;
    public const int MaxRuleVersionLength = 64;

    private CorporateActionEvidence(
        SourceId sourceId,
        string sourceRecordId,
        ContentHash evidenceContentHash,
        string normalizationRule)
    {
        SourceId = sourceId;
        SourceRecordId = sourceRecordId;
        EvidenceContentHash = evidenceContentHash;
        NormalizationRule = normalizationRule;
    }

    /// <summary>Who said so.</summary>
    public SourceId SourceId { get; }

    /// <summary>
    /// Which of the source's own records said it - a vendor symbol, a document id, an accession
    /// number.
    /// </summary>
    /// <remarks>
    /// Not assumed to be globally unique or stable across vendors; it is the source's identifier in
    /// the source's terms. It earns its place by being the thing that distinguishes two claims from
    /// the same source, which is what makes re-ingesting one of them idempotent.
    /// </remarks>
    public string SourceRecordId { get; }

    /// <summary>The archived bytes this claim was read from.</summary>
    public ContentHash EvidenceContentHash { get; }

    /// <summary>
    /// The versioned rule that read those bytes, in the repository's <c>name@version</c> form -
    /// for example <c>eodhd-splits@1</c>.
    /// </summary>
    public string NormalizationRule { get; }

    public static CorporateActionEvidence Create(
        SourceId sourceId,
        string sourceRecordId,
        ContentHash evidenceContentHash,
        string normalizationRule)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(evidenceContentHash);

        var trimmedRecordId = Require(
            sourceRecordId,
            nameof(sourceRecordId),
            MaxSourceRecordIdLength,
            "A corporate action must name the source record it was read from.");

        var trimmedRule = Require(
            normalizationRule,
            nameof(normalizationRule),
            MaxRuleVersionLength,
            "A corporate action must name the versioned rule that read its evidence.");

        return new CorporateActionEvidence(sourceId, trimmedRecordId, evidenceContentHash, trimmedRule);
    }

    private static string Require(string value, string parameter, int maxLength, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException(parameter, message);
        }

        var trimmed = value.Trim();

        if (trimmed.Length > maxLength)
        {
            throw new DomainValidationException(
                parameter,
                $"{parameter} may not exceed {maxLength} characters.");
        }

        return trimmed;
    }
}
