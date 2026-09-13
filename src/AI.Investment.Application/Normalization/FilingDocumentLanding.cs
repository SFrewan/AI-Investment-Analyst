using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Normalization;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Application.Normalization;

/// <summary>What became of one document's landing.</summary>
public enum FilingLandingStatus
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>The plan's seals and observations were recorded in one commit.</summary>
    Landed = 1,

    /// <summary>Everything the document would record is already held, unchanged. Nothing was dispatched.</summary>
    AlreadyLanded = 2,

    /// <summary>The payload was quarantined under <see cref="FilingLandingOutcome.RuleId"/>. Nothing was sealed.</summary>
    Quarantined = 3,

    /// <summary>Refused without writing; <see cref="FilingLandingOutcome.Refusal"/> says why.</summary>
    Refused = 4,

    /// <summary>Policy refused the landing. Nothing was written.</summary>
    Denied = 5,

    /// <summary>Policy requires a human decision. Nothing was written.</summary>
    ApprovalRequired = 6,

    /// <summary>This exact plan was claimed before. Nothing was written again.</summary>
    DuplicateSuppressed = 7,
}

/// <summary>The outcome of landing one document.</summary>
public sealed record FilingLandingOutcome(
    FilingLandingStatus Status,
    FilingLandingRefusal Refusal,
    string? RuleId,
    string? Detail,
    FilingEvidenceLandingPlan? Plan)
{
    public int SealsRecorded => Status == FilingLandingStatus.Landed ? Plan!.SealsToRecord.Count : 0;

    public int ObservationsRecorded => Status == FilingLandingStatus.Landed ? Plan!.ObservationsToRecord.Count : 0;
}

/// <summary>
/// Lands one archived SEC filing document: parse, fact set, fact-set seal, document facts, breach seals and
/// breach × document links - in one commit, through the safety seam.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The F6z pipeline.</strong> Raw bytes from the archive → <see cref="IFilingDocumentEvidenceReader"/> →
/// deterministic facts and digest → <see cref="FilingEvidenceLandingPlanner"/> composes the seals and links and
/// compares them with held rows → one <see cref="ActionProposal"/> → <see cref="IActionGateway"/> →
/// <see cref="IFilingEvidenceLandingStore.RecordAsync"/>. The parser writes nothing; the store parses nothing.
/// </para>
/// <para>
/// <strong>Capability.</strong> <see cref="Capability.DataIngestion"/>, the capability
/// <see cref="NormalizationPipeline"/> records observations under. Landing is the same act - recording what an
/// archived source document says and what deterministic rules computed from it, with no financial effect - so no
/// new capability and no new threshold is introduced; the configured policy for data ingestion governs it.
/// </para>
/// <para>
/// <strong>Idempotency.</strong> The key is the digest of exactly what the plan writes. A replay whose rows are all
/// held never reaches the gateway. A plan that would write something new gets a new key.
/// </para>
/// <para>
/// <strong>Quarantine, not overwrite.</strong> A missing or unreadable payload, an oversize fact set or link, and
/// different bytes for an already sealed document are recorded in the existing quarantine ledger - which, like the
/// normalisation pipeline's, is writable without an authorisation window - and nothing is sealed.
/// </para>
/// <para>
/// <strong>It resolves nothing.</strong> The highest state a link can record is S4. Gate-6 does not read any of it.
/// </para>
/// </remarks>
public sealed class FilingDocumentLanding
{
    public const string ServiceId = "application.normalization.filing-document-landing";
    public const string ServiceVersion = "1.0";

    /// <summary>The action type, in the repository's <c>area.verb</c> form.</summary>
    public const string ActionTypeName = "evidence.land-filing-document";

    /// <summary>The idempotency key prefix; the plan digest follows.</summary>
    public const string IdempotencyKeyPrefix = "evidence.land-filing-document:";

    public const string UnreadableRule = "filing-document.unreadable@1";
    public const string FactSetTooLargeRule = "filing-document.fact-set-too-large@1";
    public const string LinkTooLargeRule = "filing-document.link-too-large@1";
    public const string ConflictingBytesRule = "filing-document.conflicting-bytes@1";

    /// <summary>The document states a cover fact, a class fact or a context twice with different values. F8.</summary>
    public const string ConflictingStatementsRule = "filing-document.conflicting-statements@1";

    private static readonly ActionType LandActionType = ActionType.Create(ActionTypeName);
    private static readonly ProposedBy Proposer = ProposedBy.Service(ServiceId, ServiceVersion);

    private readonly IRawResponseArchive _archive;
    private readonly IFilingDocumentEvidenceReader _reader;
    private readonly ICompanyRepository _companies;
    private readonly IFilingEvidenceLandingStore _store;
    private readonly IQuarantineStore _quarantine;
    private readonly IActionGateway _gateway;
    private readonly IClock _clock;

    public FilingDocumentLanding(
        IRawResponseArchive archive,
        IFilingDocumentEvidenceReader reader,
        ICompanyRepository companies,
        IFilingEvidenceLandingStore store,
        IQuarantineStore quarantine,
        IActionGateway gateway,
        IClock clock)
    {
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _companies = companies ?? throw new ArgumentNullException(nameof(companies));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <param name="filing">The filing index pointer the document was acquired for.</param>
    /// <param name="documentHash">The archived payload's content hash.</param>
    /// <param name="breaches">Gate-6 breaches with their knowable instants. Only the filing issuer's are linked.</param>
    /// <param name="correlationId">Correlates the proposal and audit records.</param>
    public async Task<FilingLandingOutcome> LandAsync(
        FilingPointer filing,
        ContentHash documentHash,
        IReadOnlyList<KnowableBreach> breaches,
        CorrelationId correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filing);
        ArgumentNullException.ThrowIfNull(documentHash);
        ArgumentNullException.ThrowIfNull(breaches);

        var described = await _archive.DescribeAsync(documentHash, cancellationToken).ConfigureAwait(false);
        var payload = described is null
            ? null
            : await _archive.RetrieveAsync(documentHash, cancellationToken).ConfigureAwait(false);

        if (described is null || payload is null)
        {
            return await QuarantineAsync(
                documentHash,
                FilingLandingRefusal.None,
                NormalizationPipeline.PayloadMissingRule,
                $"The archive does not hold {documentHash.Abbreviated} for filing document {filing.Key.Identifier}.",
                cancellationToken).ConfigureAwait(false);
        }

        var reading = _reader.Read(filing, documentHash, payload);

        if (reading.HasConflictingStatements)
        {
            // Element names and context ids only: a quarantine reason is permanent and never carries document text.
            return await QuarantineAsync(
                documentHash,
                FilingLandingRefusal.ConflictingDocumentStatements,
                ConflictingStatementsRule,
                $"{_reader.ParserId} found statements made more than once with different values in filing document {filing.Key.Identifier}: {string.Join("; ", reading.Conflicts!)}. No value was chosen and nothing is sealed.",
                cancellationToken).ConfigureAwait(false);
        }

        if (!reading.IsRead)
        {
            return await QuarantineAsync(
                documentHash,
                FilingLandingRefusal.None,
                UnreadableRule,
                $"{_reader.ParserId} refused filing document {filing.Key.Identifier}: {reading.Refusal}.",
                cancellationToken).ConfigureAwait(false);
        }

        var evidence = reading.Evidence!;

        var company = await _companies.FindByCikAsync(Cik.Create(evidence.Key.Cik), cancellationToken).ConfigureAwait(false);
        var companyLink = CompanyCikLinkage.Link(evidence, company is null ? [] : [company]);

        // F8 / F7.1 Decision 3: security binding never blocks the landing. Held securities of the bound issuer are the
        // candidates. None of them can bind today - the filing supplies no admissible identifier assertion (a cover
        // symbol is not one, and landing resolves none) and Security records no class title - so the rule records its
        // own deterministic unresolved reason and SecurityId stays empty. Nothing is created; the symbol is never read.
        var heldSecurities = companyLink.IsResolved
            ? await _store.SecuritiesOfAsync(companyLink.CompanyId!.Value, cancellationToken).ConfigureAwait(false)
            : [];

        var candidates = heldSecurities
            .Select(id => new SecurityBindingCandidate(
                id,
                companyLink.CompanyId!.Value,
                RecordedClassTitle: null,
                IdentifierAssertionResolvedAtStatementDate: false))
            .ToList();

        var securityLinks = evidence.RegisteredClasses
            .Select(statement => new SecurityLink(statement, SecurityBindingRule.Bind(companyLink, statement, candidates)))
            .ToList()
            .AsReadOnly();

        var composition = FilingEvidenceLandingPlanner.Compose(evidence, described.RetrievedAtUtc, breaches, companyLink, securityLinks);

        if (!composition.IsComposed)
        {
            return composition.Refusal switch
            {
                FilingLandingRefusal.FactSetTooLarge => await QuarantineAsync(
                    documentHash, composition.Refusal, FactSetTooLargeRule, composition.Detail!, cancellationToken).ConfigureAwait(false),
                FilingLandingRefusal.LinkTooLarge => await QuarantineAsync(
                    documentHash, composition.Refusal, LinkTooLargeRule, composition.Detail!, cancellationToken).ConfigureAwait(false),
                _ => new FilingLandingOutcome(FilingLandingStatus.Refused, composition.Refusal, null, composition.Detail, null),
            };
        }

        var set = composition.Set!;

        var heldOfDocument = await _store
            .SealsStatingAsync(set.FactSetSeal.RuleId, FilingFactSetSeal.IdentityLines(evidence.Key), cancellationToken)
            .ConfigureAwait(false);

        var heldWithInputs = await _store
            .WithInputsHashesAsync(set.Seals.Select(s => s.InputsHash.Value).Distinct(StringComparer.Ordinal).ToList(), cancellationToken)
            .ConfigureAwait(false);

        var heldObservations = await _store
            .ObservationsOfAsync(IngestionSubject.Create(FilingEvidenceFacts.SubjectKind, evidence.Key.Identifier), cancellationToken)
            .ConfigureAwait(false);

        var diff = FilingEvidenceLandingPlanner.Diff(set, heldOfDocument, heldWithInputs, heldObservations);

        if (!diff.IsPlanned)
        {
            return diff.Refusal == FilingLandingRefusal.ConflictingBytes
                ? await QuarantineAsync(documentHash, diff.Refusal, ConflictingBytesRule, diff.Detail!, cancellationToken).ConfigureAwait(false)
                : new FilingLandingOutcome(FilingLandingStatus.Refused, diff.Refusal, null, diff.Detail, null);
        }

        var plan = diff.Plan!;

        if (plan.IsEmpty)
        {
            return new FilingLandingOutcome(FilingLandingStatus.AlreadyLanded, FilingLandingRefusal.None, null, null, plan);
        }

        return await DispatchAsync(plan, correlationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FilingLandingOutcome> DispatchAsync(
        FilingEvidenceLandingPlan plan,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        var evidence = plan.Set.Evidence;

        var proposal = ActionProposal.Create(
            correlationId,
            Capability.DataIngestion,
            LandActionType,
            ActionTarget.Create(FilingEvidenceFacts.SubjectKind, evidence.Key.Identifier),
            new FilingEvidenceLandingParameters(
                evidence.Key.Identifier,
                evidence.DocumentHash.Value,
                plan.SealsToRecord.Count,
                plan.ObservationsToRecord.Count),

            // Recording what a document says and what deterministic rules computed from it moves no money, and
            // every row is appended beside, never over, what is held.
            ActionEconomics.NoFinancialEffect(),
            Proposer,
            IdempotencyKeyPrefix + plan.Digest.Value,
            _clock.UtcNow);

        var outcome = await _gateway.DispatchAsync(
            proposal,
            async token =>
            {
                var recordedAt = _clock.UtcNow;
                var seals = plan.SealsToRecord.Select(s => s.ToDetermination(DeterminationId.New(), recordedAt)).ToList();

                await _store.RecordAsync(seals, plan.ObservationsToRecord, token).ConfigureAwait(false);

                return seals.Count + plan.ObservationsToRecord.Count;
            },
            cancellationToken).ConfigureAwait(false);

        var status = outcome.Status switch
        {
            ActionOutcomeStatus.Executed => FilingLandingStatus.Landed,
            ActionOutcomeStatus.Denied => FilingLandingStatus.Denied,
            ActionOutcomeStatus.ApprovalRequired => FilingLandingStatus.ApprovalRequired,
            ActionOutcomeStatus.DuplicateSuppressed => FilingLandingStatus.DuplicateSuppressed,
            _ => FilingLandingStatus.Unknown,
        };

        return new FilingLandingOutcome(status, FilingLandingRefusal.None, null, outcome.Reason, plan);
    }

    private async Task<FilingLandingOutcome> QuarantineAsync(
        ContentHash hash,
        FilingLandingRefusal refusal,
        string ruleId,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!await _quarantine.IsQuarantinedAsync(hash, cancellationToken).ConfigureAwait(false))
        {
            await _quarantine.RecordAsync(
                QuarantinedPayload.Record(hash, SourceId.Create(FilingDocumentEvidence.SourceIdValue), DataCategory.RegulatoryFilingDocuments, ruleId, reason, _clock.UtcNow),
                cancellationToken).ConfigureAwait(false);
        }

        return new FilingLandingOutcome(FilingLandingStatus.Quarantined, refusal, ruleId, reason, null);
    }
}
