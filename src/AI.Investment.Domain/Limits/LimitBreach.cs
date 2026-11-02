using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Limits;

/// <summary>One limit that would be exceeded, and by what.</summary>
/// <remarks>
/// The engine reports every breach it finds rather than the first, because a proposal stopped by
/// three ceilings at once needs a different response from one stopped by a single marginal
/// overshoot, and only the full list distinguishes them.
/// </remarks>
public sealed record LimitBreach
{
    private LimitBreach(LimitKind kind, string explanation, RiskReasonCode reason, bool notEvaluable)
    {
        Kind = kind;
        Explanation = explanation;
        Reason = reason;
        NotEvaluable = notEvaluable;
    }

    public LimitKind Kind { get; }

    /// <summary>What was proposed, what the ceiling is, and therefore why this was refused.</summary>
    public string Explanation { get; }

    /// <summary>The typed reason. <see cref="RiskReasonCode.None"/> on a breach created without one.</summary>
    public RiskReasonCode Reason { get; }

    /// <summary>True when the limit could not be measured rather than was exceeded. Either way it refuses.</summary>
    public bool NotEvaluable { get; }

    public static LimitBreach Create(LimitKind kind, string explanation) =>
        Create(kind, explanation, RiskReasonCode.None, notEvaluable: false);

    /// <summary>A breach carrying its typed reason, and whether it was unmeasurable rather than exceeded.</summary>
    public static LimitBreach Create(LimitKind kind, string explanation, RiskReasonCode reason, bool notEvaluable)
    {
        if (string.IsNullOrWhiteSpace(explanation))
        {
            throw new DomainValidationException(
                nameof(explanation),
                "A breach must say what was exceeded and by how much. 'Limit exceeded' tells an " +
                "operator nothing they can act on.");
        }

        return new LimitBreach(kind, explanation.Trim(), reason, notEvaluable);
    }

    public override string ToString() => $"{Kind}: {Explanation}";
}
