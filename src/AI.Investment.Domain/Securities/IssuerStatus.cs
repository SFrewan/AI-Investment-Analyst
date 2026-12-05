namespace AI.Investment.Domain.Securities;

/// <summary>
/// INSTRUMENT-CLASS-FOUNDATION (D-ICF-7 / D-ICF-7A Option B): the status of the ISSUER or vehicle, kept separate from the
/// instrument STRUCTURE in <see cref="InstrumentClass"/>. A "Common Stock" title cannot exclude REIT, fund, BDC or
/// depositary-vehicle status, so structure never implies eligibility; this status is judged by its own fail-closed gate.
/// </summary>
public enum IssuerStatus
{
    /// <summary>Not evidenced. The default; NotEvaluable - never a pass.</summary>
    Unknown = 0,

    /// <summary>An operating company with none of the statuses below. The only status that can pass.</summary>
    OperatingCompany = 1,

    Reit = 2,
    Fund = 3,
    BusinessDevelopmentCompany = 4,
    DepositaryVehicle = 5,
    Other = 6,
}

/// <summary>
/// One digest-verified issuer-status fact as of its publication instant. <see cref="PublishedAtUtc"/> is the SEC acceptance
/// instant (or equivalent); a fact without one is untimed and can never pass. <see cref="DigestVerified"/> is the caller's
/// statement that the evidence object re-hashed to <see cref="EvidenceDigest"/> - the gate refuses anything else.
/// </summary>
public sealed record IssuerStatusFact(IssuerStatus Status, DateTime PublishedAtUtc, string EvidenceDigest, bool DigestVerified);

/// <summary>
/// The issuer-status rule (D-ICF-7A Option B). Pure and deterministic; it has no switch, no override and no configuration.
/// </summary>
public static class IssuerStatusPolicy
{
    /// <summary>Reasons, as stable strings.</summary>
    public const string NotEvidenced = "IssuerStatusNotEvidenced";
    public const string Untimed = "IssuerStatusEvidenceUntimed";
    public const string Untrusted = "IssuerStatusEvidenceUntrusted";
    public const string Contradictory = "IssuerStatusContradictory";
    public const string UnknownStated = "IssuerStatusUnknown";
    public const string Supported = "IssuerStatusOperatingCompany";
    public const string UnsupportedPrefix = "IssuerStatusUnsupported";

    /// <summary>
    /// The verdict at <paramref name="cutoffUtc"/>: null = NotEvaluable, true = pass, false = refused, with the reason.
    /// Only facts published at or before the cut-off are admissible; a later fact can neither accept nor refuse an earlier
    /// evaluation. Among admissible facts any untimed or unverified fact refuses, any disagreement refuses, and the
    /// remaining single status decides.
    /// </summary>
    public static (bool? Pass, string Reason) Judge(IReadOnlyCollection<IssuerStatusFact>? facts, DateTime cutoffUtc)
    {
        if (facts is null || facts.Count == 0)
        {
            return (null, NotEvidenced);
        }

        if (facts.Any(f => f.PublishedAtUtc == default || f.PublishedAtUtc.Kind != DateTimeKind.Utc))
        {
            return (false, Untimed);
        }

        var admissible = facts.Where(f => f.PublishedAtUtc <= cutoffUtc).ToList();

        if (admissible.Count == 0)
        {
            return (null, NotEvidenced);
        }

        if (admissible.Any(f => !f.DigestVerified || !IsDigest(f.EvidenceDigest)))
        {
            return (false, Untrusted);
        }

        var statuses = admissible.Select(f => f.Status).Distinct().ToList();

        if (statuses.Count > 1)
        {
            return (false, Contradictory);
        }

        return statuses[0] switch
        {
            IssuerStatus.OperatingCompany => (true, Supported),
            IssuerStatus.Unknown => (null, UnknownStated),
            var s => (false, UnsupportedPrefix + s),
        };
    }

    private static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
