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

    /// <summary>True only for a test-only fixture.</summary>
    public bool IsTestOnlyFixture => Basis == PaperEligibilityBasis.TestOnlyComplianceFixture;

    /// <summary>The answer for every real security today.</summary>
    public static PaperExecutionEligibility BlockedFinalShariahUnresolved(SecurityId securityId) => new(
        securityId,
        eligible: false,
        PaperEligibilityBasis.BlockedFinalShariahExecutionEligibilityUnresolved,
        "Final execution-grade Shari'ah eligibility is unresolved: ownership-derived non-permissible income needs a "
        + "qualified external ruling. Owner research interpretations, risk acceptance, scores and rankings are not eligibility.");

    /// <summary>Test-only. Internal; visible only to test assemblies.</summary>
    internal static PaperExecutionEligibility TestOnlyFixture(SecurityId securityId) =>
        new(securityId, eligible: true, PaperEligibilityBasis.TestOnlyComplianceFixture, "test-only compliance fixture");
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
