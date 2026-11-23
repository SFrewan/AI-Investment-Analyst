using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>The two kinds of paper instrument. A registered SecurityId is exactly one of them.</summary>
public static class PaperInstrumentKinds
{
    /// <summary>A controlled synthetic instrument, never a Security Master security.</summary>
    public const string Synthetic = "Synthetic";

    /// <summary>A Security Master security: the database proves it exists in <c>securities</c>.</summary>
    public const string SecurityMaster = "SecurityMaster";
}

/// <summary>
/// PAPER-REAL-READINESS-1: one row of the paper instrument registry (<c>paper_instruments</c>). Every SecurityId a paper
/// order, fill, risk assessment or paper position event carries must be registered here - the database enforces it - so
/// no arbitrary GUID can be executed. Registration is an operator act; the paper runtime only reads the registry.
/// </summary>
public sealed class PaperInstrumentRecord
{
    public Guid SecurityId { get; set; }

    /// <summary><see cref="PaperInstrumentKinds.Synthetic"/> or <see cref="PaperInstrumentKinds.SecurityMaster"/>.</summary>
    public string InstrumentKind { get; set; } = string.Empty;

    /// <summary>Equal to <see cref="SecurityId"/> for a SecurityMaster instrument (a foreign key to <c>securities</c>); null for a synthetic one.</summary>
    public Guid? MasterSecurityId { get; set; }

    /// <summary>A label. It decides nothing.</summary>
    public string DisplaySymbol { get; set; } = string.Empty;

    public DateTime RegisteredAtUtc { get; set; }

    public string RegisteredBy { get; set; } = string.Empty;
}

public sealed class PaperInstrumentRecordConfiguration : IEntityTypeConfiguration<PaperInstrumentRecord>
{
    /// <summary>The reserved controlled-paper namespace; a SecurityMaster instrument may never use it.</summary>
    public const string ReservedPrefixPattern = "c0a7ed00-0000-0000-0000-%";

    public void Configure(EntityTypeBuilder<PaperInstrumentRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_instruments", table =>
        {
            table.HasCheckConstraint("ck_paper_instruments_kind", "instrument_kind IN ('Synthetic', 'SecurityMaster')");

            // Mutually exclusive: a SecurityMaster instrument references securities with its own id; a synthetic one references nothing.
            table.HasCheckConstraint("ck_paper_instruments_reference",
                "(instrument_kind = 'SecurityMaster' AND master_security_id IS NOT NULL AND master_security_id = security_id) OR (instrument_kind = 'Synthetic' AND master_security_id IS NULL)");
            table.HasCheckConstraint("ck_paper_instruments_master_not_reserved",
                "instrument_kind <> 'SecurityMaster' OR security_id::text NOT LIKE '" + ReservedPrefixPattern + "'");
        });

        builder.HasKey(i => i.SecurityId);
        builder.Property(i => i.SecurityId).HasColumnName("security_id").ValueGeneratedNever();
        builder.Property(i => i.InstrumentKind).HasColumnName("instrument_kind").HasMaxLength(20).IsRequired();
        builder.Property(i => i.MasterSecurityId).HasColumnName("master_security_id");
        builder.Property(i => i.DisplaySymbol).HasColumnName("display_symbol").HasMaxLength(PaperColumns.LabelLength).IsRequired();
        builder.Property(i => i.RegisteredAtUtc).HasColumnName("registered_at_utc").IsRequired();
        builder.Property(i => i.RegisteredBy).HasColumnName("registered_by").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.HasIndex(i => i.MasterSecurityId).IsUnique().HasDatabaseName("ux_paper_instruments_master_security_id").HasFilter("master_security_id IS NOT NULL");
    }
}

/// <summary>
/// PAPER-REAL-READINESS-1: a strategy's exposure from every persisted order that carries its StrategyId (not only the
/// records a bounded account holds in memory). It reads sums only and derives exposure through the one shared
/// <see cref="StrategyExposure.From"/>, so it agrees exactly with <see cref="PaperStrategyExposure.FromOrders"/> on the
/// same orders. Read only.
/// </summary>
public sealed class EfPaperStrategyExposureSource(AppDbContext db) : IPaperStrategyExposureSource
{
    private static readonly string[] Settled = ["Filled", "Cancelled", "Rejected", "Expired", "Resolved"];

    public async Task<StrategyExposure> ReadAsync(string accountId, StrategyId strategyId, Currency currency, DateTime dayUtc, CancellationToken cancellationToken = default)
    {
        if (!await PaperPersistenceMigration.IsDeployedAsync(db, cancellationToken).ConfigureAwait(false))
        {
            throw new PaperAccountUnavailableException(accountId, PaperAccountUnavailableException.SchemaNotDeployed,
                "the paper schema this build needs (migrations 16 to 19) is not deployed; strategy exposure is not read");
        }

        var strategy = strategyId.Value;
        var day = dayUtc.Date;
        var next = day.AddDays(1);

        var fills = await (
            from f in db.PaperFills.AsNoTracking()
            join o in db.PaperOrders.AsNoTracking() on f.OrderIntentId equals o.OrderIntentId
            where o.AccountId == accountId && o.StrategyId == strategy
            group new { o.Side, f.Quantity, f.Price } by f.SecurityId into g
            select new
            {
                SecurityId = g.Key,
                BuyQuantity = g.Sum(x => x.Side == "Buy" ? x.Quantity : 0m),
                BuyNotional = g.Sum(x => x.Side == "Buy" ? x.Quantity * x.Price : 0m),
                SellQuantity = g.Sum(x => x.Side == "Sell" ? x.Quantity : 0m),
            }).ToListAsync(cancellationToken).ConfigureAwait(false);

        var open = await (
            from o in db.PaperOrders.AsNoTracking()
            where o.AccountId == accountId && o.StrategyId == strategy && !Settled.Contains(o.State)
            group new { o.Side, o.RemainingQuantity, o.ReservationPrice } by o.SecurityId into g
            select new
            {
                SecurityId = g.Key,
                OpenBuyNotional = g.Sum(x => x.Side == "Buy" ? x.RemainingQuantity * x.ReservationPrice : 0m),
                OpenSellQuantity = g.Sum(x => x.Side == "Sell" ? x.RemainingQuantity : 0m),
            }).ToListAsync(cancellationToken).ConfigureAwait(false);

        var dailyNew = await db.PaperOrders.AsNoTracking()
            .Where(o => o.AccountId == accountId && o.StrategyId == strategy && o.Side == "Buy" && o.CreatedAtUtc >= day && o.CreatedAtUtc < next)
            .SumAsync(o => o.Quantity * o.ReservationPrice, cancellationToken).ConfigureAwait(false);

        var totals = fills.Select(f => f.SecurityId).Union(open.Select(o => o.SecurityId)).Select(id =>
        {
            var f = fills.FirstOrDefault(x => x.SecurityId == id);
            var o = open.FirstOrDefault(x => x.SecurityId == id);

            return new StrategyFillTotals(new SecurityId(id), f?.BuyQuantity ?? 0m, f?.BuyNotional ?? 0m, f?.SellQuantity ?? 0m, o?.OpenBuyNotional ?? 0m, o?.OpenSellQuantity ?? 0m);
        });

        return StrategyExposure.From(strategyId, currency, day, totals, dailyNew);
    }
}
