namespace AI.Investment.Domain.Securities;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: what kind of instrument a Security Master security is. Recorded only from an
/// authoritative source; never guessed from a ticker's shape, a name or an exchange suffix. The zero value is
/// <see cref="Unknown"/>, and Unknown makes real-security eligibility NotEvaluable - never a pass.
/// </summary>
public enum InstrumentClass
{
    /// <summary>No authoritative source has classified the security. The default, deliberately.</summary>
    Unknown = 0,
    CommonEquity = 1,
    PreferredEquity = 2,
    Etf = 3,
    Fund = 4,
    Adr = 5,
    Reit = 6,
    Bond = 7,
    Option = 8,
    Other = 9,
}

/// <summary>Which instrument classes future real-security paper may consider. Engineering scope, not a Shari'ah ruling.</summary>
public static class InstrumentClassPolicy
{
    /// <summary>The source recorded when no authoritative classification exists.</summary>
    public const string NoAuthoritativeSource = "NoAuthoritativeInstrumentClassSource";

    /// <summary>
    /// Null for <see cref="InstrumentClass.Unknown"/> (NotEvaluable); true only for common equity, the one class the paper
    /// pipeline's identity, risk and corporate-action rules are built for; false for every other known class.
    /// </summary>
    public static bool? Supported(InstrumentClass instrumentClass) => instrumentClass switch
    {
        InstrumentClass.Unknown => null,
        InstrumentClass.CommonEquity => true,
        _ => false,
    };
}
