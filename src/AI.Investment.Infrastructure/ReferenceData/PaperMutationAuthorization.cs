using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AI.Investment.Infrastructure.ReferenceData;

/// <summary>
/// SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION (F5): one operation-bound authorisation for one Paper reference mutation.
/// It binds the owner identity, stage, action, target environment/cluster/database, the expected baseline (migrations, the
/// predecessor snapshot, the version count), the snapshot and classification-declaration digests and the intended mutation.
/// <para>
/// The record and its digest are INTEGRITY artefacts only. Owner AUTHENTICATION is a detached OpenSSH signature
/// (<c>ssh-keygen -Y sign -n <see cref="SignatureNamespace"/></c>) by a key the owner enrolled in
/// <c>declarations/deployment/authorizations/allowed_signers</c>. The private key never exists in this repository or
/// session, so a record written by an agent, the application or a manager cannot verify. No signer is enrolled today.
/// </para>
/// <para>
/// Replay protection is durable and transactional: an authorisation is consumed if and only if a committed
/// <c>paper_reference_snapshots</c> row carries its <see cref="SnapshotContentDigest"/>; the importer checks the bound
/// predecessor inside its advisory-locked SERIALIZABLE transaction, so a consumed authorisation can never apply twice and
/// cannot apply to any other state.
/// </para>
/// </summary>
public sealed record PaperMutationAuthorization(
    string Schema, Guid AuthorizationId, string OwnerIdentity, string Stage, string Action, string TargetEnvironment,
    string TargetClusterSystemIdentifier, string TargetDatabase, int ExpectedMigrationCount, string ExpectedLastMigration,
    string ExpectedPredecessorSnapshotDigest, int ExpectedReferenceVersionCount, string SnapshotContentDigest,
    string ClassificationDeclarationDigest, string IntendedMutation, DateTime? ExpiresAfterUtc)
{
    public const string SchemaId = "paper-mutation-authorization@2";
    public const string SignatureNamespace = "aiinv-paper-mutation@2";
    public const string ReferenceImport = "ReferenceImport";

    /// <summary>The one snapshot the consumed readiness token (AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19) still covers.</summary>
    public const string HistoricalReadinessSnapshotDigest = "a4363de16c6c0177ff63fdacc3f50f80d6ab4bf89826ab253719576d5d690c02";

    /// <summary>The exact bytes the owner signs: fixed field order, invariant formats, LF line ends.</summary>
    public string CanonicalText() => string.Join('\n',
    [
        "schema|" + Schema, "authorization|" + AuthorizationId.ToString("D"), "owner|" + OwnerIdentity, "stage|" + Stage, "action|" + Action,
        "environment|" + TargetEnvironment, "cluster|" + TargetClusterSystemIdentifier, "database|" + TargetDatabase,
        "migrations|" + ExpectedMigrationCount.ToString(CultureInfo.InvariantCulture) + "|" + ExpectedLastMigration,
        "predecessor|" + ExpectedPredecessorSnapshotDigest, "versions|" + ExpectedReferenceVersionCount.ToString(CultureInfo.InvariantCulture),
        "snapshot|" + SnapshotContentDigest, "declaration|" + ClassificationDeclarationDigest, "mutation|" + IntendedMutation,
        "expires|" + (ExpiresAfterUtc?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "-"),
    ]) + "\n";

    public string RecordDigest() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalText()))).ToLowerInvariant();

    public static PaperMutationAuthorization Parse(string json)
    {
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        string S(string n) => r.GetProperty(n).GetString() ?? string.Empty;

        return new(S(nameof(Schema)), Guid.Parse(S(nameof(AuthorizationId))), S(nameof(OwnerIdentity)), S(nameof(Stage)), S(nameof(Action)), S(nameof(TargetEnvironment)),
            S(nameof(TargetClusterSystemIdentifier)), S(nameof(TargetDatabase)), r.GetProperty(nameof(ExpectedMigrationCount)).GetInt32(), S(nameof(ExpectedLastMigration)),
            S(nameof(ExpectedPredecessorSnapshotDigest)), r.GetProperty(nameof(ExpectedReferenceVersionCount)).GetInt32(), S(nameof(SnapshotContentDigest)),
            S(nameof(ClassificationDeclarationDigest)), S(nameof(IntendedMutation)),
            r.TryGetProperty(nameof(ExpiresAfterUtc), out var e) && e.ValueKind == JsonValueKind.String
                ? DateTime.Parse(e.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) : null);
    }
}

/// <summary>The live, read-only facts of the target an authorisation is checked against.</summary>
public sealed record PaperMutationTarget(string Environment, string ClusterSystemIdentifier, string Database, int MigrationCount, string LastMigration,
    string LatestSnapshotDigest, int ReferenceVersionCount);

/// <summary>Owner authentication of the canonical record. Implementations must not accept anything the agent can produce.</summary>
public interface IOwnerSignatureVerifier
{
    /// <summary>Null when the signature verifies for <paramref name="ownerIdentity"/>; otherwise the refusal reason.</summary>
    string? Verify(string canonicalText, string signatureFile, string ownerIdentity);
}

/// <summary>
/// OpenSSH detached-signature verification (<c>ssh-keygen -Y verify</c>) against the owner-enrolled allowed-signers file.
/// A missing or empty allowed-signers file means no owner is enrolled: everything is refused.
/// </summary>
public sealed class SshOwnerSignatureVerifier(string allowedSignersFile, string sshKeygen = @"C:\Windows\System32\OpenSSH\ssh-keygen.exe") : IOwnerSignatureVerifier
{
    public string? Verify(string canonicalText, string signatureFile, string ownerIdentity)
    {
        if (!File.Exists(allowedSignersFile) || File.ReadAllLines(allowedSignersFile).All(l => string.IsNullOrWhiteSpace(l) || l.TrimStart().StartsWith('#')))
        {
            return "OwnerSignerNotEnrolled";
        }

        if (!File.Exists(signatureFile))
        {
            return "OwnerSignatureMissing";
        }

        var psi = new ProcessStartInfo(sshKeygen) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-Y", "verify", "-f", allowedSignersFile, "-I", ownerIdentity, "-n", PaperMutationAuthorization.SignatureNamespace, "-s", signatureFile })
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.StandardInput.Write(canonicalText);
        p.StandardInput.Close();
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();

        return p.ExitCode == 0 ? null : "OwnerSignatureInvalid";
    }
}

/// <summary>Pure binding checks of an authorisation against the live target and the offered snapshot.</summary>
public static class PaperMutationAuthorizationVerifier
{
    public static string? Verify(PaperMutationAuthorization a, string signatureFile, IOwnerSignatureVerifier owner, PaperMutationTarget live, SecurityMasterSnapshot offered, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(offered);

        if (a.Schema != PaperMutationAuthorization.SchemaId) { return "AuthorizationSchemaUnsupported"; }
        if (a.Action != PaperMutationAuthorization.ReferenceImport) { return "AuthorizationActionMismatch"; }

        // Owner authentication first: an unsigned or modified record is refused before any binding is even considered.
        if (owner.Verify(a.CanonicalText(), signatureFile, a.OwnerIdentity) is { } notOwner) { return notOwner; }

        if (a.ExpiresAfterUtc is { } expires && nowUtc > expires) { return "AuthorizationExpired"; }
        if (a.TargetEnvironment != live.Environment) { return "AuthorizationEnvironmentMismatch"; }
        if (a.TargetClusterSystemIdentifier != live.ClusterSystemIdentifier) { return "AuthorizationClusterMismatch"; }
        if (a.TargetDatabase != live.Database) { return "AuthorizationDatabaseMismatch"; }
        if (a.ExpectedMigrationCount != live.MigrationCount || a.ExpectedLastMigration != live.LastMigration) { return "AuthorizationBaselineMismatch"; }
        if (a.SnapshotContentDigest != offered.ContentDigest) { return "AuthorizationSnapshotMismatch"; }
        if (a.ClassificationDeclarationDigest != (offered.ClassificationDeclarationDigest ?? "-")) { return "AuthorizationDeclarationMismatch"; }

        // Already consumed: the bound snapshot is the latest held. Only the importer's proof-of-completion may answer that.
        if (live.LatestSnapshotDigest == a.SnapshotContentDigest) { return null; }

        if (a.ExpectedPredecessorSnapshotDigest != live.LatestSnapshotDigest || a.ExpectedReferenceVersionCount != live.ReferenceVersionCount) { return "AuthorizationPredecessorMismatch"; }

        return null;
    }
}
