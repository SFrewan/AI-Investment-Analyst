using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Abstractions;

/// <summary>Reads corporate-action claims. Read-only, deliberately.</summary>
/// <remarks>
/// <para>
/// <strong>There is no write method here, and its absence is a decision rather than an
/// omission.</strong> Recording a corporate action is a domain write that moves a price series, so
/// it belongs behind the existing safety seam - proposal, gateway, policy, kill switch, idempotency,
/// audit, authorisation - and not behind a repository method any caller could reach. The persistence
/// guard already refuses to commit one without an authorisation window, so there is no side door to
/// close; what remains is to build the front door properly, which is its own stage.
/// </para>
/// <para>
/// <strong>Every read is as-at an instant, and every one filters on publication.</strong> There is
/// no overload that returns "the current actions", because there is no such thing that is safe to
/// ask for: a caller that wanted the latest would get a split published yesterday when
/// reconstructing a year ago, which is precisely the look-ahead the point-in-time rule exists to
/// prevent. Filtering on the effective date instead of the published instant is the same bug wearing
/// a different name.
/// </para>
/// <para>
/// <strong>No lookup takes a ticker.</strong> A ticker is not an identity and is rewritten by the
/// very events these rows describe. A caller holding a symbol resolves it to a
/// <see cref="SecurityId"/> through the reference model's point-in-time resolution first, which is
/// itself an as-at question - the symbol that means one security today may have meant another in
/// 2021.
/// </para>
/// </remarks>
public interface ICorporateActionReader
{
    /// <summary>
    /// Every claim about a security that had been published by <paramref name="knownAtUtc"/>.
    /// </summary>
    /// <remarks>
    /// Includes claims that have since been superseded, because at
    /// <paramref name="knownAtUtc"/> they had not been - reconstructing what was believed then is
    /// the whole point. Use <see cref="SupersessionChainAsync"/> to see what replaced what.
    /// </remarks>
    Task<IReadOnlyList<CorporateAction>> AsKnownAtAsync(
        SecurityId securityId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims about a security taking effect within an inclusive date range, as known at an instant.
    /// </summary>
    /// <remarks>
    /// Two different time axes in one query, and both are needed: the range selects which events are
    /// being asked about, and <paramref name="knownAtUtc"/> selects which claims the caller is
    /// allowed to have seen.
    /// </remarks>
    Task<IReadOnlyList<CorporateAction>> EffectiveBetweenAsync(
        SecurityId securityId,
        DateOnly fromInclusive,
        DateOnly toInclusive,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The claims that supersede <paramref name="corporateActionId"/>, directly or transitively, in
    /// the order they were published.
    /// </summary>
    /// <remarks>
    /// A chain rather than a single successor: a correction can itself be corrected. It can also
    /// branch, because two sources may each correct the same claim, and both corrections are
    /// evidence - so this returns everything downstream rather than assuming one line.
    /// </remarks>
    Task<IReadOnlyList<CorporateAction>> SupersessionChainAsync(
        CorporateActionId corporateActionId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims about a security for the same kind and effective date that came from more than one
    /// source, as known at an instant.
    /// </summary>
    /// <remarks>
    /// The disagreements, surfaced rather than resolved. This deliberately does not pick a winner:
    /// the architecture defines no source-precedence policy, and inventing one here would discard
    /// evidence the platform paid to acquire.
    /// </remarks>
    Task<IReadOnlyList<CorporateAction>> ConflictingAsync(
        SecurityId securityId,
        DateTime knownAtUtc,
        CancellationToken cancellationToken = default);
}
