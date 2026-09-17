using System.Globalization;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// A split ratio as the source stated it: two exact halves, never a quotient.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because dividing is lossy and the division already happened once.</strong> The
/// <c>corporate-action@1</c> candidate carries <c>RatioNewSharesPerOldShare</c> - a single decimal -
/// and the legacy normaliser produced it by dividing the vendor's two halves. Measured over the 95
/// held split observations, 21 of them no longer represent the archived ratio exactly: the vendor
/// said <c>1.000000/22.000000</c> and the store holds <c>0.0454545454545455</c>, which multiplied by
/// 22 is not 1. Those 21 cannot be recovered by arithmetic, only by rounding, and rounding is what
/// the reproduction gate forbids.
/// </para>
/// <para>
/// <strong>The halves are taken from the archived document, never reconstructed.</strong> A
/// reconstruction would have to guess the denominator from the quotient, which is exactly the step
/// that cannot be exact. Where the archive does not state halves, the candidate is refused rather
/// than estimated.
/// </para>
/// </remarks>
/// <param name="Numerator">New shares. Strictly positive, exactly as stated.</param>
/// <param name="Denominator">Old shares. Strictly positive, exactly as stated.</param>
public sealed record SplitRatioHalves(decimal Numerator, decimal Denominator)
{
    /// <summary>
    /// The format that removes a decimal's trailing zeros without touching a significant digit.
    /// </summary>
    private const string ScaleInsensitiveFormat = "0.############################";

    /// <summary>Whether the split reduces the share count. Derived, so it cannot contradict.</summary>
    public bool IsReverse => Numerator < Denominator;

    /// <summary>
    /// The canonical text, used in the <c>corporate-action@2</c> hash.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Scale-normalised, and deliberately NOT reduced.</strong> Trailing zeros carry no
    /// information, so <c>1.000000/22.000000</c>, <c>1.0/22.0</c> and <c>1/22</c> are the same
    /// statement and canonicalise identically - that is the equivalence §6 asks for, and it
    /// introduces no rounding because removing zeros after the last significant digit changes no
    /// value.
    /// </para>
    /// <para>
    /// <strong>Rational reduction is not applied</strong>, and the reason is source fidelity. A
    /// vendor that says <c>959692/319897</c> has said something specific; reducing it to whatever
    /// lowest-terms pair happens to fall out would record a statement nobody made, and two sources
    /// stating the same proportion in different terms would become indistinguishable in the
    /// evidence base. The economic question - "is this the same proportion?" - is answered
    /// separately by <see cref="HasSameProportionAs"/>, which cross-multiplies and therefore needs
    /// no reduction either. Source representation and canonical economic ratio are kept apart
    /// rather than collapsed.
    /// </para>
    /// </remarks>
    public string Canonical =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Numerator.ToString(ScaleInsensitiveFormat, CultureInfo.InvariantCulture)}/{Denominator.ToString(ScaleInsensitiveFormat, CultureInfo.InvariantCulture)}");

    /// <summary>Whether two statements express the same proportion. Cross-multiplied, exact.</summary>
    public bool HasSameProportionAs(SplitRatioHalves? other) =>
        other is not null && Numerator * other.Denominator == other.Numerator * Denominator;

    /// <summary>
    /// Reads the vendor's <c>"new/old"</c> text, or returns false. Never throws: a document that
    /// cannot be read is quarantined by its caller, not turned into an exception.
    /// </summary>
    public static bool TryParse(string? text, out SplitRatioHalves? halves)
    {
        halves = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var separator = text.IndexOf('/', StringComparison.Ordinal);

        if (separator <= 0 || separator == text.Length - 1)
        {
            return false;
        }

        if (!decimal.TryParse(text[..separator], NumberStyles.Number, CultureInfo.InvariantCulture, out var numerator)
            || !decimal.TryParse(text[(separator + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var denominator))
        {
            return false;
        }

        if (numerator <= 0m || denominator <= 0m || numerator == denominator)
        {
            return false;
        }

        halves = new SplitRatioHalves(numerator, denominator);

        return true;
    }

    public override string ToString() => Canonical;
}

/// <summary>Why a <c>corporate-action@2</c> candidate was refused.</summary>
public enum CorporateActionV2Refusal
{
    None = 0,
    MissingSecurityId = 1,
    MissingActionType = 2,
    MissingStatedEffectiveDate = 3,
    MissingSource = 4,
    MissingEvidenceContentHash = 5,

    /// <summary>A split without exact halves from the archive. Never estimated from a quotient.</summary>
    MissingOrInvalidRatioHalves = 6,

    /// <summary>The stated kind and the ratio's orientation disagree.</summary>
    OrientationContradictsRatio = 7,

    /// <summary>No archived document identity. @2 requires provenance to the bytes.</summary>
    MissingArchiveProvenance = 8,
}

/// <summary>
/// A proposed corporate action under <c>corporate-action@2</c>: lossless halves plus provenance.
/// </summary>
/// <remarks>
/// A sibling of <see cref="CorporateActionCandidate"/>, never a replacement. Every <c>@1</c>
/// candidate, rule and hash keeps working exactly as before; a reader of <c>@1</c> evidence is
/// unaffected by anything here.
/// </remarks>
public sealed record CorporateActionCandidateV2(
    SecurityId? SecurityId,
    CorporateActionType ActionType,
    SplitRatioHalves? Ratio,
    DateOnly? AnnouncedDate,
    DateOnly? EffectiveDate,
    DateOnly? RecordDate,
    DateOnly? PayableDate,
    SourceId? SourceId,
    string? SourceRecordId,
    ContentHash? EvidenceContentHash);

/// <summary>Accepted with its content hash, or refused with every reason.</summary>
public sealed record CorporateActionV2Verdict(
    bool IsAccepted,
    IReadOnlyList<CorporateActionV2Refusal> Refusals,
    ContentHash? ContentHash);

/// <summary>
/// The <c>corporate-action@2</c> contract: validation and hashing only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A separate hash domain, and that is the point of the version.</strong> The header line
/// differs from <c>@1</c>'s, so no <c>@2</c> hash can collide with an <c>@1</c> hash even over
/// otherwise identical content, and neither version's hashes move when the other changes. <c>@1</c>
/// remains independently verifiable; a regression test pins representative <c>@1</c> hashes.
/// </para>
/// <para>
/// The hash binds every semantically relevant field, including <strong>both halves</strong> - so a
/// changed numerator or denominator is a different claim with a different hash, which is precisely
/// what <c>@1</c> could not express.
/// </para>
/// </remarks>
public static class CorporateActionV2Rule
{
    /// <summary>The content-hash scheme's header line. Distinct from <c>@1</c>'s.</summary>
    public const string ContentHashHeader = "corporate-action@2";

    /// <summary>Whether this kind restates a price series under the sealed Gate-6 V1 rule.</summary>
    public static bool IsSplit(CorporateActionType type) =>
        type is CorporateActionType.Split or CorporateActionType.ReverseSplit;

    public static CorporateActionV2Verdict Validate(CorporateActionCandidateV2 candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var refusals = new List<CorporateActionV2Refusal>();

        if (candidate.SecurityId is not { } securityId || securityId.Value == Guid.Empty)
        {
            refusals.Add(CorporateActionV2Refusal.MissingSecurityId);
        }

        if (candidate.ActionType == CorporateActionType.Unknown || !Enum.IsDefined(candidate.ActionType))
        {
            refusals.Add(CorporateActionV2Refusal.MissingActionType);
        }

        if (candidate.EffectiveDate is null)
        {
            refusals.Add(CorporateActionV2Refusal.MissingStatedEffectiveDate);
        }

        if (candidate.SourceId is null)
        {
            refusals.Add(CorporateActionV2Refusal.MissingSource);
        }

        if (candidate.EvidenceContentHash is null)
        {
            refusals.Add(CorporateActionV2Refusal.MissingEvidenceContentHash);
        }

        if (string.IsNullOrWhiteSpace(candidate.SourceRecordId))
        {
            refusals.Add(CorporateActionV2Refusal.MissingArchiveProvenance);
        }

        if (IsSplit(candidate.ActionType))
        {
            if (candidate.Ratio is not { } ratio
                || ratio.Numerator <= 0m
                || ratio.Denominator <= 0m
                || ratio.Numerator == ratio.Denominator)
            {
                refusals.Add(CorporateActionV2Refusal.MissingOrInvalidRatioHalves);
            }
            else if ((candidate.ActionType == CorporateActionType.ReverseSplit) != ratio.IsReverse)
            {
                // The label must agree with the halves. A "reverse" split whose ratio multiplies
                // shares is a contradiction, and storing it would leave something downstream to
                // decide which half of the row to believe.
                refusals.Add(CorporateActionV2Refusal.OrientationContradictsRatio);
            }
        }
        else if (candidate.Ratio is not null)
        {
            refusals.Add(CorporateActionV2Refusal.MissingOrInvalidRatioHalves);
        }

        return refusals.Count > 0
            ? new CorporateActionV2Verdict(false, refusals, null)
            : new CorporateActionV2Verdict(true, [], ComputeHash(candidate));
    }

    /// <summary>
    /// The <c>@2</c> content hash. Deterministic, ordinal, invariant-culture.
    /// </summary>
    public static ContentHash ComputeHash(CorporateActionCandidateV2 candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var builder = new StringBuilder();

        builder.Append(ContentHashHeader).Append('\n');
        builder.Append(candidate.SecurityId?.Value.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty).Append('');
        builder.Append(candidate.ActionType.ToString()).Append('');
        builder.Append(candidate.Ratio?.Canonical ?? string.Empty).Append('');
        builder.Append(Format(candidate.AnnouncedDate)).Append('');
        builder.Append(Format(candidate.EffectiveDate)).Append('');
        builder.Append(Format(candidate.RecordDate)).Append('');
        builder.Append(Format(candidate.PayableDate)).Append('');
        builder.Append(candidate.SourceId?.Value ?? string.Empty).Append('');
        builder.Append(candidate.SourceRecordId ?? string.Empty).Append('');
        builder.Append(candidate.EvidenceContentHash?.Value ?? string.Empty);

        return ContentHash.Compute(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static string Format(DateOnly? date) =>
        date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
}
