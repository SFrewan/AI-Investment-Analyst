using AI.Investment.Domain.Companies;

namespace AI.Investment.Application.Evidence;

/// <summary>Why filing evidence did not bind to a company. Exactly one reason, never a default.</summary>
public enum CompanyLinkFailure
{
    /// <summary>Not a failure.</summary>
    None = 0,

    /// <summary>No CIK was supplied.</summary>
    MissingCik = 1,

    /// <summary>A CIK was supplied that is not ten digits.</summary>
    InvalidCik = 2,

    /// <summary>The document's tagged CIK and its subject CIK disagree. Neither is preferred.</summary>
    ConflictingCik = 3,

    /// <summary>No held company carries this CIK.</summary>
    NoCompany = 4,

    /// <summary>More than one held company claims this CIK. The database refuses this; the rule does too.</summary>
    ConflictingIdentity = 5,
}

/// <summary>A bound company, or the one reason there is none.</summary>
public sealed record CompanyLinkResult
{
    private CompanyLinkResult(CompanyId? companyId, CompanyLinkFailure failure)
    {
        CompanyId = companyId;
        Failure = failure;
    }

    public CompanyId? CompanyId { get; }

    public CompanyLinkFailure Failure { get; }

    public bool IsResolved => CompanyId is not null;

    internal static CompanyLinkResult Resolved(CompanyId companyId) => new(companyId, CompanyLinkFailure.None);

    internal static CompanyLinkResult Unresolved(CompanyLinkFailure failure) => new(null, failure);
}

/// <summary>
/// Binds filing evidence to a company by exact CIK, and by nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>CIK is the company's identity, and the only one used.</strong> The domain keeps CIK on
/// <see cref="Company"/> alone; this rule reads it there. There is no parameter for a name, a ticker, a
/// vendor symbol or a file number, so no such linkage can be expressed, fuzzy or otherwise.
/// </para>
/// <para>
/// <strong>Two sources of the CIK must agree.</strong> The document subject names the filer, and the
/// cover may tag one too. When both are present and differ, the result is unresolved: preferring either
/// would decide which of two conflicting statements is true, and that is not this rule's decision.
/// </para>
/// <para>
/// <strong>It creates nothing.</strong> A missing company stays missing, and no security is created or
/// consulted: a company binding is sufficient for an issuer event and never for a security.
/// </para>
/// </remarks>
public static class CompanyCikLinkage
{
    /// <summary>Binds a parsed document: subject CIK, corroborated by the cover CIK when the cover tags one.</summary>
    public static CompanyLinkResult Link(FilingDocumentEvidence evidence, IEnumerable<Company> companies)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        return Link(evidence.Key.Cik, evidence.Cover.CentralIndexKey, companies);
    }

    /// <summary>Binds a CIK, optionally corroborated by a second statement of it.</summary>
    public static CompanyLinkResult Link(string? cik, string? corroboratingCik, IEnumerable<Company> companies)
    {
        ArgumentNullException.ThrowIfNull(companies);

        if (string.IsNullOrWhiteSpace(cik))
        {
            return CompanyLinkResult.Unresolved(CompanyLinkFailure.MissingCik);
        }

        if (!Cik.TryCreate(cik, out var subject))
        {
            return CompanyLinkResult.Unresolved(CompanyLinkFailure.InvalidCik);
        }

        if (!string.IsNullOrWhiteSpace(corroboratingCik))
        {
            if (!Cik.TryCreate(corroboratingCik, out var corroborating) || corroborating != subject)
            {
                return CompanyLinkResult.Unresolved(CompanyLinkFailure.ConflictingCik);
            }
        }

        var matches = companies
            .Where(c => c.Cik is not null && c.Cik == subject)
            .Select(c => c.Id)
            .Distinct()
            .ToList();

        return matches.Count switch
        {
            0 => CompanyLinkResult.Unresolved(CompanyLinkFailure.NoCompany),
            1 => CompanyLinkResult.Resolved(matches[0]),
            _ => CompanyLinkResult.Unresolved(CompanyLinkFailure.ConflictingIdentity),
        };
    }
}
