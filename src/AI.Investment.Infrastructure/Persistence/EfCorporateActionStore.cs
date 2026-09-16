using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Microsoft.EntityFrameworkCore;

namespace AI.Investment.Infrastructure.Persistence;

/// <summary>Appends corporate actions to PostgreSQL, and answers what is already held.</summary>
/// <remarks>
/// <para>
/// <strong>This type writes, and it is only reachable from inside the action gateway's effect.</strong>
/// <c>AppendAsync</c> stages the row; the surrounding <c>SaveChangesAsync</c> is refused by the
/// persistence guard unless an authorisation window is open, and the only thing that opens one is a
/// permitted proposal. So the guard, not this class, is what makes a side-door write impossible -
/// this class simply has no update or delete to offer.
/// </para>
/// <para>
/// The lookups are <c>AsNoTracking</c>: they answer "is this already held?", and a tracked instance
/// could be modified by a caller and swept into an unrelated save.
/// </para>
/// </remarks>
public sealed class EfCorporateActionStore : ICorporateActionStore
{
    private readonly AppDbContext _context;

    public EfCorporateActionStore(AppDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task AppendAsync(CorporateAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        await _context.CorporateActions.AddAsync(action, cancellationToken).ConfigureAwait(false);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CorporateAction?> FindByFingerprintAsync(
        string deduplicationFingerprint,
        CancellationToken cancellationToken = default) =>
        await _context.CorporateActions
            .AsNoTracking()
            .FirstOrDefaultAsync(
                a => a.DeduplicationFingerprint == deduplicationFingerprint,
                cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<CorporateAction>> FindBySourceRecordAsync(
        SecurityId securityId,
        SourceId sourceId,
        string sourceRecordId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);

        return await _context.CorporateActions
            .AsNoTracking()
            .Where(a => a.SecurityId == securityId)
            .Where(a => a.SourceId == sourceId)
            .Where(a => a.SourceRecordId == sourceRecordId)
            .OrderBy(a => a.PublishedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
