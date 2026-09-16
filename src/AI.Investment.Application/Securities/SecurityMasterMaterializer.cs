using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Application.Securities;

/// <summary>What one symbol's materialisation attempt did.</summary>
public enum MaterializationOutcome
{
    Unknown = 0,

    /// <summary>The rows the plan proposed were created.</summary>
    Created = 1,

    /// <summary>They already existed, unchanged. Nothing was written.</summary>
    AlreadyPresent = 2,

    /// <summary>The plan does not propose rows for this symbol.</summary>
    NotMaterialisable = 3,

    /// <summary>Existing identity disagrees with the plan. Refused rather than overwritten.</summary>
    ConflictingIdentity = 4,

    /// <summary>The seam refused.</summary>
    Denied = 5,
}

/// <summary>One symbol's result.</summary>
public sealed record MaterializationResult(
    string VendorSymbol,
    MaterializationOutcome Outcome,
    SecurityId? SecurityId,
    string Detail);

/// <summary>Audit parameters. No credential, no payload.</summary>
internal sealed record MaterializationParameters(string VendorSymbol, string Cik, string Rows)
    : IActionParameters
{
    public string Describe() => $"materialize identity for cik {Cik} ({VendorSymbol}): {Rows}";
}

/// <summary>
/// Materialises the identity rows a <see cref="SecurityMasterMaterializationPlan"/> proposes.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It creates only what the plan proposes, and the plan proposes only what the sealed
/// declaration supports.</strong> There is no path here that invents a Security from a ticker
/// string, a CIK or a vendor key - those three refusals live in the plan, and this type never
/// second-guesses them.
/// </para>
/// <para>
/// <strong>Idempotent by lookup, not by exception.</strong> A second run finds the company by CIK
/// and the security by its existing identifier assertion, and reports <c>AlreadyPresent</c> without
/// writing. Existing identity that disagrees with the plan is a refusal, never an overwrite: an
/// identifier assertion is append-only evidence, and rewriting one would change what the platform
/// believes was claimed.
/// </para>
/// <para>
/// <strong>Every write goes through the action gateway</strong>, so policy, the kill switch,
/// idempotency, audit and authorisation all apply. Reference-data management is exactly the
/// capability this is, and the persistence guard would refuse the save without the window the
/// gateway opens.
/// </para>
/// </remarks>
public sealed class SecurityMasterMaterializer
{
    /// <summary>The action type every materialisation is classified as.</summary>
    public const string MaterializeActionType = "security-master.materialize-identity";

    private readonly ICompanyRepository _companies;
    private readonly ISecurityRepository _securities;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IActionGateway _gateway;
    private readonly ICorrelationContext _correlation;
    private readonly IClock _clock;

    public SecurityMasterMaterializer(
        ICompanyRepository companies,
        ISecurityRepository securities,
        IUnitOfWork unitOfWork,
        IActionGateway gateway,
        ICorrelationContext correlation,
        IClock clock)
    {
        _companies = companies ?? throw new ArgumentNullException(nameof(companies));
        _securities = securities ?? throw new ArgumentNullException(nameof(securities));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _correlation = correlation ?? throw new ArgumentNullException(nameof(correlation));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Materialises one symbol's identity, or reports why it did not.</summary>
    public async Task<MaterializationResult> MaterializeAsync(
        SymbolMaterialization symbol,
        string issuerName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(symbol);

        if (symbol.Category is not (IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
            or IdentityEvidenceCategory.SecurityOnlyIntervalMissing))
        {
            return new MaterializationResult(
                symbol.VendorSymbol,
                MaterializationOutcome.NotMaterialisable,
                null,
                symbol.Reason);
        }

        var assertionSource = SourceId.Create(SecurityMasterMaterializationPlan.VendorSymbolAssertionSource);
        var wantsIdentifier = symbol.Category == IdentityEvidenceCategory.SufficientForSecurityAndIdentifier;

        // ---- already present? ---------------------------------------------------------------
        if (wantsIdentifier)
        {
            var existing = await _securities
                .FindByIdentifierAsAtAsync(
                    SecurityIdentifierKind.VendorSymbol,
                    symbol.VendorSymbol,
                    assertionSource,
                    symbol.SeriesFirstBarDate!.Value,
                    cancellationToken)
                .ConfigureAwait(false);

            if (existing.Count == 1)
            {
                return new MaterializationResult(
                    symbol.VendorSymbol,
                    MaterializationOutcome.AlreadyPresent,
                    existing[0],
                    "The identifier assertion this plan proposes is already held, unchanged.");
            }

            if (existing.Count > 1)
            {
                return new MaterializationResult(
                    symbol.VendorSymbol,
                    MaterializationOutcome.ConflictingIdentity,
                    null,
                    $"{existing.Count} securities already assert '{symbol.VendorSymbol}' from "
                    + $"{assertionSource} over this interval. Refused rather than adding a third.");
            }
        }

        var cik = Cik.Create(symbol.Cik);
        var heldCompany = await _companies.FindByCikAsync(cik, cancellationToken).ConfigureAwait(false);

        var now = _clock.UtcNow;

        var proposal = ActionProposal.Create(
            _correlation.Current,
            Capability.ReferenceDataManagement,
            ActionType.Create(MaterializeActionType),
            ActionTarget.Create("Cik", symbol.Cik),
            new MaterializationParameters(
                symbol.VendorSymbol,
                symbol.Cik,
                wantsIdentifier ? "Company,Security,SecurityIdentifier" : "Company,Security"),
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service(nameof(SecurityMasterMaterializer)),

            // The CIK and the symbol together: re-running the plan proposes the same action, so the
            // seam suppresses the repeat before the effect runs.
            idempotencyKey: $"materialize-identity:{symbol.Cik}:{symbol.VendorSymbol}",
            now);

        SecurityId? created = null;

        var outcome = await _gateway
            .DispatchAsync(
                proposal,
                async ct =>
                {
                    var company = heldCompany;

                    if (company is null)
                    {
                        company = Company.Create(CompanyId.New(), issuerName, now, cik: cik);
                        _companies.Add(company);
                    }

                    var security = Security.Create(SecurityId.New(), company.Id, now);

                    if (wantsIdentifier)
                    {
                        // Bounded by the held series extent - evidence about the feed, and recorded
                        // as that. Never the acquisition window.
                        security.AssertIdentifier(SecurityIdentifier.Assert(
                            SecurityIdentifierKind.VendorSymbol,
                            symbol.VendorSymbol,
                            symbol.SeriesFirstBarDate!.Value,
                            symbol.SeriesLastBarDate,
                            assertionSource));
                    }

                    _securities.Add(security);

                    await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

                    created = security.Id;
                    return security.Id;
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (!outcome.WasExecuted)
        {
            return new MaterializationResult(
                symbol.VendorSymbol,
                outcome.Status == ActionOutcomeStatus.DuplicateSuppressed
                    ? MaterializationOutcome.AlreadyPresent
                    : MaterializationOutcome.Denied,
                null,
                outcome.Reason);
        }

        return new MaterializationResult(
            symbol.VendorSymbol,
            MaterializationOutcome.Created,
            created,
            wantsIdentifier
                ? $"Security created and '{symbol.VendorSymbol}' asserted from {assertionSource} "
                  + $"over {symbol.SeriesFirstBarDate:yyyy-MM-dd}..{symbol.SeriesLastBarDate:yyyy-MM-dd}."
                : "Security created. No vendor series exists under this key, so no identifier "
                  + "assertion could be bounded and none was invented.");
    }
}
