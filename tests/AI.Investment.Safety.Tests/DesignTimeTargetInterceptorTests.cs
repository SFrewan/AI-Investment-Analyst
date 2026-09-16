using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Safety.Tests;

/// <summary>
/// The connection-time half of the targeting guard.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="DesignTimeTargetPolicyTests"/> covers the decision the factory makes when it resolves
/// a connection string. These cover the decision made again when a connection is actually opened,
/// which exists because the first one can be overridden.
/// </para>
/// <para>
/// The measured bypass: the EF tooling's <c>--connection</c> argument is applied to the context
/// after the factory has produced it, so the factory can approve a harmless database while the
/// tooling goes on to use a different one. With the factory pointed at a database holding all 13
/// migrations - which must report nothing pending - <c>migrations list --connection</c> reported all
/// 13 pending, which is only possible if the override was in force.
/// </para>
/// <para>
/// No test here opens a connection; <see cref="DesignTimeTargetInterceptor.Refuse"/> is pure.
/// </para>
/// </remarks>
public sealed class DesignTimeTargetInterceptorTests
{
    private const string Secret = "this is not a real password";
    private const string Token = DesignTimeTargetPolicy.AcknowledgementToken;

    private const string ProductionConnection =
        "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres;Password=" + Secret;

    /// <summary>
    /// The bypass, closed. The database the driver reports is protected and no token was supplied,
    /// so opening is refused however that connection came to be selected.
    /// </summary>
    [Fact]
    public void A_protected_database_reached_by_connection_override_is_refused()
    {
        var refusal = DesignTimeTargetInterceptor.Refuse(
            database: "ai_investment",
            connectionString: ProductionConnection,
            acknowledgement: null);

        Assert.NotNull(refusal);
        Assert.Contains("ai_investment", refusal, StringComparison.Ordinal);
    }

    /// <summary>
    /// The driver's own view of which database it is connected to wins over the string, because it
    /// is the stronger fact: a string can be overridden after it was inspected.
    /// </summary>
    [Fact]
    public void The_database_the_driver_reports_is_what_is_checked()
    {
        // The string names a harmless database; the live connection is on production. Refused.
        var refusal = DesignTimeTargetInterceptor.Refuse(
            database: "ai_investment",
            connectionString: "Host=127.0.0.1;Database=ai_investment_tests;Username=postgres",
            acknowledgement: null);

        Assert.NotNull(refusal);
    }

    /// <summary>When the driver has not resolved a name yet, the string is the fallback.</summary>
    [Fact]
    public void The_connection_string_is_the_fallback_when_no_database_is_reported()
    {
        Assert.NotNull(DesignTimeTargetInterceptor.Refuse(null, ProductionConnection, null));
        Assert.NotNull(DesignTimeTargetInterceptor.Refuse("   ", ProductionConnection, null));
    }

    [Theory]
    [InlineData("ai_investment_tests")]
    [InlineData("aiinv_f8replay_20260916t152026219z_235cca_rehearsal")]
    [InlineData("postgres")]
    public void A_non_protected_database_opens_without_ceremony(string database)
    {
        Assert.Null(DesignTimeTargetInterceptor.Refuse(database, null, acknowledgement: null));
    }

    [Fact]
    public void A_protected_database_opens_with_the_exact_acknowledgement()
    {
        Assert.Null(DesignTimeTargetInterceptor.Refuse("ai_investment", ProductionConnection, Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("i-understand-this-applies-schema-to-the-evidence-database")]
    [InlineData("I-UNDERSTAND-THIS-IS-THE-EVIDENCE-DATABASE")]
    public void A_wrong_acknowledgement_does_not_open_a_protected_database(string acknowledgement)
    {
        Assert.NotNull(DesignTimeTargetInterceptor.Refuse("ai_investment", ProductionConnection, acknowledgement));
    }

    [Theory]
    [InlineData("AI_Investment")]
    [InlineData("  ai_investment  ")]
    public void Case_and_whitespace_variants_are_still_protected(string database)
    {
        Assert.NotNull(DesignTimeTargetInterceptor.Refuse(database, null, acknowledgement: null));
    }

    /// <summary>A refusal is read by a person and may be pasted into a log.</summary>
    [Fact]
    public void A_refusal_never_contains_the_connection_string_or_password()
    {
        var refusal = DesignTimeTargetInterceptor.Refuse("ai_investment", ProductionConnection, null);

        Assert.NotNull(refusal);
        Assert.DoesNotContain(Secret, refusal, StringComparison.Ordinal);
        Assert.DoesNotContain(ProductionConnection, refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", refusal, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Neither half of the guard is redundant: the factory refuses an ambient production target that
    /// this interceptor would allow once a token is present, and this interceptor refuses an
    /// overridden target the factory never sees. Stated as a test so that removing either one fails.
    /// </summary>
    [Fact]
    public void The_two_halves_of_the_guard_cover_different_bypasses()
    {
        // The factory's half: ambient production is refused even WITH the token.
        var factoryDecision = DesignTimeTargetPolicy.Evaluate(
            ProductionConnection,
            DesignTimeTargetSource.AmbientConfiguration,
            Token);
        Assert.False(factoryDecision.Allowed);

        // The interceptor's half: that same target, once a token is present, is allowed to OPEN -
        // which is why the factory's source check cannot be dropped in favour of this one alone.
        Assert.Null(DesignTimeTargetInterceptor.Refuse("ai_investment", ProductionConnection, Token));

        // And the interceptor catches what the factory cannot see at all.
        Assert.NotNull(DesignTimeTargetInterceptor.Refuse("ai_investment", ProductionConnection, null));
    }
}
