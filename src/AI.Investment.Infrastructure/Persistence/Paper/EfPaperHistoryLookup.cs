using AI.Investment.Domain.Execution;
using Microsoft.EntityFrameworkCore;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-HARDENING-1B: answers a resumed account's questions about its snapshotted prefix from the authoritative rows, one
/// indexed lookup each - never by loading the prefix:
/// <list type="bullet">
/// <item>idempotency key: <c>ux_paper_orders_account_idempotency_key (account_id, idempotency_key)</c>;</item>
/// <item>order by id: <c>PK_paper_orders</c>; fill by id: <c>PK_paper_fills</c>;</item>
/// <item>orders changed after a sequence: <c>ix_paper_orders_account_last_transition</c>.</item>
/// </list>
/// Each found order comes with its own transitions (<c>PK_paper_order_transitions</c>) and fills
/// (<c>ux_paper_fills_order_fill_number</c>), and is restored by the aggregate through the same rules as any reload.
/// </summary>
/// <remarks>
/// Read only, synchronous (the aggregate's rules are), and no-tracking: it never stages a write. Each question uses its own
/// short-lived context built from the loading context's options (same connection settings and interceptors, a closed write
/// window), so an account remains answerable after the scope that loaded it has ended, and a lookup can never join, or be
/// confused with, a write transaction.
/// </remarks>
internal sealed class EfPaperHistoryLookup(AppDbContext db) : IPaperHistoryLookup
{
    private readonly DbContextOptions<AppDbContext> _options = (DbContextOptions<AppDbContext>)((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)(db ?? throw new ArgumentNullException(nameof(db))))
        .Instance.GetService(typeof(Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions))!;

    private AppDbContext Read() => new(_options, new Actions.ScopedWriteAuthorization());

    public PaperOrderSnapshot? OrderByIdempotencyKey(string accountId, string idempotencyKey)
    {
        using var db = Read();

        return Complete(db, db.PaperOrders.AsNoTracking().SingleOrDefault(o => o.AccountId == accountId && o.IdempotencyKey == idempotencyKey));
    }

    public PaperOrderSnapshot? Order(string accountId, Guid orderIntentId)
    {
        using var db = Read();

        return Complete(db, db.PaperOrders.AsNoTracking().SingleOrDefault(o => o.OrderIntentId == orderIntentId && o.AccountId == accountId));
    }

    public PaperOrderSnapshot? OrderByFillId(string accountId, string fillId)
    {
        using var db = Read();
        var fill = db.PaperFills.AsNoTracking().SingleOrDefault(f => f.FillId == fillId);

        return fill is null || fill.AccountId != accountId
            ? null
            : Complete(db, db.PaperOrders.AsNoTracking().SingleOrDefault(o => o.OrderIntentId == fill.OrderIntentId && o.AccountId == accountId));
    }

    public IReadOnlyList<PaperOrderSnapshot> OrdersChangedAfter(string accountId, long sequence, int limit)
    {
        using var db = Read();
        var orders = db.PaperOrders.AsNoTracking()
            .Where(o => o.AccountId == accountId && o.LastTransitionSequence > sequence)
            .OrderBy(o => o.LastTransitionSequence)
            .Take(limit + 1)
            .ToList();

        var ids = orders.Select(o => o.OrderIntentId).ToList();
        var transitions = db.PaperOrderTransitions.AsNoTracking().Where(t => ids.Contains(t.OrderIntentId)).ToList().ToLookup(t => t.OrderIntentId);
        var fills = db.PaperFills.AsNoTracking().Where(f => ids.Contains(f.OrderIntentId)).ToList().ToLookup(f => f.OrderIntentId);

        return [.. orders.Select(o => PaperRecordMapping.Order(o, transitions[o.OrderIntentId], fills[o.OrderIntentId]))];
    }

    private static PaperOrderSnapshot? Complete(AppDbContext db, PaperOrderRecord? order) =>
        order is null
            ? null
            : PaperRecordMapping.Order(
                order,
                [.. db.PaperOrderTransitions.AsNoTracking().Where(t => t.OrderIntentId == order.OrderIntentId)],
                [.. db.PaperFills.AsNoTracking().Where(f => f.OrderIntentId == order.OrderIntentId)]);
}
