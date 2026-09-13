using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Abstractions;

/// <summary>
/// Reads and records a filing document's landed evidence: sealed determinations and document-stated observations.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No new table.</strong> Seals are <see cref="Determination"/> rows and facts are <see cref="Observation"/>
/// rows, in the structures that already exist (F6z). The store adds reads those structures did not have a path for
/// and one atomic write.
/// </para>
/// <para>
/// <strong>One commit.</strong> <see cref="RecordAsync"/> writes every seal and observation it is given in a single
/// save, which is a single database transaction: a failure leaves none of them behind. It writes through the
/// ordinary guarded path, so it refuses outside an authorisation window.
/// </para>
/// </remarks>
public interface IFilingEvidenceLandingStore
{
    /// <summary>Held determinations of <paramref name="ruleId"/> whose output states every given line.</summary>
    Task<IReadOnlyList<Determination>> SealsStatingAsync(
        string ruleId,
        IReadOnlyList<string> lines,
        CancellationToken cancellationToken = default);

    /// <summary>Held determinations whose ordered-inputs digest is any of <paramref name="inputsHashes"/>.</summary>
    Task<IReadOnlyList<Determination>> WithInputsHashesAsync(
        IReadOnlyCollection<string> inputsHashes,
        CancellationToken cancellationToken = default);

    /// <summary>Every held observation of exactly this subject, whatever its publication instant.</summary>
    Task<IReadOnlyList<Observation>> ObservationsOfAsync(
        IngestionSubject subject,
        CancellationToken cancellationToken = default);

    /// <summary>The ids of the securities held for a company, in ascending id order.</summary>
    Task<IReadOnlyList<SecurityId>> SecuritiesOfAsync(CompanyId companyId, CancellationToken cancellationToken = default);

    /// <summary>Records every seal and observation in one commit, or none of them.</summary>
    Task RecordAsync(
        IReadOnlyList<Determination> seals,
        IReadOnlyList<Observation> observations,
        CancellationToken cancellationToken = default);
}
