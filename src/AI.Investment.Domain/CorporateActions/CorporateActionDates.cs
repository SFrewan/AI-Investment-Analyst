using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>
/// The instants a corporate action carries. Distinct fields, never one generic date.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why several and not one.</strong> The architecture's domain table specifies this type as
/// <em>"ex-date vs announce-date vs pay-date, all distinct"</em>, and the replay contract requires
/// that corporate actions be applied <em>"as known at <c>asOf</c>, not as later restated"</em>. One
/// <c>Date</c> field cannot serve both: the date a split takes effect and the date anyone could have
/// known about it are different facts, and a backtest that confuses them trades on an announcement
/// before it was made.
/// </para>
/// <para>
/// <strong>Unknown stays unknown.</strong> Every optional instant here is nullable and is left null
/// when the source does not state it. The splits vendor sends an effective date and nothing else -
/// no announcement, no pay date - so those fields are genuinely absent for every action the platform
/// can currently record. Filling them with the effective date would be inventing evidence, and the
/// <c>EffectiveDate</c> rule is explicit that it is never derived from a filing date, a last price,
/// or the absence of later data.
/// </para>
/// <para>
/// <strong>The one instant a point-in-time read filters on is <see cref="PublishedAtUtc"/>.</strong>
/// Not the effective date: a vendor that publishes a split three days after it took effect must not
/// make the platform's reconstruction of the intervening days contain a fact nobody held. This is
/// the same rule <c>ListingEvent</c> follows, and it is why a correction that arrives later cannot
/// leak backwards.
/// </para>
/// <para>
/// <strong>The record date is carried, though nothing fills it yet.</strong> The sealed F6v candidate
/// contract states announcement, effective, record and payable as four distinct dates, so all four
/// are held: dropping one would mean a candidate the boundary accepted could not be stored without
/// losing a field. No source the platform acquires states a record date today, so it is null in
/// practice - and null is the honest value.
/// </para>
/// </remarks>
public sealed record CorporateActionDates
{
    private CorporateActionDates(
        DateOnly effectiveDate,
        DateTime publishedAtUtc,
        DateTime recordedAtUtc,
        DateTime? announcedAtUtc,
        DateOnly? exDate,
        DateOnly? recordDate,
        DateOnly? payableDate)
    {
        EffectiveDate = effectiveDate;
        PublishedAtUtc = publishedAtUtc;
        RecordedAtUtc = recordedAtUtc;
        AnnouncedAtUtc = announcedAtUtc;
        ExDate = exDate;
        RecordDate = recordDate;
        PayableDate = payableDate;
    }

    /// <summary>When the action takes effect, as the source stated it. Required, never inferred.</summary>
    public DateOnly EffectiveDate { get; }

    /// <summary>When the claim became knowable. Point-in-time reads filter on this.</summary>
    public DateTime PublishedAtUtc { get; }

    /// <summary>When this row was written here.</summary>
    public DateTime RecordedAtUtc { get; }

    /// <summary>When the action was announced, when a source says so. Null means unstated.</summary>
    public DateTime? AnnouncedAtUtc { get; }

    /// <summary>
    /// The first session on which the security trades without the entitlement, when stated.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="EffectiveDate"/> even though they frequently coincide for a
    /// split, because "frequently" is not "always" and the two answer different questions.
    /// </remarks>
    public DateOnly? ExDate { get; }

    /// <summary>
    /// The date on which a holder of record qualifies for the entitlement, when stated.
    /// </summary>
    /// <remarks>
    /// Carried because the sealed F6v candidate contract states it as one of four distinct dates, so
    /// a candidate the boundary validated can be stored without losing a field. No source the
    /// platform acquires states one today, so in practice it is null - which is the honest value,
    /// not a gap to be filled from a neighbouring date.
    /// </remarks>
    public DateOnly? RecordDate { get; }

    /// <summary>When the entitlement is paid or delivered, when stated. Null means unstated.</summary>
    public DateOnly? PayableDate { get; }

    /// <summary>
    /// Builds the instant set, or refuses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only two orderings are enforced, and both are enforced because violating them is impossible
    /// rather than merely unusual: a row cannot be written before the claim became knowable, and a
    /// claim cannot be announced after the platform recorded it.
    /// </para>
    /// <para>
    /// <strong>Deliberately not enforced:</strong> that the announcement precedes the effective
    /// date. It usually does, and a retroactively announced or retroactively corrected action is
    /// exactly the kind of real-world oddity a domain rule must not declare impossible. Nor is any
    /// ordering imposed between the ex date and the payable date, for the same reason.
    /// </para>
    /// </remarks>
    public static CorporateActionDates Create(
        DateOnly effectiveDate,
        DateTime publishedAtUtc,
        DateTime recordedAtUtc,
        DateTime? announcedAtUtc = null,
        DateOnly? exDate = null,
        DateOnly? recordDate = null,
        DateOnly? payableDate = null)
    {
        DateRange.EnsureUtc(publishedAtUtc, nameof(publishedAtUtc));
        DateRange.EnsureUtc(recordedAtUtc, nameof(recordedAtUtc));

        if (announcedAtUtc is not null)
        {
            DateRange.EnsureUtc(announcedAtUtc.Value, nameof(announcedAtUtc));
        }

        if (recordedAtUtc < publishedAtUtc)
        {
            throw new DomainRuleViolationException(
                "CorporateActionDates.RecordedBeforePublished",
                $"A corporate action cannot be recorded ({recordedAtUtc:O}) before it became "
                + $"knowable ({publishedAtUtc:O}).");
        }

        if (announcedAtUtc is not null && announcedAtUtc.Value > recordedAtUtc)
        {
            throw new DomainRuleViolationException(
                "CorporateActionDates.AnnouncedAfterRecorded",
                $"A corporate action cannot be announced ({announcedAtUtc.Value:O}) after the "
                + $"platform recorded it ({recordedAtUtc:O}).");
        }

        return new CorporateActionDates(
            effectiveDate,
            publishedAtUtc,
            recordedAtUtc,
            announcedAtUtc,
            exDate,
            recordDate,
            payableDate);
    }
}
