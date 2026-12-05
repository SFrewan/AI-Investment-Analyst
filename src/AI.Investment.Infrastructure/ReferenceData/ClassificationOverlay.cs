using AI.Investment.Domain.Securities;

namespace AI.Investment.Infrastructure.ReferenceData;

/// <summary>
/// INSTRUMENT-CLASS-FOUNDATION (D-ICF-3 Option A): the only way a classification reaches a snapshot. It takes an @1 snapshot
/// (every class Unknown) and the decisions of one <c>instrument-classification@1</c> declaration, and produces the @2
/// snapshot whose content digest binds the declaration digest. It applies <see cref="IcfDecision.PersistedClass"/> only;
/// Unknown decisions keep <see cref="InstrumentClassPolicy.NoAuthoritativeSource"/>, so an unchanged security appends no
/// reference version. Pure; writes nothing.
/// </summary>
public static class ClassificationOverlay
{
    public static SecurityMasterSnapshot Apply(SecurityMasterSnapshot source, IReadOnlyCollection<IcfDecision> decisions, DateTime declarationCutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(decisions);

        if (SecurityMasterImporter.Validate(source) is { } invalid || source.SchemaVersion != SecurityMasterSnapshot.Schema)
        {
            throw new InvalidOperationException("The overlay starts from a valid @1 snapshot only.");
        }

        if (declarationCutoffUtc > source.AsOfUtc)
        {
            // Ordering invariant (decision-close §6.2): the declaration's cut-off is never later than the snapshot as-of.
            throw new InvalidOperationException("DeclarationAfterSnapshotAsOf");
        }

        var byId = decisions.ToDictionary(d => d.SecurityId);

        if (byId.Count != decisions.Count || byId.Count != source.Securities.Count || source.Securities.Any(s => !byId.ContainsKey(s.SecurityId)))
        {
            throw new InvalidOperationException("DeclarationDoesNotCoverSnapshotExactly");
        }

        if (decisions.Any(d => d.PersistedClass is not (InstrumentClass.Unknown or InstrumentClass.CommonEquity) || d.IssuerStatus != IssuerStatus.Unknown))
        {
            throw new InvalidOperationException("DeclarationOutsideContract");
        }

        var declaration = InstrumentClassificationEngine.DeclarationDigest(declarationCutoffUtc, decisions);
        var tag = InstrumentClassificationEngine.SourceTag(declaration);
        var securities = source.Securities
            .Select(s => byId[s.SecurityId].PersistedClass == InstrumentClass.CommonEquity
                ? s with { InstrumentClass = InstrumentClass.CommonEquity, InstrumentClassSource = tag }
                : s)
            .ToList();

        return new SecurityMasterSnapshot(SecurityMasterSnapshot.Schema2, source.ProducedAtUtc, source.AsOfUtc, source.Source, source.Companies, securities,
            SecurityMasterSnapshot.Digest(SecurityMasterSnapshot.Schema2, source.AsOfUtc, source.Source, source.Companies, securities, declaration), declaration);
    }

    /// <summary>
    /// Integrity check of an @2 snapshot against the declaration it names: the digest recomputes from the decisions, and
    /// every security's class equals the declared PersistedClass. Returns the refusal reason, or null.
    /// </summary>
    public static string? Verify(SecurityMasterSnapshot snapshot, IReadOnlyCollection<IcfDecision> decisions, DateTime declarationCutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(decisions);

        if (SecurityMasterImporter.Validate(snapshot) is { } invalid)
        {
            return invalid.Reason;
        }

        if (snapshot.ClassificationDeclarationDigest != InstrumentClassificationEngine.DeclarationDigest(declarationCutoffUtc, decisions))
        {
            return "ClassificationDeclarationDigestMismatch";
        }

        var byId = decisions.ToDictionary(d => d.SecurityId);

        return snapshot.Securities.Any(s => !byId.TryGetValue(s.SecurityId, out var d) || d.PersistedClass != s.InstrumentClass) || byId.Count != snapshot.Securities.Count
            ? "ClassificationRecordMismatch" : null;
    }
}
