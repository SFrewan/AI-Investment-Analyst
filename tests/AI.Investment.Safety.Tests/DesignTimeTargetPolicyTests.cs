using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Safety.Tests;

/// <summary>
/// The fail-closed test matrix for EF design-time database targeting.
/// </summary>
/// <remarks>
/// <para>
/// These exist because a bare <c>dotnet ef database update</c> in this repository resolved to
/// <c>ai_investment</c> - the evidence database - through the ordinary configuration order, and
/// would have applied schema to it. The fix is only worth as much as the proof that it refuses, so
/// every branch is driven here.
/// </para>
/// <para>
/// <strong>No test in this file touches a database.</strong> Every connection string is a literal
/// invented for the test and is never handed to a driver; <see cref="DesignTimeTargetPolicy"/> is
/// pure with respect to its inputs, reads no environment variable and opens no connection. The
/// password in each literal is a sentence with spaces in it - a shape no server issues - so the
/// "a refusal message never contains the connection string" check cannot pass by coincidence.
/// </para>
/// </remarks>
public sealed class DesignTimeTargetPolicyTests
{
    private const string Secret = "this is not a real password";
    private const string Token = DesignTimeTargetPolicy.AcknowledgementToken;

    private const string ProductionConnection =
        "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres;Password=" + Secret;

    private const string TestsConnection =
        "Host=127.0.0.1;Port=5432;Database=ai_investment_tests;Username=postgres;Password=" + Secret;

    private const string RehearsalConnection =
        "Host=127.0.0.1;Port=5432;Database=aiinv_f8replay_20260916t152026219z_235cca_rehearsal;"
        + "Username=postgres;Password=" + Secret;

    // ---------------------------------------------------------------------------------------
    // CASE 1. No override and no acknowledgement. This is the bare 'dotnet ef' command, and it
    // is the defect the whole stage exists to close: the connection string is real and it names
    // production, but it came from user secrets, so nobody chose it when they typed the command.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Case1_a_bare_command_with_no_override_and_no_acknowledgement_is_refused()
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            ProductionConnection,
            DesignTimeTargetSource.AmbientConfiguration,
            acknowledgement: null);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitProtectedWithoutExplicitTarget, decision.ExitCode);
        Assert.Equal("ai_investment", decision.Database);
        Assert.True(decision.IsProtectedDatabase);
    }

    // ---------------------------------------------------------------------------------------
    // CASE 2. An explicit production connection is still not enough on its own. A shell that
    // dot-sourced scripts\verify.local.ps1 has AIINV_DESIGNTIME_DB set to ai_investment already.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData(DesignTimeTargetSource.ExplicitOverride)]
    [InlineData(DesignTimeTargetSource.ExplicitEnvironment)]
    public void Case2_an_explicit_production_target_without_acknowledgement_is_refused(
        DesignTimeTargetSource source)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(ProductionConnection, source, acknowledgement: null);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitProtectedWithoutAcknowledgement, decision.ExitCode);
        Assert.False(decision.AcknowledgementSupplied);
    }

    // ---------------------------------------------------------------------------------------
    // CASE 3. The acknowledgement alone does not promote an ambient target. An acknowledgement
    // left set from an earlier deliberate run must not make the next bare command succeed.
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Case3_an_acknowledgement_without_an_explicit_target_is_refused()
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            ProductionConnection,
            DesignTimeTargetSource.AmbientConfiguration,
            Token);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitProtectedWithoutExplicitTarget, decision.ExitCode);

        // The token WAS supplied and is correctly reported as such. It simply does not carry the
        // decision on its own - that is what makes the authorisation two-part rather than one.
        Assert.True(decision.AcknowledgementSupplied);
    }

    // ---------------------------------------------------------------------------------------
    // CASE 4. A wrong acknowledgement is not a weak acknowledgement. Note the case variants:
    // the token is compared case-sensitively, so a half-remembered lowercase version refuses.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("i-understand-this-applies-schema-to-the-evidence-database")]
    [InlineData("I-UNDERSTAND-THIS-IS-THE-EVIDENCE-DATABASE")]
    [InlineData("I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE-X")]
    [InlineData("XI-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE")]
    public void Case4_a_wrong_acknowledgement_is_refused(string acknowledgement)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            ProductionConnection,
            DesignTimeTargetSource.ExplicitOverride,
            acknowledgement);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitProtectedWithoutAcknowledgement, decision.ExitCode);
        Assert.False(decision.AcknowledgementSupplied);
    }

    /// <summary>
    /// The scaffolding guard's token must not open this one. Scaffolding writes files and connects
    /// to nothing; this authorises applying schema.
    /// </summary>
    [Fact]
    public void The_scaffolding_opt_in_token_does_not_authorise_applying_schema()
    {
        Assert.NotEqual("I-UNDERSTAND-THIS-IS-THE-EVIDENCE-DATABASE", Token);
        Assert.False(DesignTimeTargetPolicy.IsAcknowledged("I-UNDERSTAND-THIS-IS-THE-EVIDENCE-DATABASE"));
    }

    // ---------------------------------------------------------------------------------------
    // CASE 5. The ordinary path stays open. Rehearsal and test databases need no ceremony, or
    // the guard would be routed around rather than used.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData(TestsConnection)]
    [InlineData(RehearsalConnection)]
    public void Case5_an_explicit_non_production_target_is_allowed_without_acknowledgement(
        string connectionString)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            connectionString,
            DesignTimeTargetSource.ExplicitOverride,
            acknowledgement: null);

        Assert.True(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitAllowed, decision.ExitCode);
        Assert.False(decision.IsProtectedDatabase);
    }

    /// <summary>
    /// A developer whose user secrets name a development database keeps working normally. Only a
    /// protected name is gated, so the guard does not punish the ordinary case.
    /// </summary>
    [Fact]
    public void An_ambient_non_production_target_is_allowed()
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            TestsConnection,
            DesignTimeTargetSource.AmbientConfiguration,
            acknowledgement: null);

        Assert.True(decision.Allowed);
    }

    // ---------------------------------------------------------------------------------------
    // CASE 6. Both halves supplied: allowed. This is the only door, and it opens.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData(DesignTimeTargetSource.ExplicitOverride)]
    [InlineData(DesignTimeTargetSource.ExplicitEnvironment)]
    public void Case6_an_explicit_production_target_with_the_exact_acknowledgement_is_allowed(
        DesignTimeTargetSource source)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(ProductionConnection, source, Token);

        Assert.True(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitAllowed, decision.ExitCode);
        Assert.True(decision.IsProtectedDatabase);
        Assert.True(decision.AcknowledgementSupplied);
    }

    /// <summary>A shell adds surrounding whitespace to a value. Nothing else is tolerated.</summary>
    [Theory]
    [InlineData(" " + Token)]
    [InlineData(Token + " ")]
    [InlineData("\t" + Token + "\r\n")]
    public void Surrounding_whitespace_on_the_acknowledgement_is_tolerated(string acknowledgement)
    {
        Assert.True(DesignTimeTargetPolicy.IsAcknowledged(acknowledgement));
    }

    // ---------------------------------------------------------------------------------------
    // CASE 7. The protected name is recognised however the connection string spells the key.
    // The guard is on the NAME, so an alternative key must not be a way past it.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData("Host=127.0.0.1;Database=ai_investment;Username=postgres")]
    [InlineData("Host=127.0.0.1;database=ai_investment;Username=postgres")]
    [InlineData("Host=127.0.0.1;DATABASE=ai_investment;Username=postgres")]
    [InlineData("Host=127.0.0.1;Db=ai_investment;Username=postgres")]
    [InlineData("Host=127.0.0.1;Initial Catalog=ai_investment;Username=postgres")]
    [InlineData("Host=127.0.0.1;Initial  Catalog=ai_investment;Username=postgres")]
    [InlineData("Database=ai_investment")]
    [InlineData("Database=ai_investment;")]
    [InlineData("Host=127.0.0.1;  Database  =  ai_investment  ;Username=postgres")]
    [InlineData("Host=127.0.0.1;Database=\"ai_investment\";Username=postgres")]
    [InlineData("Host=127.0.0.1;Database='ai_investment';Username=postgres")]
    public void Case7_the_protected_database_is_recognised_through_connection_string_syntax(
        string connectionString)
    {
        Assert.Equal("ai_investment", DesignTimeTargetPolicy.ReadDatabaseName(connectionString));

        var decision = DesignTimeTargetPolicy.Evaluate(
            connectionString,
            DesignTimeTargetSource.ExplicitOverride,
            acknowledgement: null);

        Assert.False(decision.Allowed);
        Assert.True(decision.IsProtectedDatabase);
    }

    // ---------------------------------------------------------------------------------------
    // CASE 8. Case and whitespace variants of the database NAME behave deterministically.
    //
    // Compared case-insensitively, which refuses MORE spellings rather than fewer. PostgreSQL
    // would treat 'AI_Investment' in a connection string as a different database, so this is
    // strictly the cautious direction: the worst outcome is an unnecessary refusal that an
    // operator resolves by supplying the token.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData("AI_Investment")]
    [InlineData("AI_INVESTMENT")]
    [InlineData("Ai_Investment")]
    [InlineData("  ai_investment  ")]
    public void Case8_case_and_whitespace_variants_of_the_protected_name_are_treated_as_protected(
        string database)
    {
        Assert.True(DesignTimeTargetPolicy.IsProtected(database));

        var decision = DesignTimeTargetPolicy.Evaluate(
            $"Host=127.0.0.1;Database={database};Username=postgres",
            DesignTimeTargetSource.ExplicitOverride,
            acknowledgement: null);

        Assert.False(decision.Allowed);
    }

    /// <summary>
    /// The sibling names must not be caught by the protected-name check. A guard that refuses the
    /// tests database is a guard that gets disabled.
    /// </summary>
    [Theory]
    [InlineData("ai_investment_tests")]
    [InlineData("ai_investment_dev")]
    [InlineData("aiinv_f8replay_20260916t152026219z_235cca_rehearsal")]
    [InlineData("postgres")]
    public void A_name_that_merely_starts_with_the_protected_name_is_not_protected(string database)
    {
        Assert.False(DesignTimeTargetPolicy.IsProtected(database));
    }

    // ---------------------------------------------------------------------------------------
    // CASE 9. Where safety cannot be established, refuse. Not "assume it is fine".
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Username=postgres")]
    [InlineData("Host=127.0.0.1;Database=;Username=postgres")]
    [InlineData("Host=127.0.0.1;Database=   ;Username=postgres")]
    [InlineData("not a connection string at all")]
    [InlineData("")]
    [InlineData("   ")]
    public void Case9_a_connection_string_that_does_not_name_a_database_is_refused(string connectionString)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            connectionString,
            DesignTimeTargetSource.ExplicitOverride,
            acknowledgement: null);

        Assert.False(decision.Allowed);
        Assert.Contains(
            decision.ExitCode,
            new[] { DesignTimeTargetPolicy.ExitDatabaseNotNamed, DesignTimeTargetPolicy.ExitNoConnectionString });
    }

    /// <summary>
    /// Two different database names in one string is the interesting malformed case, because a
    /// first-match guard and the driver can disagree about which one is real - and the disagreement
    /// IS the bypass. Refused rather than resolved.
    /// </summary>
    [Theory]
    [InlineData("Host=127.0.0.1;Database=ai_investment_tests;Database=ai_investment")]
    [InlineData("Host=127.0.0.1;Database=ai_investment;Database=ai_investment_tests")]
    [InlineData("Host=127.0.0.1;Database=ai_investment_tests;Db=ai_investment")]
    [InlineData("Host=127.0.0.1;Password=x;Database=ai_investment_tests;Initial Catalog=ai_investment")]
    public void An_ambiguous_database_name_is_refused_rather_than_resolved(string connectionString)
    {
        Assert.Equal(string.Empty, DesignTimeTargetPolicy.ReadDatabaseName(connectionString));

        var decision = DesignTimeTargetPolicy.Evaluate(
            connectionString,
            DesignTimeTargetSource.ExplicitOverride,
            DesignTimeTargetPolicy.AcknowledgementToken);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitDatabaseNotNamed, decision.ExitCode);
    }

    /// <summary>The same name twice is not ambiguous, only repetitive.</summary>
    [Fact]
    public void The_same_database_named_twice_is_not_ambiguous()
    {
        Assert.Equal(
            "ai_investment",
            DesignTimeTargetPolicy.ReadDatabaseName("Database=ai_investment;Db=AI_INVESTMENT"));
    }

    /// <summary>
    /// A source of <see cref="DesignTimeTargetSource.None"/> is refused whatever else is supplied.
    /// </summary>
    [Fact]
    public void A_missing_connection_string_is_refused_even_with_the_acknowledgement()
    {
        var decision = DesignTimeTargetPolicy.Evaluate(null, DesignTimeTargetSource.None, Token);

        Assert.False(decision.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitNoConnectionString, decision.ExitCode);
    }

    // ---------------------------------------------------------------------------------------
    // The report must never leak the credential it was handed.
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData(DesignTimeTargetSource.AmbientConfiguration, null)]
    [InlineData(DesignTimeTargetSource.ExplicitOverride, null)]
    [InlineData(DesignTimeTargetSource.ExplicitOverride, Token)]
    [InlineData(DesignTimeTargetSource.ExplicitEnvironment, "wrong")]
    public void No_decision_message_ever_contains_the_connection_string_or_password(
        DesignTimeTargetSource source,
        string? acknowledgement)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(ProductionConnection, source, acknowledgement);

        Assert.DoesNotContain(Secret, decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ProductionConnection, decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", decision.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The protected list is a name, not a variable, and it holds the evidence database. Stated as
    /// an assertion so that shortening the list is a deliberate act with a red test attached.
    /// </summary>
    [Fact]
    public void The_evidence_database_is_the_protected_database()
    {
        Assert.Contains("ai_investment", DesignTimeTargetPolicy.ProtectedDatabases);
    }

    /// <summary>
    /// Exhaustive over the two axes that decide a protected target. Written as a single table
    /// because the invariant is about the CONJUNCTION: exactly one cell allows.
    /// </summary>
    [Theory]
    [InlineData(DesignTimeTargetSource.AmbientConfiguration, false, false)]
    [InlineData(DesignTimeTargetSource.AmbientConfiguration, true, false)]
    [InlineData(DesignTimeTargetSource.ExplicitOverride, false, false)]
    [InlineData(DesignTimeTargetSource.ExplicitOverride, true, true)]
    [InlineData(DesignTimeTargetSource.ExplicitEnvironment, false, false)]
    [InlineData(DesignTimeTargetSource.ExplicitEnvironment, true, true)]
    [InlineData(DesignTimeTargetSource.None, false, false)]
    [InlineData(DesignTimeTargetSource.None, true, false)]
    public void Production_is_allowed_only_by_an_explicit_target_AND_an_explicit_acknowledgement(
        DesignTimeTargetSource source,
        bool acknowledged,
        bool expectedAllowed)
    {
        var decision = DesignTimeTargetPolicy.Evaluate(
            ProductionConnection,
            source,
            acknowledged ? Token : null);

        Assert.Equal(expectedAllowed, decision.Allowed);
    }
}
