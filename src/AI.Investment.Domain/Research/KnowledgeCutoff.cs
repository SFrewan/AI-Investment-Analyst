using System.Globalization;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research;

/// <summary>
/// The instant a research run is allowed to know things up to, and not past.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This type exists because of a name collision that would otherwise cause the exact bug it
/// prevents.</strong> <c>Provenance.AsOfUtc</c> means "the period this value describes" - the end of
/// the quarter a revenue figure is about. A research cutoff is a completely different thing: the
/// moment a hypothetical observer stands at, beyond which nothing may be known. Both have been called
/// "as of" in ordinary speech, and filtering on the first while believing you filtered on the second
/// is look-ahead bias in its purest form: a Q4 figure would be admitted into a January snapshot
/// because its <em>period</em> ended before January, even though it was not published until March.
/// </para>
/// <para>
/// Giving the cutoff its own name and its own type makes that confusion a compile error rather than a
/// silently profitable backtest. Nothing in this namespace calls a cutoff "as of".
/// </para>
/// <para>
/// <strong>UTC only.</strong> A local instant is ambiguous twice a year, and a research cutoff that
/// means two different moments is not a cutoff. The constructor refuses anything else rather than
/// converting, because a caller that passed a local time asked a different question from the one it
/// thinks it asked.
/// </para>
/// </remarks>
public sealed record KnowledgeCutoff
{
    private KnowledgeCutoff(DateTime instantUtc) => InstantUtc = instantUtc;

    /// <summary>The instant, in UTC.</summary>
    public DateTime InstantUtc { get; }

    /// <summary>Creates a cutoff, or refuses a non-UTC instant.</summary>
    public static KnowledgeCutoff At(DateTime instantUtc)
    {
        if (instantUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(instantUtc),
                $"A research knowledge cutoff must be UTC (DateTimeKind.Utc). Received Kind={instantUtc.Kind}. "
                + "A local cutoff is ambiguous twice a year and would silently mean two different instants.");
        }

        return new KnowledgeCutoff(instantUtc);
    }

    /// <summary>
    /// Whether something published at this instant was knowable by the cutoff.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Inclusive at the boundary, deliberately.</strong> A datum published at exactly the
    /// cutoff instant was knowable at the cutoff: the observer standing at that moment can see it.
    /// Exclusive would be defensible too, but only one of them can be right, and an unstated choice
    /// is the one that drifts between implementations. It is stated here, and tested at the boundary
    /// from both sides.
    /// </para>
    /// <para>
    /// The comparison is on <c>PublishedAtUtc</c> and nothing else. Not the period described, not
    /// when this system retrieved it, and not when the row was inserted.
    /// </para>
    /// </remarks>
    public bool Admits(DateTime publishedAtUtc) => publishedAtUtc <= InstantUtc;

    /// <summary>The canonical text used in every digest. Round-trip precision, UTC, no locale.</summary>
    public string Canonical() => InstantUtc.ToString("O", CultureInfo.InvariantCulture);

    public override string ToString() => Canonical();
}
