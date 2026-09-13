using AI.Investment.Domain.Actions;

namespace AI.Investment.Application.Normalization;

/// <summary>Proposed landing of one filing document's evidence, as the safety seam sees it.</summary>
/// <remarks>
/// Shape only - counts and the document's identity and hash - never the facts themselves, following
/// <see cref="NormalizationParameters"/>: the audit trail is append-only and is not where document text belongs.
/// </remarks>
public sealed record FilingEvidenceLandingParameters : IActionParameters
{
    public FilingEvidenceLandingParameters(string documentIdentifier, string documentHash, int sealCount, int observationCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentHash);

        DocumentIdentifier = documentIdentifier;
        DocumentHash = documentHash;
        SealCount = sealCount;
        ObservationCount = observationCount;
    }

    public string DocumentIdentifier { get; }

    public string DocumentHash { get; }

    public int SealCount { get; }

    public int ObservationCount { get; }

    public string Describe() =>
        $"Land {SealCount} sealed calculations and {ObservationCount} document-stated observations for filing document {DocumentIdentifier} ({DocumentHash}).";
}
