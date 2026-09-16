using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Securities;
using AI.Investment.Application.UnitTests.Fakes;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Application.UnitTests.CorporateActions;

/// <summary>
/// The landing pipeline: resolve, validate, translate, and append through the safety seam.
/// </summary>
/// <remarks>
/// Every security and every claim here is a synthetic in-memory fixture. Nothing is acquired, and
/// nothing is presented as real evidence.
/// </remarks>
public sealed class CorporateActionLandingServiceTests
{
    private static readonly SourceId Eodhd = SourceId.Create("eodhd-splits");
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId Rival = SourceId.Create("rival-vendor");
    private static readonly ContentHash Evidence = ContentHash.Compute("splits-document"u8);
    private static readonly DateTime Published = new(2022, 6, 6, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);

    // ---------------------------------------------------------------------------------------
    // Doubles kept local: these model the reference model and the store, not the seam.
    // ---------------------------------------------------------------------------------------
    private sealed class FakeSecurityRepository : ISecurityRepository
    {
        private readonly List<SecurityId> _matches;

        public FakeSecurityRepository(params SecurityId[] matches) => _matches = [.. matches];

        public Task<IReadOnlyList<SecurityId>> FindByIdentifierAsAtAsync(
            SecurityIdentifierKind kind,
            string value,
            SourceId source,
            DateOnly asOf,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SecurityId>>(_matches);

        public Task<Security?> FindByIdentifierAsync(
            SecurityIdentifierKind kind,
            string value,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Security?>(null);

        public Task<Security?> GetByIdAsync(SecurityId id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Security?>(null);

        public Task<(int OfKind, int OfKindAndValue)> CountIdentifierAssertionsAsync(
            SecurityIdentifierKind kind,
            string value,
            CancellationToken cancellationToken = default) =>
            Task.FromResult((0, 0));

        public Task<bool> AnyIdentifierFromSourceAsync(
            SecurityIdentifierKind kind,
            string value,
            SourceId source,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        /// <summary>Never called: DOM-2 creates no security, and a test that did would hide that.</summary>
        public void Add(Security security) =>
            throw new InvalidOperationException(
                "Landing a corporate action must never create a security.");
    }

    private sealed class InMemoryCorporateActionStore : ICorporateActionStore
    {
        public List<CorporateAction> Actions { get; } = [];

        public Task AppendAsync(CorporateAction action, CancellationToken cancellationToken = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public Task<CorporateAction?> FindByFingerprintAsync(
            string deduplicationFingerprint,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Actions.FirstOrDefault(a =>
                string.Equals(a.DeduplicationFingerprint, deduplicationFingerprint, StringComparison.Ordinal)));

        public Task<IReadOnlyList<CorporateAction>> FindBySourceRecordAsync(
            SecurityId securityId,
            SourceId sourceId,
            string sourceRecordId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CorporateAction>>(Actions
                .Where(a => a.SecurityId == securityId
                    && a.SourceId == sourceId
                    && string.Equals(a.SourceRecordId, sourceRecordId, StringComparison.Ordinal))
                .ToList());
    }

    private static readonly SecurityId Resolved =
        SecurityId.Create(Guid.Parse("77777777-7777-7777-7777-777777777777"));

    private static (CorporateActionLandingService Service, InMemoryCorporateActionStore Store, StubActionGateway Gateway)
        Build(
            ActionOutcomeStatus status = ActionOutcomeStatus.Executed,
            params SecurityId[] matches)
    {
        var repository = new FakeSecurityRepository(matches.Length == 0 ? [Resolved] : matches);
        var store = new InMemoryCorporateActionStore();
        var gateway = new StubActionGateway(status);

        var service = new CorporateActionLandingService(
            new SecurityResolver(repository),
            store,
            gateway,
            new FixedCorrelationContext(),
            new FixedClock(Now));

        return (service, store, gateway);
    }

    private static CorporateActionLandingRequest Request(
        WireKind kind = WireKind.Split,
        decimal? ratio = 4m,
        string identifier = "AAPL.US",
        string record = "AAPL.US",
        SourceId? source = null,
        DateOnly? effective = null,
        ContentHash? evidence = null) =>
        new(
            SecurityIdentifierKind.VendorSymbol,
            identifier,

            // The identifier assertion's source, which is the end-of-day feed - NOT the splits feed
            // that is the event's own provenance. The sealed declaration states the rule: a
            // corporate action sourced eodhd-splits resolves against an assertion sourced eodhd-eod.
            EodhdEod,
            source ?? Eodhd,
            record,
            kind,
            ratio,
            effective ?? new DateOnly(2022, 6, 6),
            null,
            null,
            null,
            evidence ?? Evidence,
            Published);

    // ---------------------------------------------------------------------------------------
    // The accepted path
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task An_accepted_candidate_lands_through_the_gateway()
    {
        var (service, store, gateway) = Build();

        var result = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.NotNull(result.Action);
        Assert.Equal(Resolved, result.Action!.SecurityId);
        Assert.Equal(CorporateActionType.Split, result.Action.Type);
        Assert.Equal(4m, result.Action.SplitNewShares);
        Assert.Equal(1m, result.Action.SplitOldShares);

        // It went through the seam, and the effect ran exactly once inside it.
        Assert.Single(store.Actions);
        Assert.Equal(1, gateway.EffectInvocations);

        // The proposal is deterministic and carries no AI participation.
        var proposal = gateway.LastProposal!;
        Assert.Equal(CorporateActionLandingService.LandingActionType, proposal.ActionType.Value);
        Assert.Equal(Capability.ReferenceDataManagement, proposal.Capability);
        Assert.False(proposal.ProposedBy.IsAi);
        Assert.Null(proposal.Confidence);
        Assert.Equal("corporate-action:" + result.Action.DeduplicationFingerprint, proposal.IdempotencyKey);
    }

    [Fact]
    public async Task A_reverse_split_lands_with_its_orientation()
    {
        var (service, _, _) = Build();

        var result = await service.LandAsync(Request(WireKind.ReverseSplit, ratio: 0.125m));

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.Equal(CorporateActionType.ReverseSplit, result.Action!.Type);
        Assert.True(result.Action.SplitRatio!.IsReverse);
    }

    /// <summary>The audit description must never carry a credential or a payload.</summary>
    [Fact]
    public async Task The_audit_description_names_the_claim_and_no_secret()
    {
        var (service, _, gateway) = Build();

        await service.LandAsync(Request());

        var description = gateway.LastProposal!.Parameters.Describe();

        Assert.Contains("AAPL.US", description, StringComparison.Ordinal);
        Assert.Contains("2022-06-06", description, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host=", description, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------------------------
    // Identity
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task An_unresolvable_identifier_is_refused_and_no_security_is_created()
    {
        var repository = new FakeSecurityRepository();
        var store = new InMemoryCorporateActionStore();
        var gateway = new StubActionGateway();

        var service = new CorporateActionLandingService(
            new SecurityResolver(repository),
            store,
            gateway,
            new FixedCorrelationContext(),
            new FixedClock(Now));

        var result = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.IdentityUnresolved, result.Outcome);
        Assert.Empty(store.Actions);

        // Refused BEFORE the seam: a claim that was never going to land does not raise a proposal.
        Assert.Equal(0, gateway.EffectInvocations);
        Assert.Null(gateway.LastProposal);
    }

    [Fact]
    public async Task An_ambiguous_identifier_is_refused_rather_than_guessed()
    {
        var (service, store, gateway) = Build(
            ActionOutcomeStatus.Executed,
            Resolved,
            SecurityId.Create(Guid.Parse("88888888-8888-8888-8888-888888888888")));

        var result = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.IdentityAmbiguous, result.Outcome);
        Assert.Empty(store.Actions);
        Assert.Null(gateway.LastProposal);
    }

    // ---------------------------------------------------------------------------------------
    // Evidence and action validity
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task A_candidate_without_archived_evidence_is_refused_by_the_sealed_contract()
    {
        var (service, store, _) = Build();

        // Built directly rather than through the helper, whose defaulting would put the hash back.
        var request = Request() with { EvidenceContentHash = null };

        var result = await service.LandAsync(request);

        Assert.Equal(CorporateActionLandingOutcome.InvalidEvidence, result.Outcome);
        Assert.Empty(store.Actions);
    }

    [Fact]
    public async Task An_unknown_action_kind_is_refused()
    {
        var (service, store, _) = Build();

        var result = await service.LandAsync(Request(WireKind.Unknown));

        Assert.Equal(CorporateActionLandingOutcome.InvalidEvidence, result.Outcome);
        Assert.Empty(store.Actions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(-2d)]
    [InlineData(1d)]
    public async Task A_split_with_an_unusable_ratio_is_refused(double? ratio)
    {
        var (service, store, _) = Build();

        var result = await service.LandAsync(Request(ratio: ratio is null ? null : (decimal)ratio.Value));

        Assert.True(result.Outcome
            is CorporateActionLandingOutcome.InvalidEvidence
            or CorporateActionLandingOutcome.InvalidAction);

        Assert.Empty(store.Actions);
    }

    [Fact]
    public async Task A_non_split_kind_lands_without_a_ratio()
    {
        var (service, store, _) = Build();

        var result = await service.LandAsync(Request(WireKind.CashDistribution, ratio: null));

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.Null(result.Action!.SplitRatio);
        Assert.Single(store.Actions);
    }

    // ---------------------------------------------------------------------------------------
    // Idempotency and conflict
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task Landing_the_same_claim_twice_appends_once()
    {
        var (service, store, gateway) = Build();

        var first = await service.LandAsync(Request());
        var second = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.Accepted, first.Outcome);
        Assert.Equal(CorporateActionLandingOutcome.Duplicate, second.Outcome);
        Assert.Equal(first.Action!.Id, second.ExistingId);

        Assert.Single(store.Actions);
        Assert.Equal(1, gateway.EffectInvocations);
    }

    /// <summary>
    /// The same source record saying something else is a conflict, not a duplicate and not a second
    /// independent piece of evidence.
    /// </summary>
    [Fact]
    public async Task The_same_source_record_with_different_content_is_a_conflict()
    {
        var (service, store, _) = Build();

        await service.LandAsync(Request(ratio: 4m));

        var result = await service.LandAsync(Request(ratio: 2m));

        Assert.Equal(CorporateActionLandingOutcome.SourceConflict, result.Outcome);
        Assert.Single(store.Actions);
        Assert.Equal(4m, store.Actions[0].SplitNewShares);
    }

    /// <summary>
    /// A different source describing the same event is independent evidence and coexists - the case
    /// a naive "one action per security per date" rule would have discarded.
    /// </summary>
    [Fact]
    public async Task A_second_source_describing_the_same_event_coexists()
    {
        var (service, store, _) = Build();

        await service.LandAsync(Request(source: Eodhd, record: "AAPL.US"));

        var result = await service.LandAsync(Request(source: Rival, record: "AAPL"));

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.Equal(2, store.Actions.Count);
        Assert.Equal(2, store.Actions.Select(a => a.SourceId.Value).Distinct(StringComparer.Ordinal).Count());
    }

    // ---------------------------------------------------------------------------------------
    // The seam's own refusals
    // ---------------------------------------------------------------------------------------
    [Fact]
    public async Task A_policy_denial_lands_nothing()
    {
        var (service, store, _) = Build(ActionOutcomeStatus.Denied);

        var result = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.DeniedByPolicy, result.Outcome);
        Assert.Empty(store.Actions);
    }

    [Fact]
    public async Task A_seam_suppressed_duplicate_is_reported_as_a_duplicate()
    {
        var (service, store, _) = Build(ActionOutcomeStatus.DuplicateSuppressed);

        var result = await service.LandAsync(Request());

        Assert.Equal(CorporateActionLandingOutcome.Duplicate, result.Outcome);
        Assert.Empty(store.Actions);
    }

    [Fact]
    public async Task An_approval_requirement_lands_nothing()
    {
        var (service, store, _) = Build(ActionOutcomeStatus.ApprovalRequired);

        var result = await service.LandAsync(Request());

        Assert.NotEqual(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.Empty(store.Actions);
    }
}
