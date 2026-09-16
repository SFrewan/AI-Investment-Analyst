using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Securities;
using Microsoft.EntityFrameworkCore;

namespace AI.Investment.Infrastructure.Persistence;

/// <summary>Reads corporate-action claims from PostgreSQL.</summary>
/// <remarks>
/// <para>
/// Every query here is <c>AsNoTracking</c>, and that is a safety property rather than a performance
/// one: a tracked corporate action could be modified by a caller and committed by an unrelated save,
/// and the append-only guard would then have to catch a write nobody meant to make. Untracked rows
/// cannot be accidentally enrolled in a transaction.
/// </para>
/// <para>
/// Every query also narrows on <c>PublishedAtUtc</c> before anything else. There is no code path in
/// this class that can return a claim the caller could not have known about at the instant they
/// asked about.
/// </para>
/// </remarks>
public sealed class EfCorporateActionReader : ICorporateActionReader
{
    private readonly AppDbContext _context;

    public EfCorporateActionReader(AppDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task<IReadOnlyList<CorporateAction>> AsKnownAtAsync(
        SecurityId securityId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default) =>
        await Published(knownAtUtc)
            .Where(a => a.SecurityId == securityId)
            .OrderBy(a => a.EffectiveDate)
            .ThenBy(a => a.PublishedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<CorporateAction>> EffectiveBetweenAsync(
        SecurityId securityId,
        DateOnly fromInclusive,
        DateOnly toInclusive,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default) =>
        await Published(knownAtUtc)
            .Where(a => a.SecurityId == securityId)
            .Where(a => a.EffectiveDate >= fromInclusive && a.EffectiveDate <= toInclusive)
            .OrderBy(a => a.EffectiveDate)
            .ThenBy(a => a.PublishedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Walks forward from a claim to everything that supersedes it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One query, then an in-memory walk. Every superseding row published by the instant is loaded
    /// at once - rows that correct something are a small fraction of the table, because most claims
    /// are originals and are excluded here by the <c>SupersedesId != null</c> filter.
    /// </para>
    /// <para>
    /// The obvious alternative - a query per level, narrowing on the previous level's ids - cannot
    /// be translated: the predecessor column goes through a value converter, and a
    /// <c>Contains</c> over a list of the converted type fails to build an array converter for the
    /// nullable form. Loading once and walking is both simpler and immune to that.
    /// </para>
    /// <para>
    /// The walk is guarded against a cycle. The domain refuses self-supersession on a single row,
    /// but nothing stops two rows written in separate transactions from naming each other, and a
    /// reader is the wrong place to discover that by hanging.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<CorporateAction>> SupersessionChainAsync(
        CorporateActionId corporateActionId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default)
    {
        var superseding = await Published(knownAtUtc)
            .Where(a => a.SupersedesId != null)
            .OrderBy(a => a.PublishedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var bySupersededId = superseding
            .GroupBy(a => a.SupersedesId!.Value.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var chain = new List<CorporateAction>();
        var seen = new HashSet<Guid> { corporateActionId.Value };
        var frontier = new Queue<Guid>();
        frontier.Enqueue(corporateActionId.Value);

        while (frontier.Count > 0)
        {
            if (!bySupersededId.TryGetValue(frontier.Dequeue(), out var successors))
            {
                continue;
            }

            foreach (var successor in successors)
            {
                if (!seen.Add(successor.Id.Value))
                {
                    continue;
                }

                chain.Add(successor);
                frontier.Enqueue(successor.Id.Value);
            }
        }

        return chain.OrderBy(a => a.PublishedAtUtc).ToList();
    }

    /// <summary>
    /// The (kind, effective date) groups a security has claims for from more than one source.
    /// </summary>
    public async Task<IReadOnlyList<CorporateAction>> ConflictingAsync(
        SecurityId securityId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default)
    {
        var candidates = await Published(knownAtUtc)
            .Where(a => a.SecurityId == securityId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Grouped in memory, on a set already narrowed to one security: the population is small,
        // and expressing "more than one distinct source" in SQL across a converted value object
        // buys nothing here.
        return candidates
            .GroupBy(a => (a.Type, a.EffectiveDate))
            .Where(g => g.Select(a => a.SourceId.Value).Distinct(StringComparer.Ordinal).Count() > 1)
            .SelectMany(g => g)
            .OrderBy(a => a.EffectiveDate)
            .ThenBy(a => a.PublishedAtUtc)
            .ToList();
    }

    /// <summary>
    /// The one narrowing every read starts from. Publication, never the effective date.
    /// </summary>
    private IQueryable<CorporateAction> Published(DateTime knownAtUtc) =>
        _context.CorporateActions
            .AsNoTracking()
            .Where(a => a.PublishedAtUtc <= knownAtUtc);
}
