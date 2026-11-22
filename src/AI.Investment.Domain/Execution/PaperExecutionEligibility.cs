using AI.Investment.Domain.Securities;

namespace AI.Investment.Domain.Execution;

/// <summary>Why a security is, or is not, eligible for paper execution.</summary>
public enum PaperEligibilityBasis
{
    Unknown = 0,

    /// <summary>Final execution-grade Shari'ah eligibility is unresolved: ownership-derived NPI authority is pending external review.</summary>
    BlockedFinalShariahExecutionEligibilityUnresolved = 1,

    /// <summary>A test-only compliance fixture. Exercises paper mechanics; produced only by test assemblies.</summary>
    TestOnlyComplianceFixture = 2,

    /// <summary>
    /// PAPER-ENABLEMENT-1: an instrument declared for the ControlledPaperEnvironment only. Its identity is reserved (see
    /// <see cref="ControlledPaperInstrument"/>) and can never be a security of the security master. It exercises paper
    /// mechanics; it is not, and can never satisfy, final execution-grade Shari'ah eligibility of a real security.
    /// </summary>
    ControlledPaperDeclaredInstrument = 3,
}

/// <summary>
/// The paper path's eligibility answer for one security. An eligible answer can be built only through the
/// internal test-fixture factory, which no production assembly can reach - the fixtures themselves live in
/// the test projects, as for every synthetic artefact in this repository.
/// </summary>
public sealed record PaperExecutionEligibility
{
    private PaperExecutionEligibility(SecurityId securityId, bool eligible, PaperEligibilityBasis basis, string reason)
    {
        SecurityId = securityId;
        Eligible = eligible;
        Basis = basis;
        Reason = reason;
    }

    public SecurityId SecurityId { get; }

    public bool Eligible { get; }

    public PaperEligibilityBasis Basis { get; }

    public string Reason { get; }

    /// <summary>True only for an instrument declared for the controlled paper environment.</summary>
    public bool IsControlledPaperInstrument => Basis == PaperEligibilityBasis.ControlledPaperDeclaredInstrument;
    /// <summary>True only for a test-only fixture.</summary>
    public bool IsTestOnlyFixture => Basis == PaperEligibilityBasis.TestOnlyComplianceFixture;

    /// <summary>The answer for every real security today.</summary>
    public static PaperExecutionEligibility BlockedFinalShariahUnresolved(SecurityId securityId) => new(
        securityId,
        eligible: false,
        PaperEligibilityBasis.BlockedFinalShariahExecutionEligibilityUnresolved,
        "Final execution-grade Shari'ah eligibility is unresolved: ownership-derived non-permissible income needs a "
        + "qualified external ruling. Owner research interpretations, risk acceptance, scores and rankings are not eligibility.");

    /// <summary>
    /// PAPER-ENABLEMENT-1: eligible for paper mechanics because the instrument is declared for the controlled paper
    /// environment. Only a <see cref="ControlledPaperInstrument"/> can be passed, and only a reserved identity can be one.
    /// </summary>
    public static PaperExecutionEligibility DeclaredControlledPaperInstrument(ControlledPaperInstrument instrument)
    {
        ArgumentNullException.ThrowIfNull(instrument);

        return new(instrument.SecurityId, eligible: true, PaperEligibilityBasis.ControlledPaperDeclaredInstrument,
            "declared controlled-paper instrument " + instrument.DisplaySymbol + "; not a real security and not final Shari'ah eligibility");
    }
    /// <summary>Test-only. Internal; visible only to test assemblies.</summary>
    internal static PaperExecutionEligibility TestOnlyFixture(SecurityId securityId) =>
        new(securityId, eligible: true, PaperEligibilityBasis.TestOnlyComplianceFixture, "test-only compliance fixture");
}

/// <summary>
/// PAPER-ENABLEMENT-1: an instrument that exists only in the ControlledPaperEnvironment. Its SecurityId is RESERVED:
/// <c>c0a7ed00-0000-0000-0000-</c> followed by twelve hex digits, which is a version-0, variant-0 GUID. Every security
/// the platform mints is <see cref="SecurityId.New"/> - a random version-4 GUID - so no security of the security master
/// can ever carry a reserved identity, and no reserved identity can ever be a real security. A display symbol and name
/// are labels; the SecurityId is the identity.
/// </summary>
public sealed record ControlledPaperInstrument
{
    public const string ReservedPrefix = "c0a7ed00-0000-0000-0000-";

    private ControlledPaperInstrument(SecurityId securityId, string displaySymbol, string displayName)
    {
        SecurityId = securityId;
        DisplaySymbol = displaySymbol;
        DisplayName = displayName;
    }

    public SecurityId SecurityId { get; }

    public string DisplaySymbol { get; }

    public string DisplayName { get; }

    /// <summary>True only for the reserved identity family; never for a version-4 GUID.</summary>
    public static bool IsReservedIdentity(SecurityId securityId) =>
        securityId.Value.ToString("D").StartsWith(ReservedPrefix, StringComparison.Ordinal) && securityId.Value.ToString("D") != ReservedPrefix + "000000000000";

    /// <summary>Declares one instrument. Refuses any identity outside the reserved family.</summary>
    public static ControlledPaperInstrument Declare(SecurityId securityId, string displaySymbol, string displayName)
    {
        if (!IsReservedIdentity(securityId))
        {
            throw new Exceptions.DomainValidationException(nameof(securityId),
                $"{securityId.Value:D} is not a reserved controlled-paper identity ({ReservedPrefix}<12 hex>); a real security can never be declared.");
        }

        if (string.IsNullOrWhiteSpace(displaySymbol) || string.IsNullOrWhiteSpace(displayName))
        {
            throw new Exceptions.DomainValidationException(nameof(displaySymbol), "A declared instrument needs a display symbol and a display name.");
        }

        return new ControlledPaperInstrument(securityId, displaySymbol.Trim(), displayName.Trim());
    }
}
/// <summary>Answers paper eligibility for a security.</summary>
public interface IPaperExecutionEligibility
{
    PaperExecutionEligibility Evaluate(SecurityId securityId);
}

/// <summary>
/// The only production eligibility source. It blocks every security, because no final execution-grade Shari'ah
/// eligibility exists while ownership-derived NPI authority awaits a qualified external reviewer.
/// </summary>
public sealed class FinalShariahExecutionEligibilityGate : IPaperExecutionEligibility
{
    public PaperExecutionEligibility Evaluate(SecurityId securityId) => PaperExecutionEligibility.BlockedFinalShariahUnresolved(securityId);
}
