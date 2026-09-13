using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Securities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AI.Investment.Infrastructure.Persistence.Repositories;

/// <summary>
/// Persists landed filing evidence into the existing <c>determinations</c> and <c>observations</c> tables.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Named for what it lands, not for the entity it writes.</strong> The architecture rule that exactly one
/// determination implementation exists forbids a second type named for determinations in Domain or
/// Infrastructure; this store records the existing <see cref="Determination"/> and is not a competing model.
/// </para>
/// <para>
/// <strong>One save, one transaction.</strong> Every seal and observation is added and committed by a single
/// <c>SaveChangesAsync</c> through the ordinary guarded path, so the write needs an authorisation window and either
/// all rows commit or none do. When the save throws, the rows it added are detached before the exception leaves:
/// the gateway records the failed execution on this same context, and a still-tracked landing row would otherwise
/// be flushed by that bookkeeping save.
/// </para>
/// <para>
/// Reads are untracked. Nothing here updates or deletes a row.
/// </para>
/// </remarks>
public sealed class EfFilingEvidenceLandingStore : IFilingEvidenceLandingStore
{
    private readonly AppDbContext _dbContext;

    public EfFilingEvidenceLandingStore(AppDbContext dbContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    }

    public async Task<IReadOnlyList<Determination>> SealsStatingAsync(
        string ruleId,
        IReadOnlyList<string> lines,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentNullException.ThrowIfNull(lines);

        var query = _dbContext.Determinations.AsNoTracking().Where(d => d.RuleId == ruleId);

        foreach (var line in lines)
        {
            var fragment = line;
            query = query.Where(d => d.OutputCanonical.Contains(fragment));
        }

        var candidates = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

        // The database narrows by substring; a whole-line comparison here stops "form8-k.htm" matching "form8-k.html".
        return candidates
            .Where(d =>
            {
                var held = d.OutputCanonical.Split('\n').ToHashSet(StringComparer.Ordinal);
                return lines.All(held.Contains);
            })
            .ToList();
    }

    public async Task<IReadOnlyList<Determination>> WithInputsHashesAsync(
        IReadOnlyCollection<string> inputsHashes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputsHashes);

        if (inputsHashes.Count == 0)
        {
            return [];
        }

        var hashes = inputsHashes.ToList();

        return await _dbContext.Determinations
            .AsNoTracking()
            .Where(d => hashes.Contains(d.InputsHash))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Observation>> ObservationsOfAsync(
        IngestionSubject subject,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);

        var kind = subject.Kind;
        var identifier = subject.Identifier;

        var query = _dbContext.Observations.AsNoTracking().Where(o => o.Subject.Kind == kind);

        query = identifier is null
            ? query.Where(o => o.Subject.Identifier == null)
            : query.Where(o => o.Subject.Identifier == identifier);

        return await query.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SecurityId>> SecuritiesOfAsync(CompanyId companyId, CancellationToken cancellationToken = default)
    {
        var ids = await _dbContext.Securities
            .AsNoTracking()
            .Where(s => s.CompanyId == companyId)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Ordered here rather than in SQL: the id is a converted value, and a stable order must not depend on how the
        // provider sorts the stored form.
        return ids.OrderBy(id => id.Value).ToList();
    }

    public async Task RecordAsync(
        IReadOnlyList<Determination> seals,
        IReadOnlyList<Observation> observations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seals);
        ArgumentNullException.ThrowIfNull(observations);

        if (seals.Count == 0 && observations.Count == 0)
        {
            return;
        }

        _dbContext.Determinations.AddRange(seals);
        _dbContext.Observations.AddRange(observations);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Detach(seals, observations);
            throw;
        }
    }

    private void Detach(IReadOnlyList<Determination> seals, IReadOnlyList<Observation> observations)
    {
        var added = new HashSet<object>(seals, ReferenceEqualityComparer.Instance);
        added.UnionWith(observations);

        var entries = _dbContext.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList();

        // Owned values first: each is tracked as its own entry, and one left behind would still be flushed.
        foreach (var entry in entries.Where(e => e.Metadata.IsOwned() && OwnedByLanding(e, added)))
        {
            entry.State = EntityState.Detached;
        }

        foreach (var entry in entries.Where(e => added.Contains(e.Entity)))
        {
            entry.State = EntityState.Detached;
        }
    }

    private bool OwnedByLanding(EntityEntry owned, HashSet<object> added) =>
        added.OfType<Observation>().Any(o =>
        {
            var owner = _dbContext.Entry(o);

            return owner.References.Any(r => r.TargetEntry is { } target && ReferenceEquals(target.Entity, owned.Entity));
        });
}
