using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// The V3 total-debt evidence policy, as a sealed definition with a digest.
/// </summary>
/// <remarks>
/// <para>
/// <strong>V3 governs evidence; it does not remap concepts.</strong> The four canonical concepts,
/// the V1 preference between the two direct totals, and the one V2 calculated formula are unchanged
/// and bound through the V2 digest. What V3 adds is which evidence may answer at a cutoff: a
/// contradiction refuses, newer incomplete evidence supersedes an older total, and the evidence
/// universe is every consolidated-scope canonical fact already held, judged per filing and date.
/// </para>
/// <para>
/// <strong>V1 and V2 are untouched.</strong> <see cref="TotalDebtDefinition"/> is not edited; its
/// digests are pinned by test, and this definition names the V2 digest as its predecessor.
/// </para>
/// </remarks>
public static class TotalDebtEvidencePolicy
{
    /// <summary>The schema the V3 policy is hashed under.</summary>
    public const string V3Schema = "shar-data-1c-g-total-debt-evidence-policy@3";

    /// <summary>The V2 definition digest SHAR-DATA-1C-R sealed.</summary>
    public const string V2SealedDigest = "a9e2182a39c62310388e4d55555a9578c9a24952e16ebab8136527ff3c946162";

    /// <summary>The V2 result digest SHAR-DATA-1C-R sealed.</summary>
    public const string V2SealedResultDigest = "b25121c557b0cd863f05d4489822079b82d0511dcb74cfe1ac8b74e44e0d5b9c";

    /// <summary>The V3 policy.</summary>
    public static IReadOnlyList<string> V3Lines { get; } =
    [
        "version=3",
        "predecessor=" + V2SealedDigest,
        "policy=" + DebtEvidencePolicyV3.PolicyId,
        "reader=" + CanonicalDebtEvidenceReader.ReaderId,
        "concepts=DebtLongtermAndShorttermCombinedAmount,LongTermDebt,LongTermDebtCurrent,LongTermDebtNoncurrent",
        "evidence-universe=held-inline-xbrl-filings+held-sec-companyfacts",
        "scope=filing:no-explicit-or-typed-member,us-gaap-namespace,single-iso4217-unit,instant;companyfacts:measured-consolidated",
        "publication=filing:acceptance-instant;companyfacts:filed-date-midnight-utc;state:earliest",
        "state=one-filing,one-instant",
        "direct-precedence=DebtLongtermAndShorttermCombinedAmount-then-LongTermDebt,per-filing-and-instant",
        "calculated=LongTermDebtCurrent+LongTermDebtNoncurrent,only-without-direct,same-filing,same-instant,same-currency,sum>0",
        "contained-components=combined:{LongTermDebt,LongTermDebtCurrent,LongTermDebtNoncurrent};long-term:{LongTermDebtCurrent,LongTermDebtNoncurrent}",
        "contradiction-strong=direct<contained-component beyond precision=>CanonicalDebtConflict",
        "contradiction-complete=long-term!=current+noncurrent or combined<current+noncurrent beyond precision=>CanonicalDebtConflict",
        "corroboration=direct consistent with complete components=>direct selected,calculated retained as corroboration,never summed",
        "precision=stated-decimals:half-unit;absent:face-value-exact,widest-bound=trailing-zero-rounding;conflict-if-widest-inconsistent;PrecisionUnresolved-if-only-face-value-inconsistent",
        "no-tolerance-chosen=true",
        "outcome-aware-resolution=forbidden:no-larger-no-smaller-no-average-no-pass-or-fail-preference",
        "zero-total=refused-as-sealed-in-v1,both-evidence-families",
        "selection=latest-instant-carrying-any-canonical-evidence;newest-publication-day-wins",
        "supersession=latest-instant-without-a-total-while-an-older-total-exists=>SupersededByNewerIncompleteDebtEvidence",
        "supersession-requires=canonical-evidence-at-a-newer-instant;filing-existence-alone-never-supersedes",
        "temporal=evidence-published-at-or-before-cutoff-only;later-resolution-applies-forward-only",
        "statuses=SelectedDirect,SelectedCalculated,CanonicalDebtConflict,SupersededByNewerIncompleteDebtEvidence,ConflictingFacts,NoDebtEvidence,NotYetPublished,ContextAmbiguous,PrecisionUnresolved,IncompleteDebtEvidenceOnly",
    ];

    /// <summary>The V3 policy digest.</summary>
    public static string V3Digest => TotalDebtDefinition.Digest(V3Schema, V3Lines);
}
