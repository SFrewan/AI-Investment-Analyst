using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.Securities;

/// <summary>What one source statement is. Being official does not make an observation an event.</summary>
public enum ListingStatementNature
{
    /// <summary>Unset. Never decides.</summary>
    Unknown = 0,

    /// <summary>The source showed this on one date (a directory row, a cover page). Never decides.</summary>
    PointInTimeObservation = 1,

    /// <summary>The source states a status change and when it took effect.</summary>
    EffectiveEvent = 2,

    /// <summary>The source announces a change that has not been established as effective. Never decides; can block.</summary>
    PendingEvent = 3,

    /// <summary>The source withdraws an earlier statement.</summary>
    Cancellation = 4,

    /// <summary>The source withdraws an earlier statement and states the effective event that replaces it.</summary>
    Correction = 5,
}

/// <summary>Whether a source publishes every listing status change on its venues.</summary>
public enum ListingFeedCompleteness
{
    Unknown = 0,
    Partial = 1,
    Complete = 2,
}

/// <summary>
/// The capability contract of one source. <paramref name="CapabilityEvidenceSha256"/> is the held official document that
/// establishes the capability; while it is null the source is a candidate and nothing it says can decide.
/// </summary>
public sealed record ListingSourceContract(
    SourceId SourceId, string Family, string OfficialReference, IReadOnlyList<VenueId> Venues, IReadOnlyList<ListingStatementNature> Natures,
    IReadOnlyList<ListingStatus> Statuses, ListingFeedCompleteness Completeness, string? CapabilityEvidenceSha256, string Limits);

/// <summary>
/// Proof that the event feed of a source was held without gaps over a closed period. The only thing that lets a status be
/// carried between statements, and only inside that period.
/// </summary>
public sealed record ListingFeedCoverage(
    SourceId SourceId, VenueId VenueId, DateOnly From, DateOnly To, bool GapFree, string ContinuityBasis, string EvidenceSha256, DateTime AvailableAtUtc);

/// <summary>One statement by a source: the evidence, what kind of statement it is, and what it refers to.</summary>
/// <param name="Evidence">The evidence. Its venue is always resolved from the printed name; a supplied venue is ignored.</param>
/// <param name="Nature">What the statement is.</param>
/// <param name="EffectivenessReference">For an effective event: the passage or rule that fixes the effective date.</param>
/// <param name="TargetDocumentReference">For a cancellation or correction: the document it withdraws.</param>
/// <param name="TentativeDate">For a pending event: the date the change is expected, if stated.</param>
public sealed record ListingSourceStatement(
    ListingEvidence Evidence, ListingStatementNature Nature, string? EffectivenessReference = null, string? TargetDocumentReference = null, DateOnly? TentativeDate = null);

/// <summary>What the source policy did with one statement.</summary>
public sealed record ListingSourceAssessment(string EvidenceLine, ListingStatementNature Nature, VenueId? VenueId, string VenueDisposition, string Disposition);

/// <summary>The projection, and what the source policy did with every statement behind it.</summary>
public sealed record ListingSourceEvaluation(ListingStatusProjection Projection, IReadOnlyList<ListingSourceAssessment> Statements);

/// <summary>
/// The owner-ratified candidate listing sources (LISTING-SOURCE-AND-VENUE-FOUNDATION-1 §3). Every contract is unverified
/// and of unknown completeness: no official specification document is held. Commercial vendors have no contract.
/// </summary>
public static class ListingSourceCatalog
{
    public const string Version = "listing-source-policy@1";

    private static readonly VenueId Xnys = VenueId.Create("XNYS");
    private static readonly VenueId Xnas = VenueId.Create("XNAS");
    private static readonly VenueId Xase = VenueId.Create("XASE");

    private static readonly ListingStatementNature[] Observation = [ListingStatementNature.PointInTimeObservation];

    private static readonly ListingStatementNature[] Events =
        [ListingStatementNature.EffectiveEvent, ListingStatementNature.PendingEvent, ListingStatementNature.Cancellation, ListingStatementNature.Correction];

    /// <summary>The candidate contracts.</summary>
    public static IReadOnlyList<ListingSourceContract> Candidates { get; } = new[]
    {
        Candidate("nasdaq-symbol-directory", "Nasdaq", "https://www.nasdaqtrader.com/Trader.aspx?id=SymbolDirDefs", [Xnas],
            Observation, [], "A current directory row. Not proof of uninterrupted or historical listing."),
        Candidate("nasdaq-daily-list", "Nasdaq", "https://www.nasdaqtrader.com/Trader.aspx?id=DailyListPD", [Xnas],
            Events, [ListingStatus.Listed, ListingStatus.Removed], "Historical access and licensing are not established."),
        Candidate("nyse-listings-directory", "NYSE", "https://www.nyse.com/listings_directory/stock", [Xnys, Xase],
            Observation, [], "A current directory row. The exact markets covered are not established."),
        Candidate("nyse-listing-notices", "NYSE", "https://www.nyse.com/market-data/corporate-actions/listing-notices", [Xnys, Xase],
            Events, [ListingStatus.Listed, ListingStatus.Removed], "The exact markets covered are not established."),
        Candidate("nyse-delisting-notices", "NYSE", "https://www.nyse.com/regulation/delistings", [Xnys, Xase],
            Events, [ListingStatus.Suspended, ListingStatus.Removed], "A pending delisting notice is not an effective delisting."),
        Candidate("sec-edgar", "SEC EDGAR", "https://www.sec.gov/edgar", [Xnys, Xnas, Xase],
            [.. Observation, .. Events], [ListingStatus.Removed],
            "A 12(b) cover page is an observation. A Form 25 is pending until its venue, effective date and governing rule are verified."),
    }.AsReadOnly();

    /// <summary>SHA-256 over the contracts in a fixed order, so a change to any of them is visible.</summary>
    public static string ComputeDigest(IEnumerable<ListingSourceContract> contracts)
    {
        ArgumentNullException.ThrowIfNull(contracts);
        var lines = contracts.OrderBy(c => c.SourceId.Value, StringComparer.Ordinal).Select(c => string.Join('|',
            c.SourceId.Value, c.Family, c.OfficialReference, string.Join(',', c.Venues.Select(v => v.Value)), string.Join(',', c.Natures), string.Join(',', c.Statuses),
            c.Completeness, c.CapabilityEvidenceSha256 ?? "-", ListingEvidence.Escape(c.Limits)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Version + "\n" + string.Join('\n', lines)))).ToLowerInvariant();
    }

    private static ListingSourceContract Candidate(
        string id, string family, string reference, VenueId[] venues, ListingStatementNature[] natures, ListingStatus[] statuses, string limits) =>
        new(SourceId.Create(id), family, reference, venues.AsReadOnly(), natures.AsReadOnly(), statuses.AsReadOnly(), ListingFeedCompleteness.Unknown, null, limits);
}

/// <summary>
/// LISTING-SOURCE-AND-VENUE-FOUNDATION-1: applies source contracts and venue aliases to statements, then runs the existing
/// <see cref="ListingStatusProjector"/>. Pure and order-independent. A statement its contract does not let decide is passed
/// on as <see cref="ListingEvidenceKind.NonDecidingStatement"/>, so it stays visible and can never decide.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Ignoring a statement must never make a status look better.</strong> When a verified source states an event that
/// cannot be fully resolved, the history it belongs to is unresolved: no event decides on that venue, or on any venue if the
/// venue itself is unresolved. Otherwise an unusable removal would leave an older "listed" standing.
/// </para>
/// <para>
/// <strong>Withdrawals</strong> take effect only once knowable, so an earlier point in time still sees the original. One that
/// cannot be tied to exactly one earlier event of the same source and venue leaves the history unresolved.
/// </para>
/// <para>
/// <strong>Pending events</strong> never take effect. Once the date of one has passed with nothing to settle it, the earlier
/// status can no longer be relied on, so the venue is unresolved.
/// </para>
/// </remarks>
public static class ListingSourceEvaluator
{
    public const string CapabilityUnsupported = "SourceCapabilityUnsupported";
    public const string CapabilityUnverified = "SourceCapabilityUnverified";
    public const string NotAuthoritativeForVenue = "SourceNotAuthoritativeForVenue";
    public const string EffectivenessNotEstablished = "EffectivenessNotEstablished";
    public const string Pending = "PendingEventNotEffective";
    public const string WithdrawalApplied = "WithdrawalApplied";
    public const string WithdrawalUnresolved = "WithdrawalTargetUnresolved";
    public const string Withdrawn = "WithdrawnBySource";
    public const string VenueHistoryUnresolved = "VenueHistoryUnresolved";

    public static ListingSourceEvaluation Evaluate(
        SecurityId securityId, DateOnly asOf, DateTime knowledgeCutoffUtc, IEnumerable<ListingSourceStatement> statements,
        IEnumerable<ListingSourceContract> contracts, IEnumerable<VenueAliasMapping> aliases, IEnumerable<Venue> venues,
        IEnumerable<ListingFeedCoverage>? coverage = null, IEnumerable<ListingContinuityBreak>? continuityBreaks = null)
    {
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentNullException.ThrowIfNull(contracts);
        ArgumentNullException.ThrowIfNull(aliases);

        var catalog = contracts.ToList();
        var mappings = aliases.ToList();
        var items = statements.Select(s => new Item(s)).OrderBy(i => i.Line, StringComparer.Ordinal).ThenBy(i => i.Statement.Nature)
            .ThenBy(i => i.Statement.EffectivenessReference, StringComparer.Ordinal).ThenBy(i => i.Statement.TargetDocumentReference, StringComparer.Ordinal)
            .ThenBy(i => i.Statement.TentativeDate).ToList();

        foreach (var item in items)
        {
            Screen(item, securityId, knowledgeCutoffUtc, catalog, mappings);
        }

        ApplyWithdrawals(items);
        MarkUnsettledPending(items, asOf);

        var blocked = items.Where(i => i.LeavesHistoryUnresolved).Select(i => i.Venue).ToHashSet();
        foreach (var item in items.Where(i => i.IsDeciding && (blocked.Contains(null) || blocked.Contains(i.Venue))).ToList())
        {
            item.Disposition = VenueHistoryUnresolved;
        }

        var evidence = items.Select(i => i.Statement.Evidence with
        {
            VenueId = i.Venue,
            Kind = i.IsDeciding || i.Statement.Evidence.Kind != ListingEvidenceKind.VenueStatusStatement ? i.Statement.Evidence.Kind : ListingEvidenceKind.NonDecidingStatement,
        });
        var projection = ListingStatusProjector.Project(securityId, asOf, knowledgeCutoffUtc, evidence, Policy(catalog, coverage ?? [], knowledgeCutoffUtc), venues, continuityBreaks);

        return new(projection, items.Select(i => new ListingSourceAssessment(i.Line, i.Statement.Nature, i.Venue, i.VenueDisposition, i.Disposition)).ToList().AsReadOnly());
    }

    private static void Screen(Item item, SecurityId securityId, DateTime cutoff, List<ListingSourceContract> catalog, List<VenueAliasMapping> mappings)
    {
        var (s, e) = (item.Statement, item.Statement.Evidence);

        // Knowledge time, trust and identity first, exactly as the projector screens them.
        if (ListingStatusProjector.ScreenKnowledgeAndIdentity(e, securityId, cutoff) is { } refusal)
        {
            item.Disposition = refusal;
            return;
        }

        var date = e.EffectiveDate ?? s.TentativeDate ?? DateOnly.FromDateTime(e.PublishedAtUtc!.Value);
        (item.Venue, item.VenueDisposition) = VenueAliasCatalog.Resolve(e.SourceId!, e.SourceVenueName, date, cutoff, mappings);

        // Two contracts for one source are not a contract.
        var matching = catalog.Where(c => c.SourceId == e.SourceId).Take(2).ToList();
        if (matching.Count != 1 || e.Authority != SourceAuthority.Primary)
        {
            item.Disposition = ListingStatusProjector.SourceNotApproved;
            return;
        }

        // What the source is not documented to say, or has not been verified to say, is recorded and has no effect.
        var contract = matching[0];
        var statesStatus = s.Nature is ListingStatementNature.EffectiveEvent or ListingStatementNature.Correction;
        var noEffect =
            s.Nature == ListingStatementNature.Unknown || !contract.Natures.Contains(s.Nature) ? CapabilityUnsupported
            : s.Nature == ListingStatementNature.PointInTimeObservation || e.Kind != ListingEvidenceKind.VenueStatusStatement ? ListingStatusProjector.ObservationOnly
            : statesStatus && !contract.Statuses.Contains(e.StatedStatus) ? CapabilityUnsupported
            : !ListingStatusProjector.IsDigest(contract.CapabilityEvidenceSha256) ? CapabilityUnverified
            : item.Venue is not null && !contract.Venues.Contains(item.Venue) ? NotAuthoritativeForVenue
            : null;

        if (noEffect is not null)
        {
            item.Disposition = noEffect;
            return;
        }

        // From here on a verified source did state an event, so failing to resolve it leaves the history unresolved.
        var defect =
            item.Venue is null ? item.VenueDisposition
            : statesStatus && e.EffectiveDate is null ? ListingStatusProjector.EffectiveDateMissing
            : statesStatus && string.IsNullOrWhiteSpace(s.EffectivenessReference) ? EffectivenessNotEstablished
            : null;

        item.LeavesHistoryUnresolved = defect is not null;
        item.Disposition = defect ?? s.Nature switch
        {
            ListingStatementNature.PendingEvent => Pending,
            ListingStatementNature.Cancellation => WithdrawalApplied,
            _ => ListingStatusProjector.Admitted,
        };
    }

    private static void ApplyWithdrawals(List<Item> items)
    {
        var resolved = items.Where(i => i.Disposition is ListingStatusProjector.Admitted or Pending or WithdrawalApplied).ToList();
        var withdrawals = resolved.Where(i => i.Statement.Nature is ListingStatementNature.Cancellation or ListingStatementNature.Correction)
            .Select(w => (Withdrawal: w, Targets: resolved.Where(t => t != w && t.Statement.Evidence.SourceId == w.Statement.Evidence.SourceId
                && string.Equals(t.Statement.Evidence.SourceDocumentReference, w.Statement.TargetDocumentReference, StringComparison.Ordinal)).ToList()))
            .ToList();

        foreach (var (withdrawal, targets) in withdrawals)
        {
            var target = targets.Count == 1 ? targets[0] : null;

            // A correction may be corrected again. Cancelling a withdrawal would revive something, which is never inferred.
            if (target is not null
                && target.Venue == withdrawal.Venue
                && target.Statement.Evidence.PublishedAtUtc <= withdrawal.Statement.Evidence.PublishedAtUtc
                && target.Statement.Nature != ListingStatementNature.Cancellation
                && (target.Statement.Nature != ListingStatementNature.Correction || withdrawal.Statement.Nature == ListingStatementNature.Correction)
                && withdrawals.Count(w => w.Targets.Contains(target)) == 1)
            {
                target.Disposition = Withdrawn;
                continue;
            }

            withdrawal.Disposition = WithdrawalUnresolved;
            withdrawal.LeavesHistoryUnresolved = true;
            foreach (var t in targets)
            {
                t.LeavesHistoryUnresolved = true;
            }
        }
    }

    private static void MarkUnsettledPending(List<Item> items, DateOnly asOf)
    {
        foreach (var pending in items.Where(i => i.Disposition == Pending))
        {
            var e = pending.Statement.Evidence;
            var due = pending.Statement.TentativeDate ?? e.EffectiveDate ?? DateOnly.FromDateTime(e.PublishedAtUtc!.Value);
            var settled = items.Any(i => i.IsDeciding && i.Venue == pending.Venue && i.Statement.Evidence.EffectiveDate <= asOf
                && i.Statement.Evidence.PublishedAtUtc >= e.PublishedAtUtc
                && (i.Statement.Evidence.EffectiveDate >= due || i.Statement.Evidence.StatedStatus == e.StatedStatus));
            pending.LeavesHistoryUnresolved |= due <= asOf && !settled;
        }
    }

    private static ListingSourcePolicy Policy(List<ListingSourceContract> catalog, IEnumerable<ListingFeedCoverage> coverage, DateTime cutoff)
    {
        var verified = catalog.Where(c => ListingStatusProjector.IsDigest(c.CapabilityEvidenceSha256)).ToList();

        // An effective event may decide on its own effective date; only proven coverage carries it further.
        var events = verified.SelectMany(c => c.Venues.Select(v => new ListingSourceApproval(c.SourceId, v, false, DateOnly.MinValue, null, ListingSourceCatalog.Version)));
        var continuity = coverage.Where(f => f.GapFree && f.From <= f.To && !string.IsNullOrWhiteSpace(f.ContinuityBasis) && ListingStatusProjector.IsDigest(f.EvidenceSha256)
                && f.AvailableAtUtc.Kind == DateTimeKind.Utc && f.AvailableAtUtc <= cutoff && f.To <= DateOnly.FromDateTime(f.AvailableAtUtc)
                && verified.Any(c => c.SourceId == f.SourceId && c.Completeness == ListingFeedCompleteness.Complete && c.Venues.Contains(f.VenueId)))
            .Select(f => new ListingSourceApproval(f.SourceId, f.VenueId, true, f.From, f.To, ListingSourceCatalog.Version + ":" + f.EvidenceSha256));
        return new ListingSourcePolicy(events.Concat(continuity));
    }

    private sealed class Item(ListingSourceStatement statement)
    {
        public ListingSourceStatement Statement { get; } = statement;

        public string Line { get; } = statement.Evidence.CanonicalLine();

        public VenueId? Venue { get; set; }

        public string VenueDisposition { get; set; } = VenueAliasCatalog.Unmapped;

        public string Disposition { get; set; } = string.Empty;

        public bool LeavesHistoryUnresolved { get; set; }

        public bool IsDeciding => Disposition == ListingStatusProjector.Admitted;
    }
}
