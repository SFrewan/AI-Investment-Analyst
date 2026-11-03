using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-DEPLOY-REVIEW-1: where migration 16 may be applied. A target's class is declared by whoever runs the
/// deployment; it is never inferred from a database name, and a name that contradicts the declared class refuses.
/// </summary>
public enum DeploymentTargetClass
{
    Unknown = 0,

    /// <summary>ai_investment. Not authorised: the manifest says ProductionApplyAuthorized = false.</summary>
    Production = 1,

    /// <summary>A dedicated non-production paper environment. Rehearsal only until a rollout is separately authorised.</summary>
    ControlledPaperEnvironment = 2,

    /// <summary>A *_tests database. Its fixtures migrate it; a deployment does not.</summary>
    TestDatabase = 3,

    /// <summary>A throwaway clone created for one rehearsal, with a name only a rehearsal mints.</summary>
    DisposableClone = 4,
}

/// <summary>Everything a deployment preflight is decided on. Facts only - measured, not asserted by the caller's hope.</summary>
public sealed record PaperDeploymentEvidence(
    DeploymentTargetClass TargetClass,
    string DatabaseName,
    bool ProductionApplyAuthorized,
    bool ControlledEnvironmentRolloutAuthorized,
    string ManifestMigrationSha256,
    string ActualMigrationSha256,
    string ManifestDesignerSha256,
    string ActualDesignerSha256,
    int AppliedMigrations,
    string? LastAppliedMigration,
    long PositionEventRows,
    bool LedgerConsistent,
    string? BackupSha256,
    bool BackupRestoreVerified);

/// <summary>
/// PAPER-DEPLOY-REVIEW-1: the deterministic go / no-go for applying migration 16 to one target. Pure: it reads nothing,
/// connects to nothing and decides nothing beyond the refusals it returns. An empty list is the only "go".
/// </summary>
/// <remarks>
/// Every refusal is independent and all are reported, so an operator sees the whole gap at once rather than one
/// blocker at a time.
/// </remarks>
public static partial class PaperDeploymentPreflight
{
    public const string ExpectedPriorMigration = "20260918135130_DOM5BCorporateActionSecurityFk";

    public const int ExpectedPriorMigrationCount = 15;

    public const string TargetClassUnknown = "TargetClassUnknown";
    public const string ProductionNotAuthorized = "ProductionNotAuthorized";
    public const string ControlledEnvironmentRolloutNotAuthorized = "ControlledEnvironmentRolloutNotAuthorized";
    public const string TestDatabaseIsNotADeploymentTarget = "TestDatabaseIsNotADeploymentTarget";
    public const string TargetNameContradictsClass = "TargetNameContradictsClass";
    public const string MigrationDigestMismatch = "MigrationDigestMismatch";
    public const string PreMigrationCountNotFifteen = "PreMigrationCountNotFifteen";
    public const string UnexpectedPriorMigration = "UnexpectedPriorMigration";
    public const string LegacyPositionIdentityMigrationRequired = "LegacyPositionIdentityMigrationRequired";
    public const string LedgerInconsistent = "LedgerInconsistent";
    public const string NoBackup = "NoBackup";
    public const string BackupNotRestoreVerified = "BackupNotRestoreVerified";

    /// <summary>The database name a protected (Production) target carries. A non-Production class may never name it.</summary>
    public const string ProductionDatabaseName = "ai_investment";

    public static IReadOnlyList<string> Refusals(PaperDeploymentEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var refusals = new List<string>();
        var name = evidence.DatabaseName ?? string.Empty;

        switch (evidence.TargetClass)
        {
            case DeploymentTargetClass.Production:
                if (!evidence.ProductionApplyAuthorized)
                {
                    refusals.Add(ProductionNotAuthorized);
                }

                if (!string.Equals(name, ProductionDatabaseName, StringComparison.Ordinal))
                {
                    refusals.Add(TargetNameContradictsClass);
                }

                break;

            case DeploymentTargetClass.ControlledPaperEnvironment:
                if (!evidence.ControlledEnvironmentRolloutAuthorized)
                {
                    refusals.Add(ControlledEnvironmentRolloutNotAuthorized);
                }

                if (IsProtectedOrTestName(name))
                {
                    refusals.Add(TargetNameContradictsClass);
                }

                break;

            case DeploymentTargetClass.TestDatabase:
                refusals.Add(TestDatabaseIsNotADeploymentTarget);
                break;

            case DeploymentTargetClass.DisposableClone:
                if (!DisposableName().IsMatch(name))
                {
                    refusals.Add(TargetNameContradictsClass);
                }

                break;

            default:
                refusals.Add(TargetClassUnknown);
                break;
        }

        if (!string.Equals(evidence.ManifestMigrationSha256, evidence.ActualMigrationSha256, StringComparison.Ordinal)
            || !string.Equals(evidence.ManifestDesignerSha256, evidence.ActualDesignerSha256, StringComparison.Ordinal))
        {
            refusals.Add(MigrationDigestMismatch);
        }

        if (evidence.AppliedMigrations != ExpectedPriorMigrationCount)
        {
            refusals.Add(PreMigrationCountNotFifteen);
        }

        if (!string.Equals(evidence.LastAppliedMigration, ExpectedPriorMigration, StringComparison.Ordinal))
        {
            refusals.Add(UnexpectedPriorMigration);
        }

        if (evidence.PositionEventRows != 0)
        {
            refusals.Add(LegacyPositionIdentityMigrationRequired);
        }

        if (!evidence.LedgerConsistent)
        {
            refusals.Add(LedgerInconsistent);
        }

        if (string.IsNullOrWhiteSpace(evidence.BackupSha256))
        {
            refusals.Add(NoBackup);
        }
        else if (!evidence.BackupRestoreVerified)
        {
            refusals.Add(BackupNotRestoreVerified);
        }

        return refusals;
    }

    /// <summary>The names a rehearsal clone may carry. Minted by the rehearsal; never ai_investment, never a *_tests database.</summary>
    public static bool IsDisposableName(string name) => DisposableName().IsMatch(name ?? string.Empty);

    private static bool IsProtectedOrTestName(string name) =>
        string.Equals(name, ProductionDatabaseName, StringComparison.Ordinal) || name.EndsWith("_tests", StringComparison.Ordinal);

    [GeneratedRegex("^ai_investment_(pp1|pdr1|penv1)_[0-9a-f]{12}_disposable$")]
    private static partial Regex DisposableName();
}
