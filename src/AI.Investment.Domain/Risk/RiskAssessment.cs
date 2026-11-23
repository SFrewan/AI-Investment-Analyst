using System.Globalization;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Risk;

/// <summary>
/// One proposed action, as risk sees it: the proposal, the SecurityId it acts on, the side, a positive
/// quantity, the evaluation price, the market snapshot's facts and the book.
/// </summary>
/// <remarks>
/// Every input is supplied; nothing here fetches a price, reads a clock or touches a store. A missing
/// input is a NotEvaluable result, never a guess.
/// </remarks>
public sealed record RiskAssessmentRequest(
    ActionProposal Proposal,
    SecurityId SecurityId,
    RiskSide Side,
    decimal Quantity,
    Money? EvaluationPrice,
    DateTime? MarketDataObservedAtUtc,
    decimal? AverageDailyVolume,
    string? Sector,
    RiskPortfolioSnapshot Portfolio,
    StrategyRiskInput? Strategy = null)
{
    /// <summary>The market snapshot's semantic digest: price, observation time, volume and sector.</summary>
    public string MarketSnapshotDigest() => SemanticDigest.Of("rk-1-market-snapshot@1",
    [
        "security=" + RiskPortfolioSnapshot.Key(SecurityId),
        "price=" + (EvaluationPrice is { } p ? RiskPortfolioSnapshot.Amount(p) : "unsupplied"),
        "observedAt=" + (MarketDataObservedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "unsupplied"),
        "averageDailyVolume=" + (AverageDailyVolume?.ToString(CultureInfo.InvariantCulture) ?? "unsupplied"),
        "sector=" + (Sector ?? "unsupplied"),
    ]);
}

/// <summary>
/// The deterministic, immutable risk assessment of one proposed action (master architecture §4.1, §9.1
/// layer 2): authoritative for refusal, and nothing more.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It decides; it does not act.</strong> An Accepted assessment authorises nothing - not an
/// order, not a venue call, not Shari'ah eligibility. The kill switch, the policy engine, the Shari'ah
/// execution gate and approval all still stand between it and any effect, and none of them reads it as
/// permission. A Refused assessment is final: no upper layer may overturn it.
/// </para>
/// <para>
/// <strong>Not the AI agent's <c>RiskAssessment</c>.</strong> That type is narrative analysis (§9.1
/// layer 1) and is advisory. This one shares nothing with it and cannot be built from it.
/// </para>
/// </remarks>
public sealed record RiskAssessment(
    Guid AssessmentId,
    Guid ProposalId,
    SecurityId SecurityId,
    DateTime EvaluatedAtUtc,
    RiskDecision Decision,
    IReadOnlyList<LimitCheckResult> LimitResults,
    string PolicyVersion,
    string PolicyDigest,
    string PortfolioDigest,
    string MarketSnapshotDigest,
    string InputDigest,
    StrategyId? StrategyId = null)
{
    /// <summary>Always false. Acceptance by risk authorises no execution.</summary>
    public static bool AuthorizesExecution => false;

    /// <summary>Always false. Risk acceptance says nothing about Shari'ah eligibility, and the converse holds.</summary>
    public static bool ImpliesShariahEligibility => false;

    /// <summary>Always false. There is no override state and no way to turn a refusal into acceptance.</summary>
    public static bool RefusalOverridable => false;

    /// <summary>The RiskAssessmentDigest: the input digest, the decision and every result, sorted.</summary>
    public string Digest() => SemanticDigest.Of("rk-1-risk-assessment@1",
    [
        "input=" + InputDigest,
        "decision=" + Decision,
        .. LimitResults.Select(ResultLine).Order(StringComparer.Ordinal),
    ]);

    internal static string ResultLine(LimitCheckResult r) => string.Join('|',
        "result", r.Kind, r.Status, r.Reason,
        r.ObservedValue?.ToString(CultureInfo.InvariantCulture) ?? "-",
        r.LimitValue?.ToString(CultureInfo.InvariantCulture) ?? "-",
        r.Unit);
}

/// <summary>
/// Assesses one proposed action against a risk policy. A pure function of the request, the policy and
/// the supplied evaluation instant; it reuses <see cref="LimitEngine"/> for every limit.
/// </summary>
public static class RiskAssessor
{
    public static RiskAssessment Assess(RiskAssessmentRequest request, RiskPolicy policy, DateTime evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        DateRange.EnsureUtc(evaluatedAtUtc, nameof(evaluatedAtUtc));

        var inputDigest = InputDigest(request, policy, evaluatedAtUtc);
        var results = Preconditions(request, policy).ToList();

        if (results.Count == 0)
        {
            var evaluation = LimitEngine.EvaluateDetailed(
                request.Proposal,
                request.Portfolio.ToExposureSnapshot(),
                policy.Limits,
                evaluatedAtUtc,
                new LimitOrderContext(request.Quantity, request.EvaluationPrice, request.MarketDataObservedAtUtc, request.AverageDailyVolume, request.Sector));

            results.AddRange(IsVerifiedReduction(request)
                ? evaluation.Results.Select(r => ExposureIncreasing.Contains(r.Kind)
                    ? new LimitCheckResult(r.Kind, LimitCheckStatus.Pass, null, r.LimitValue, r.Unit, RiskReasonCode.None,
                        "a sell no larger than the held long position reduces this exposure and cannot breach it.")
                    : r)
                : evaluation.Results);

            if (!policy.Limits.RefusesEverything)
            {
                foreach (var kind in policy.RequiredKinds.Where(k => evaluation.Results.All(r => r.Kind != k)))
                {
                    results.Add(new LimitCheckResult(kind, LimitCheckStatus.NotEvaluable, null, null, string.Empty,
                        RiskReasonCode.LimitConfigurationMissing,
                        $"the policy requires a {kind} limit and none is configured; it is not assumed to be unlimited."));
                }
            }

            // PAPER-REAL-READINESS-1: the strategy's own limits, in addition to - never instead of - the account limits.
            if (request.Strategy is { } strategy)
            {
                results.AddRange(StrategyRiskEvaluator.Evaluate(strategy, request.SecurityId, request.Side, request.Quantity, request.EvaluationPrice!, request.AverageDailyVolume));
            }
        }

        var ordered = results
            .OrderBy(r => r.Kind).ThenBy(r => r.Reason).ThenBy(r => r.Status)
            .ToList();

        return new RiskAssessment(
            DeterministicId(inputDigest),
            request.Proposal.ProposalId,
            request.SecurityId,
            evaluatedAtUtc,
            Decide(ordered),
            ordered,
            policy.Version,
            policy.Digest(),
            request.Portfolio.Digest(),
            request.MarketSnapshotDigest(),
            inputDigest,
            request.Strategy?.Strategy.StrategyId);
    }

    /// <summary>The exposure limits a verified reduction cannot breach. Per-order, daily, liquidity and data-age limits still apply.</summary>
    private static readonly LimitKind[] ExposureIncreasing = [LimitKind.MaxTotalExposure, LimitKind.MaxConcentration, LimitKind.MaxSectorExposure];

    /// <summary>
    /// PAPER-FOUNDATION-1-R: a sell is a verified reduction when the book states a held quantity for the same
    /// SecurityId that is at least the sell quantity. The limit engine still treats every exposure as additive
    /// (unchanged); only the assessment recognises that such a sell lowers total, single-name and sector
    /// exposure. A sell of unknown or insufficient holdings is assessed exactly as before.
    /// </summary>
    internal static bool IsVerifiedReduction(RiskAssessmentRequest request) =>
        request.Side == RiskSide.Sell
        && request.Quantity > 0m
        && request.Portfolio.Positions.FirstOrDefault(p => p.SecurityId == request.SecurityId) is { HeldQuantity: { } held }
        && held >= request.Quantity;

    /// <summary>Any Fail refuses; otherwise any NotEvaluable is NotEvaluable; otherwise Accepted. No vote, no weighting.</summary>
    public static RiskDecision Decide(IReadOnlyCollection<LimitCheckResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        if (results.Count == 0 || results.Any(r => r.Status is LimitCheckStatus.Unknown))
        {
            return RiskDecision.NotEvaluable;
        }

        return results.Any(r => r.Status == LimitCheckStatus.Fail) ? RiskDecision.Refused
            : results.Any(r => r.Status == LimitCheckStatus.NotEvaluable) ? RiskDecision.NotEvaluable
            : RiskDecision.Accepted;
    }

    /// <summary>
    /// The request's own validity, before any limit: a positive quantity, a stated side, a positive price
    /// in the policy's currency, a book in the policy's currency, a proposal that targets exactly this
    /// SecurityId, and an estimated exposure that equals quantity times price.
    /// </summary>
    internal static IEnumerable<LimitCheckResult> Preconditions(RiskAssessmentRequest request, RiskPolicy policy, bool checkQuantity = true)
    {
        if (checkQuantity && request.Quantity <= 0m)
        {
            yield return Refusal(LimitCheckStatus.Fail, RiskReasonCode.InvalidQuantity,
                "the quantity must be positive; zero is not a trade and a negative quantity is malformed. Direction is the side.");
        }

        if (request.Side is not (RiskSide.Buy or RiskSide.Sell))
        {
            yield return Refusal(LimitCheckStatus.Fail, RiskReasonCode.InvalidSide, "the side must be Buy or Sell.");
        }

        if (!string.Equals(request.Proposal.Target.Identifier, RiskPortfolioSnapshot.Key(request.SecurityId), StringComparison.OrdinalIgnoreCase))
        {
            yield return Refusal(LimitCheckStatus.Fail, RiskReasonCode.SecurityIdentityMismatch,
                $"the proposal targets '{request.Proposal.Target}', not SecurityId {RiskPortfolioSnapshot.Key(request.SecurityId)}; a ticker or other label is never the risk identity.");
        }

        if (request.EvaluationPrice is not { } price)
        {
            yield return Refusal(LimitCheckStatus.NotEvaluable, RiskReasonCode.MissingPrice, "no evaluation price was supplied; none is fetched or assumed.");
            yield break;
        }

        if (!price.IsPositive)
        {
            yield return Refusal(LimitCheckStatus.NotEvaluable, RiskReasonCode.InvalidPrice, "the evaluation price must be positive.");
            yield break;
        }

        if (price.Currency != policy.Currency || request.Portfolio.Currency != policy.Currency
            || request.Proposal.Economics.EstimatedExposure.Currency != policy.Currency)
        {
            yield return Refusal(LimitCheckStatus.NotEvaluable, RiskReasonCode.CurrencyMismatch,
                $"the price, book and proposal must all be in the policy currency {policy.Currency}; no exchange rate is assumed.");
            yield break;
        }

        if (checkQuantity && request.Quantity > 0m && request.Proposal.Economics.EstimatedExposure.Amount != request.Quantity * price.Amount)
        {
            yield return Refusal(LimitCheckStatus.Fail, RiskReasonCode.ExposureInconsistent,
                string.Create(CultureInfo.InvariantCulture,
                    $"the proposal's estimated exposure {request.Proposal.Economics.EstimatedExposure} is not quantity {request.Quantity} times price {price}."));
        }
    }

    internal static string InputDigest(RiskAssessmentRequest request, RiskPolicy policy, DateTime evaluatedAtUtc) =>
        SemanticDigest.Of("rk-1-risk-input@1",
        [
            "proposal=" + request.Proposal.ProposalId.ToString("D", CultureInfo.InvariantCulture),
            "capability=" + request.Proposal.Capability,
            "actionType=" + request.Proposal.ActionType,
            "target=" + request.Proposal.Target,
            "estimatedExposure=" + RiskPortfolioSnapshot.Amount(request.Proposal.Economics.EstimatedExposure),
            "estimatedCost=" + RiskPortfolioSnapshot.Amount(request.Proposal.Economics.EstimatedCost),
            "security=" + RiskPortfolioSnapshot.Key(request.SecurityId),
            "side=" + request.Side,
            "quantity=" + request.Quantity.ToString(CultureInfo.InvariantCulture),
            "market=" + request.MarketSnapshotDigest(),
            "portfolio=" + request.Portfolio.Digest(),
            "policy=" + policy.Digest(),
            "evaluatedAt=" + evaluatedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            // PAPER-REAL-READINESS-1: present only when a strategy is assessed, so every earlier input digest reproduces.
            .. (request.Strategy is { } s ? ["strategy=" + s.Digest()] : Array.Empty<string>()),
        ]);

    private static LimitCheckResult Refusal(LimitCheckStatus status, RiskReasonCode reason, string explanation) =>
        new(LimitKind.Unknown, status, null, null, string.Empty, reason, explanation);

    private static Guid DeterministicId(string digest) => new(Convert.FromHexString(digest[..32]));
}
