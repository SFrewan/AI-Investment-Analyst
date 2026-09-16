namespace AI.Investment.Domain.CorporateActions;

/// <summary>
/// The closed set of security-level corporate actions.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These members are not derived here; they mirror the contract F6v already sealed.</strong>
/// <c>AI.Investment.Application.Evidence.CorporateActionType</c> is the boundary form of the same
/// closed set, validated and hashed by <c>CorporateActionCandidateRule</c> under
/// <c>corporate-action@1</c> and described in its own remarks as "the future contract's shape ...
/// never persisted". DOM-1 is the stage that persists it, and the F6w report says so directly: "a
/// later stage can record them without a schema change". Re-deriving a different taxonomy here
/// would mean a candidate the boundary accepts could not be stored, which is the one thing this
/// stage must not produce.
/// </para>
/// <para>
/// <strong>What is absent is absent in both, and for the same reasons.</strong> Bankruptcy, cessation
/// of operations and delinquency are about the issuer or a venue rather than the security. A symbol
/// change is an identifier event and belongs to <c>SecurityIdentifier</c>. A delisting or a listing
/// transfer is a venue-qualified listing status and belongs to <c>ListingEvent</c> - repeating it
/// here would create a second, unqualified answer, and an unqualified "delisted" is exactly what the
/// venue-completeness rule forbids.
/// </para>
/// <para>
/// <strong>Trading suspension and trading cessation are forbidden rather than merely deferred.</strong>
/// The architecture lists six prerequisites and records that the second - a venue-complete source -
/// is unobtainable from anything the platform holds or is authorised to obtain. Until that exists, an
/// interior gap that is really a suspension must keep presenting as a fault: the correct outcome
/// under the current evidence model, not a defect to work around.
/// </para>
/// <para>
/// <strong>Only a split restates a price under the sealed Gate-6 rule.</strong> The other members are
/// recordable evidence, not price adjustments - the sealed declaration makes dividends
/// diagnosis-only, and a merger conversion or a cancellation is a repricing the V1 rule does not
/// model. Recording one of those explains nothing about a Fault[2] step by itself, and nothing here
/// should be read as claiming it does.
/// </para>
/// </remarks>
public enum CorporateActionType
{
    /// <summary>
    /// The absence of a stated kind. Never a valid recorded value - <c>CorporateAction.Record</c>
    /// refuses it, for the same reason <c>ListingStatus.Unknown</c> cannot be recorded: an unknown
    /// kind is the absence of evidence, not an event.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// A forward split: more shares after than before. Restates the price series.
    /// </summary>
    /// <remarks>
    /// The only kind the platform holds acquired evidence for today - EODHD splits documents are
    /// archived and normalised, and the coverage rule already consumes their ratios.
    /// </remarks>
    Split = 1,

    /// <summary>
    /// A reverse split: fewer shares after than before. Restates the price series.
    /// </summary>
    /// <remarks>
    /// A distinct member rather than a flag on <see cref="Split"/>, because the sealed contract
    /// distinguishes them. The risk a separate member carries - a "reverse" labelled on a ratio that
    /// multiplies shares - is removed by <c>CorporateAction.Record</c>, which refuses a member whose
    /// orientation disagrees with its ratio.
    /// </remarks>
    ReverseSplit = 2,

    /// <summary>A cash distribution, including a special dividend.</summary>
    CashDistribution = 3,

    /// <summary>A stock distribution.</summary>
    StockDistribution = 4,

    /// <summary>A spin-off.</summary>
    SpinOff = 5,

    /// <summary>Conversion of the security in a merger.</summary>
    MergerConversion = 6,

    /// <summary>Cancellation of the security.</summary>
    SecurityCancellation = 7,
}
