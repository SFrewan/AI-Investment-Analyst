using AI.Investment.Application.Evidence;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// The landing's seam to <see cref="SecFilingDocumentEvidenceParser"/>. Adds nothing to the parse.
/// </summary>
/// <remarks>
/// The parser stays static and pure, and its architecture rule (no store, no network, no persistence) is untouched;
/// this adapter only lets the Application landing reach it without depending on Infrastructure.
/// </remarks>
public sealed class SecFilingDocumentEvidenceReader : IFilingDocumentEvidenceReader
{
    public string ParserId => SecFilingDocumentEvidenceParser.ParserId;

    public FilingDocumentReading Read(FilingPointer filing, ContentHash expectedHash, byte[] payload)
    {
        var result = SecFilingDocumentEvidenceParser.Parse(filing, expectedHash, payload);

        return result.IsParsed
            ? new FilingDocumentReading(result.Evidence, null)
            : new FilingDocumentReading(null, result.Refusal.ToString(), result.ConflictingStatements);
    }
}
