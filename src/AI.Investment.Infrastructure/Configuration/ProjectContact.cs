using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace AI.Investment.Infrastructure.Configuration;

/// <summary>PAPER-REAL-READINESS-1: whether an outbound provider's identifying contact is a usable, non-personal project contact.</summary>
public enum ProjectContactStatus
{
    Unknown = 0,

    /// <summary>A project name and a project mailbox (and, when given, a matching https project website).</summary>
    Configured = 1,

    /// <summary>The name or the contact address is absent. The provider is not registered.</summary>
    Missing = 2,

    /// <summary>The address is not an e-mail address, the website is not an absolute https URL, or the name carries an address.</summary>
    Invalid = 3,

    /// <summary>The address is on a public personal-mailbox domain. A person's mailbox is never a project contact.</summary>
    PersonalMailboxDomain = 4,

    /// <summary>The address's domain is not the project website's domain.</summary>
    WebsiteDomainMismatch = 5,
}

/// <summary>A status and a machine-readable reason. Neither ever contains the configured value.</summary>
public sealed record ProjectContactEvaluation(ProjectContactStatus Status, string Reason)
{
    public bool Configured => Status == ProjectContactStatus.Configured;
}

/// <summary>
/// PAPER-REAL-READINESS-1 (closes ExternalHttpPersonalContactConfiguration in code): the contact an outbound provider sends
/// must be a NON-PERSONAL project contact - a project name and a project mailbox - supplied by configuration (environment
/// variables, user-secrets or a deployment configuration provider), never by source code. There is no fallback of any
/// kind: not the developer's address, not the operating-system user, not the git identity, not a machine name. A missing,
/// invalid or personal-mailbox contact fails closed: the provider is not registered and the gateway refuses with a named
/// reason. Deterministic rules only; no value is ever logged or echoed.
/// </summary>
public static class ProjectContactPolicy
{
    /// <summary>Public mailbox providers whose addresses belong to people, not projects. Compared case-insensitively.</summary>
    public static IReadOnlySet<string> PersonalMailboxDomains { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com", "yahoo.com", "ymail.com", "icloud.com",
        "me.com", "mac.com", "aol.com", "proton.me", "protonmail.com", "pm.me", "gmx.com", "gmx.net", "gmx.de", "mail.com",
        "yandex.com", "yandex.ru", "zoho.com", "qq.com", "163.com", "126.com", "hey.com", "fastmail.com", "tutanota.com",
    };

    /// <summary>The only project name the owner-approved mailbox exception accepts.</summary>
    public const string OwnerApprovedProjectName = "AI Investment Analyst";

    /// <summary>The digest that approves one exact mailbox: SHA-256, lower-case hex, of the trimmed lower-case address.</summary>
    public static string MailboxDigest(string contactEmail)
    {
        ArgumentNullException.ThrowIfNull(contactEmail);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contactEmail.Trim().ToLowerInvariant()))).ToLowerInvariant();
    }

    /// <param name="ownerApprovedMailboxSha256">
    /// SEC-TARGETED-ACQUISITION-1, owner decision of 2026-12-07: the digest of one dedicated project mailbox on a public mailbox
    /// domain. From configuration only, never source. It approves that exact address under
    /// <see cref="OwnerApprovedProjectName"/> and nothing else; every other rule still applies.
    /// </param>
    public static ProjectContactEvaluation Evaluate(string? projectName, string? contactEmail, string? projectWebsite = null, string? ownerApprovedMailboxSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            return new(ProjectContactStatus.Missing, "project-contact.name-missing");
        }

        if (string.IsNullOrWhiteSpace(contactEmail))
        {
            return new(ProjectContactStatus.Missing, "project-contact.email-missing");
        }

        if (projectName.Contains('@', StringComparison.Ordinal))
        {
            return new(ProjectContactStatus.Invalid, "project-contact.name-carries-address");
        }

        if (!MailAddress.TryCreate(contactEmail.Trim(), out var address) || !string.Equals(address.Address, contactEmail.Trim(), StringComparison.Ordinal)
            || !address.Host.Contains('.', StringComparison.Ordinal))
        {
            return new(ProjectContactStatus.Invalid, "project-contact.email-invalid");
        }

        var domain = address.Host.ToLowerInvariant();

        var ownerApproved = string.Equals(projectName, OwnerApprovedProjectName, StringComparison.Ordinal)
            && string.Equals(ownerApprovedMailboxSha256, MailboxDigest(contactEmail), StringComparison.Ordinal);

        if (!ownerApproved && (PersonalMailboxDomains.Any(d => domain == d || domain.EndsWith("." + d, StringComparison.Ordinal)) || domain.StartsWith("gmx.", StringComparison.Ordinal)
            || domain.StartsWith("yahoo.", StringComparison.Ordinal) || domain.StartsWith("hotmail.", StringComparison.Ordinal)))
        {
            return new(ProjectContactStatus.PersonalMailboxDomain, "project-contact.personal-mailbox-domain");
        }

        if (!string.IsNullOrWhiteSpace(projectWebsite))
        {
            if (!Uri.TryCreate(projectWebsite, UriKind.Absolute, out var website) || website.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(website.UserInfo) || !string.IsNullOrEmpty(website.Query))
            {
                return new(ProjectContactStatus.Invalid, "project-contact.website-invalid");
            }

            var host = website.Host.ToLowerInvariant();

            if (!(host == domain || host.EndsWith("." + domain, StringComparison.Ordinal) || domain.EndsWith("." + host, StringComparison.Ordinal)))
            {
                return new(ProjectContactStatus.WebsiteDomainMismatch, "project-contact.website-domain-mismatch");
            }
        }

        return new(ProjectContactStatus.Configured, "project-contact.configured");
    }
}
