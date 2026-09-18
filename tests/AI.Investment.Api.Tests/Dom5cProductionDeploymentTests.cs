using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-5C: the sealed identity prerequisites and the 68 corporate actions, written to production.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The same code DOM-5A and DOM-5B rehearsed, pointed at production.</strong> Identity through
/// <c>SecurityMasterMaterializer</c>, actions through <c>CorporateActionCandidateV2</c> →
/// <c>CorporateActionV2Rule</c> → <c>CorporateActionTranslation.TranslateV2</c> →
/// <c>ActionProposal</c> → <c>ActionGateway</c> → <c>EfCorporateActionStore</c>. No raw SQL writes any
/// business data; the raw statements here read, and only to ask the questions the database will not
/// ask itself.
/// </para>
/// <para>
/// <strong>Three deliberate acts are required and none can be supplied by accident.</strong> The gate
/// must be open, the target must name the evidence database exactly, and the sealed acknowledgement
/// must be the exact token - the same one the migration path requires, not a second weaker one
/// invented for the data half. See <see cref="Dom5cProductionTarget"/>.
/// </para>
/// <para>
/// <strong>Create-only, and checked rather than intended.</strong> The identity phase asserts the
/// pre-state is empty before it writes and that its second pass creates nothing; the landing phase
/// asserts the exact count both times. Every number is re-derived from the sealed declarations at run
/// time - none is carried in prose - and compared against the sealed manifest before anything is
/// written.
/// </para>
/// <para>
/// <strong>It writes a receipt.</strong> The digests and counts it measures go to a JSON file the
/// deployment records, so what production actually received is recorded by the thing that did it
/// rather than transcribed afterwards.
/// </para>
/// </remarks>
public sealed class Dom5cProductionDeploymentTests
{
    /// <summary>Where the run writes its machine-readable receipt.</summary>
    internal const string ReceiptVariable = "AIINV_DEPLOY_DOM5C_RECEIPT";

    private static readonly System.Text.Json.JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;

    public Dom5cProductionDeploymentTests(ITestOutputHelper output) => _output = output;

    /// <summary>One landing: the security it resolved to, and the exact halves the archive states.</summary>
    private sealed record Landing(string VendorSymbol, DateOnly Effective, SecurityId SecurityId, SplitRatioHalves Ratio, string ArchiveSha256);

    // ---- the deployment ------------------------------------------------------------------------

    /// <summary>DOM-5C: deploy the sealed identity prerequisites and the 68 to production.</summary>
    [SkippableFact]
    public async Task The_sealed_identity_and_sixty_eight_actions_are_deployed_to_production()
    {
        Skip.IfNot(
            Dom5cProductionTarget.IsGateOpen(Environment.GetEnvironmentVariable),
            $"The DOM-5C deployment is off. Set {Dom5cProductionTarget.GateVariable}=1, "
            + $"{Dom5cProductionTarget.ConnectionStringVariable} to production, and the sealed "
            + "acknowledgement, to run it.");

        var connectionString = Environment.GetEnvironmentVariable(Dom5cProductionTarget.ConnectionStringVariable)!;
        var database = Dom5cProductionTarget.RequireProductionTarget(Environment.GetEnvironmentVariable);

        _output.WriteLine($"DOM-5C deployment target: {database}");

        var manifest = Dom4dLandingSet.Read("declarations/production-deployment-dom5c.json");
        var receipt = new Dictionary<string, object>(StringComparer.Ordinal);

        // ---- phase 1: the schema is in place, and the constraint with it --------------------
        await using (var check = Context(connectionString, new ScopedWriteAuthorization()))
        {
            var fk = await check.Database
                .SqlQueryRaw<string>(
                    "select rc.constraint_name || '|' || rc.delete_rule as \"Value\" "
                    + "from information_schema.referential_constraints rc "
                    + "join information_schema.key_column_usage kcu on kcu.constraint_name = rc.constraint_name "
                    + "where kcu.table_name = 'corporate_actions'")
                .ToListAsync();

            Assert.Equal(["FK_corporate_actions_securities_security_id|RESTRICT"], fk);

            // Create-only means the pre-state is empty. Merging over an unexpected row is exactly the
            // thing this refuses to do.
            Assert.Equal(0, await check.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
            Assert.Equal(0, await check.Securities.CountAsync());
            Assert.Equal(0, await check.Set<CorporateAction>().CountAsync());

            receipt["ForeignKey"] = fk[0];
        }

        // ---- phase 2: the identity prerequisites, create-only --------------------------------
        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true);

        _output.WriteLine($"identity plans derived from evidence: {identities.Count}");

        var createdFirst = await MaterializeAsync(connectionString, identities);

        int companies;
        int securities;
        int identifiers;

        await using (var read = Context(connectionString, new ScopedWriteAuthorization()))
        {
            companies = await read.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securities = await read.Securities.CountAsync();
            identifiers = await read.Securities.SelectMany(security => security.Identifiers).CountAsync();
        }

        var identity = manifest.GetProperty("IdentityBackfill");

        Assert.Equal(identity.GetProperty("Companies").GetInt32(), companies);
        Assert.Equal(identity.GetProperty("Securities").GetInt32(), securities);
        Assert.Equal(identity.GetProperty("SecurityIdentifiers").GetInt32(), identifiers);
        Assert.Equal(identities.Count, securities);

        _output.WriteLine($"identity written: {companies} companies, {securities} securities, {identifiers} identifiers (created {createdFirst})");

        // ---- phase 3: the second pass creates nothing ----------------------------------------
        var createdSecond = await MaterializeAsync(connectionString, identities);

        Assert.Equal(0, createdSecond);

        await using (var after = Context(connectionString, new ScopedWriteAuthorization()))
        {
            Assert.Equal(companies, await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
            Assert.Equal(securities, await after.Securities.CountAsync());
            Assert.Equal(identifiers, await after.Securities.SelectMany(s => s.Identifiers).CountAsync());
        }

        receipt["Companies"] = companies;
        receipt["Securities"] = securities;
        receipt["SecurityIdentifiers"] = identifiers;
        receipt["IdentityCreatedFirstPass"] = createdFirst;
        receipt["IdentityCreatedSecondPass"] = createdSecond;

        // ---- phase 4: the 68, derived and landed ---------------------------------------------
        var landings = await ResolveAsync(connectionString, identities);

        var expected = manifest.GetProperty("CorporateActionBackfill").GetProperty("Count").GetInt32();

        Assert.Equal(expected, landings.Count);

        var landedFirst = 0;

        foreach (var landing in landings)
        {
            if (await LandAsync(connectionString, landing))
            {
                landedFirst++;
            }
        }

        Assert.Equal(expected, landedFirst);

        // ---- phase 5: the second landing is all duplicates -----------------------------------
        var landedSecond = 0;

        foreach (var landing in landings)
        {
            if (await LandAsync(connectionString, landing))
            {
                landedSecond++;
            }
        }

        Assert.Equal(0, landedSecond);

        await using (var verify = Context(connectionString, new ScopedWriteAuthorization()))
        {
            var actions = await verify.Set<CorporateAction>().CountAsync();

            Assert.Equal(expected, actions);

            var dangling = await verify.Database
                .SqlQueryRaw<int>(
                    "select count(*)::int as \"Value\" from corporate_actions ca "
                    + "where not exists (select 1 from securities s where s.id = ca.security_id)")
                .SingleAsync();

            Assert.Equal(0, dangling);

            // Nothing outside the minimal chain was created.
            Assert.Equal(0, await verify.Set<AI.Investment.Domain.Evidence.Determination>().CountAsync());

            receipt["CorporateActions"] = actions;
            receipt["CorporateActionsLandedFirstPass"] = landedFirst;
            receipt["CorporateActionsLandedSecondPass"] = landedSecond;
            receipt["DanglingSecurityIds"] = dangling;
            receipt["Determinations"] = 0;
            receipt["DistinctActionSecurities"] = await verify.Database
                .SqlQueryRaw<int>("select count(distinct security_id)::int as \"Value\" from corporate_actions")
                .SingleAsync();
        }

        _output.WriteLine($"actions landed: {landedFirst} first pass, {landedSecond} second pass");

        // ---- phase 6: the content digests, against the sealed values --------------------------
        var digests = await ContentDigestsAsync(connectionString);

        Assert.Equal(identity.GetProperty("CompanyContentDigest").GetString(), digests.Company);
        Assert.Equal(identity.GetProperty("IdentityContentDigest").GetString(), digests.Identity);
        Assert.Equal(
            manifest.GetProperty("CorporateActionBackfill").GetProperty("ContentDigest").GetString(),
            digests.Action);

        receipt["CompanyContentDigest"] = digests.Company;
        receipt["IdentityContentDigest"] = digests.Identity;
        receipt["CorporateActionContentDigest"] = digests.Action;

        foreach (var (key, value) in receipt.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            _output.WriteLine($"{key} = {value}");
        }

        WriteReceipt(receipt);
    }

    // ---- the seam ------------------------------------------------------------------------------

    /// <summary>Materialises the cumulative identity once, and reports how many rows it created.</summary>
    private static async Task<int> MaterializeAsync(string connectionString, List<Dom4dIdentity> identities)
    {
        var created = 0;

        foreach (var identity in identities)
        {
            var authorization = new ScopedWriteAuthorization();

            await using var context = Context(connectionString, authorization);

            var materializer = new SecurityMasterMaterializer(
                new CompanyRepository(context),
                new SecurityRepository(context),
                new ContextUnitOfWork(context),
                Gateway(context, authorization),
                new FixedCorrelation(),
                new FixedClock(Now));

            var result = await materializer.MaterializeAsync(
                new SymbolMaterialization(
                    identity.VendorSymbol,
                    identity.Cik,
                    identity.HasVendorSeries
                        ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                        : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                    identity.Stage + ": evidence-backed instrument identity",
                    identity.SeriesFirst,
                    identity.SeriesLast,
                    0),
                identity.IssuerName,
                identity.IssuerClaims);

            if (result.Outcome == MaterializationOutcome.Created)
            {
                created++;
            }
        }

        return created;
    }

    /// <summary>Every corpus candidate whose Security resolves as at its own event date.</summary>
    /// <remarks>
    /// Identity is resolved as at the instant the claim became knowable, not as at now: which security
    /// a vendor symbol denoted is a historical question, and a symbol recycled since would otherwise
    /// attach an old split to the wrong instrument.
    /// </remarks>
    private static async Task<List<Landing>> ResolveAsync(string connectionString, List<Dom4dIdentity> identities)
    {
        var bySymbol = identities.ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);
        var halves = Dom4dLandingSet.ArchiveHalves();
        var landings = new List<Landing>();

        await using var context = Context(connectionString, new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var (symbol, eventDate) in Dom4dLandingSet.Corpus())
        {
            if (!bySymbol.TryGetValue(symbol, out var identity))
            {
                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;

            var resolution = await resolver.ResolveAsync(kind, value, source, Dom4dLandingSet.PublishedAt(eventDate));

            if (!resolution.IsResolved || resolution.SecurityId is not { } securityId)
            {
                continue;
            }

            var key = Dom4dLandingSet.Key(symbol, eventDate);

            Assert.True(halves.ContainsKey(key), $"no verified archive entry for {key}");

            var (ratio, sha) = halves[key];

            landings.Add(new Landing(symbol, eventDate, securityId, ratio, sha));
        }

        return landings;
    }

    /// <summary>Lands one action through the gateway, or reports it as already held.</summary>
    private static async Task<bool> LandAsync(string connectionString, Landing landing)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = Context(connectionString, authorization);

        var store = new EfCorporateActionStore(context);

        var candidate = new CorporateActionCandidateV2(
            landing.SecurityId,
            landing.Ratio.Numerator < landing.Ratio.Denominator ? WireKind.ReverseSplit : WireKind.Split,
            landing.Ratio,
            null,
            landing.Effective,
            null,
            null,
            Dom4dLandingSet.EodhdSplits,
            $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}",
            ContentHash.Create(landing.ArchiveSha256));

        Assert.True(CorporateActionV2Rule.Validate(candidate).IsAccepted);

        var translated = CorporateActionTranslation.TranslateV2(
            candidate, Dom4dLandingSet.PublishedAt(landing.Effective), Now);

        Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

        var action = translated.Action!;

        if (await store.FindByFingerprintAsync(action.DeduplicationFingerprint) is not null)
        {
            return false;
        }

        var proposal = ActionProposal.Create(
            CorrelationId.New(),
            Capability.ReferenceDataManagement,
            ActionType.Create(CorporateActionLandingService.LandingActionType),
            ActionTarget.Create("Security", action.SecurityId.ToString()),
            new Dom5cLandingParameters(landing.VendorSymbol, landing.Effective),
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service("DOM5C-deployment"),
            "corporate-action:" + action.DeduplicationFingerprint,
            Now);

        var outcome = await Gateway(context, authorization).DispatchAsync(proposal, async ct =>
        {
            await store.AppendAsync(action, ct);

            return action;
        });

        Assert.True(outcome.WasExecuted, $"{landing.VendorSymbol}: {outcome.Reason}");

        return true;
    }

    // ---- the digests ---------------------------------------------------------------------------

    /// <summary>
    /// The three content digests, computed over the deployed rows by the same rules the manifest states.
    /// </summary>
    /// <remarks>
    /// Surrogate ids are excluded from all three: they are assigned at materialisation and differ
    /// between deployments, so including one would make a correct deployment fail to match the sealed
    /// value.
    /// </remarks>
    private static async Task<(string Company, string Identity, string Action)> ContentDigestsAsync(string connectionString)
    {
        await using var context = Context(connectionString, new ScopedWriteAuthorization());

        var companies = await context.Database
            .SqlQueryRaw<string>("select cik || '|' || name as \"Value\" from companies order by cik")
            .ToListAsync();

        var identifiers = await context.Database
            .SqlQueryRaw<string>(
                "select c.cik || '|' || i.kind || '|' || i.source_id || '|' || i.value || '|' "
                + "|| i.valid_from || '|' || i.valid_to as \"Value\" "
                + "from security_identifiers i "
                + "join securities s on s.id = i.security_id "
                + "join companies c on c.id = s.company_id "
                + "order by c.cik, i.kind, i.source_id, i.value, i.valid_from")
            .ToListAsync();

        var actions = await context.Database
            .SqlQueryRaw<string>(
                "select source_record_id || '|' || type || '|' || effective_date || '|' "
                + "|| split_new_shares || '|' || split_old_shares || '|' || source_id || '|' "
                + "|| evidence_content_hash as \"Value\" from corporate_actions order by source_record_id")
            .ToListAsync();

        return (
            Digest("dom5a-company-content@1", companies),
            Digest("dom5a-identity-content@1", identifiers),
            Digest("dom5a-corporate-action-content@1", actions));
    }

    /// <summary>The schema literal, the row count, then the lines - joined by LF, no trailing newline.</summary>
    private static string Digest(string schema, List<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>Writes the receipt, when the operator asked for one.</summary>
    private static void WriteReceipt(Dictionary<string, object> receipt)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        File.WriteAllText(
            path,
            System.Text.Json.JsonSerializer.Serialize(
                receipt.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
                ReceiptFormat));
    }

    // ---- wiring --------------------------------------------------------------------------------

    private static AppDbContext Context(string connectionString, IWriteAuthorization authorization) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, authorization);

    private static ActionGateway Gateway(AppDbContext context, ScopedWriteAuthorization authorization) =>
        new(
            new PolicyEngine(),
            new DeploymentPolicyContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            new FixedClock(Now));

    private sealed record Dom5cLandingParameters(string Symbol, DateOnly Effective) : IActionParameters
    {
        public string Describe() =>
            $"deploy split for {Symbol} effective {Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
    }

    private sealed class ContextUnitOfWork(AppDbContext context) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            context.SaveChangesAsync(cancellationToken);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed class FixedCorrelation : ICorrelationContext
    {
        public CorrelationId Current { get; } = CorrelationId.New();
    }

    /// <summary>
    /// The deployment's own policy context: one capability, at the lowest risk tier, nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same shape every rehearsal used, and the reason it is supplied rather than read from
    /// configuration is worth stating. <c>ConfiguredPolicyContextProvider</c> answers "is the running
    /// system allowed to act on its own", which for an unattended host is correctly <em>no</em> -
    /// production's own configuration defines no capabilities and no kill-switch setting, so it fails
    /// closed. This is not the running system acting on its own; it is an operator executing a sealed,
    /// rehearsed deployment under an explicit acknowledgement.
    /// </para>
    /// <para>
    /// It grants exactly <see cref="Capability.ReferenceDataManagement"/>. Nothing here can execute a
    /// trade, move capital, or touch any capability the deployment does not need, and the policy engine
    /// denies every capability not named.
    /// </para>
    /// </remarks>
    private sealed class DeploymentPolicyContext : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PolicyContext.Create(
                "Dom5cDeployment",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }
}
