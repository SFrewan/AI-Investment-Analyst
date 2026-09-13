using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Normalization;

/// <summary>Reads one archived filing document into evidence. A pure function of a pointer and bytes.</summary>
/// <remarks>
/// The parser lives in Infrastructure beside the other normalisers; this is the seam the landing reaches it by,
/// so the landing never owns parsing and the parser never owns persistence.
/// </remarks>
public interface IFilingDocumentEvidenceReader
{
    /// <summary>The parser id and version, as the fact-set seal names it.</summary>
    string ParserId { get; }

    FilingDocumentReading Read(FilingPointer filing, ContentHash expectedHash, byte[] payload);
}

/// <summary>Evidence, or the parser's refusal.</summary>
/// <param name="Evidence">The evidence, when the document was read.</param>
/// <param name="Refusal">The parser's refusal, when it was not. Safe to store: never document text.</param>
/// <param name="Conflicts">
/// When the refusal is that the document states something twice with different values: which statements, by element
/// name or context id. Never the values. Empty otherwise.
/// </param>
public sealed record FilingDocumentReading(FilingDocumentEvidence? Evidence, string? Refusal, IReadOnlyList<string>? Conflicts = null)
{
    public bool IsRead => Evidence is not null;

    public bool HasConflictingStatements => Conflicts is { Count: > 0 };
}
