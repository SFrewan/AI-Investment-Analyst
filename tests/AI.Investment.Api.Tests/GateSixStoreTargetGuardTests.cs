using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the gated store evaluation reads only an explicit, read-only target that the session itself confirms - and that
/// every refusal happens before the step it guards. Database-free: no connection is opened by any test here.
/// </summary>
public sealed class GateSixStoreTargetGuardTests
{
    private const string ReadOnly = "Host=127.0.0.1;Port=5432;Database=evaluation_target;Username=reader;Password=p;Options=-c default_transaction_read_only=on";

    // ---- A. no explicit connection string -------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_explicit_connection_string_is_refused(string? value)
    {
        var refusal = Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(Env(value)));

        Assert.Contains("No explicit Database__ConnectionString", refusal.Message, StringComparison.Ordinal);
    }

    // ---- B. explicit, without the read-only option ----------------------------------------------------------------

    [Fact]
    public void An_explicit_connection_string_without_the_read_only_option_is_refused() =>
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(
            Env("Host=127.0.0.1;Port=5432;Database=evaluation_target;Username=reader;Password=p")));

    // ---- C. wrong, contrary or unreadable options -----------------------------------------------------------------

    [Theory]
    [InlineData("-c default_transaction_read_only=off")]
    [InlineData("-c default_transaction_read_only=true")]
    [InlineData("-c default_transaction_read_only=on -c default_transaction_read_only=off")]
    [InlineData("-c statement_timeout=0")]
    [InlineData("-c default_transaction_read_only")]
    [InlineData("-c")]
    [InlineData("default_transaction_read_only=on")]
    [InlineData(@"-c default_transaction_read_only=on\ x")]
    public void A_wrong_contrary_or_unreadable_read_only_option_is_refused(string options) =>
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(
            Env($"Host=127.0.0.1;Port=5432;Database=evaluation_target;Username=reader;Password=p;Options={options}")));

    [Theory]
    [InlineData("Host=db.internal;Port=5432;Database=evaluation_target;Options=-c default_transaction_read_only=on")]
    [InlineData("Host=127.0.0.1,127.0.0.2;Port=5432;Database=evaluation_target;Options=-c default_transaction_read_only=on")]
    [InlineData("Host=127.0.0.1;Port=5432;Options=-c default_transaction_read_only=on")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=evaluation_target;NotAConnectionKeyword=1;Options=-c default_transaction_read_only=on")]
    public void A_target_whose_identity_cannot_be_stated_exactly_is_refused(string connectionString) =>
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(Env(connectionString)));

    // ---- D. explicit and read-only ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("-c default_transaction_read_only=on")]
    [InlineData("-c statement_timeout=0 -c default_transaction_read_only=ON")]
    [InlineData("-cdefault_transaction_read_only=on")]
    [InlineData("--default-transaction-read-only=on")]
    public void An_explicit_read_only_connection_string_is_accepted_with_its_stated_identity(string options)
    {
        var target = GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(
            Env($"Host=127.0.0.1;Port=6543;Database=evaluation_target;Username=reader;Password=p;Options={options}"));

        Assert.Equal(new GateSixStoreTarget("127.0.0.1", 6543, "evaluation_target"), target);
    }

    [Fact]
    public void Localhost_is_an_accepted_host()
    {
        Assert.Equal("localhost", GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(Env(ReadOnly.Replace("127.0.0.1", "localhost", StringComparison.Ordinal))).Host);
    }

    // ---- E. a user secret or any other source can never become the target -----------------------------------------

    [Fact]
    public void The_guard_reads_only_the_explicit_variable_and_never_accepts_a_user_secret_value()
    {
        var asked = new List<string>();
        const string userSecret = "Host=127.0.0.1;Port=5432;Database=some_other_store;Username=owner;Password=secret;Options=-c default_transaction_read_only=on";

        // The user secret exists in configuration but is not the explicit variable: refused, and never consulted.
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(name =>
        {
            asked.Add(name);
            return null;
        }));

        Assert.Equal([GateSixStoreTargetGuard.ConnectionStringVariable], asked);

        // After the host is built, the context would use the user secret instead of the explicit target: refused.
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(ReadOnly, userSecret));

        // No explicit target, but the context has one from somewhere else: refused.
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(null, userSecret));
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(ReadOnly, null));

        // Only the exact explicit string passes.
        GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(ReadOnly, ReadOnly);
        Assert.Throws<GateSixStoreTargetRefusedException>(() => GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(ReadOnly, ReadOnly + ";"));
    }

    // ---- actual session verification (the observed values are what the session reports) ---------------------------

    [Fact]
    public void A_session_that_is_the_explicit_target_and_read_only_is_verified()
    {
        var target = GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(Env(ReadOnly));

        Assert.Equal("127.0.0.1:5432", GateSixStoreTargetGuard.VerifySession(target, new("evaluation_target", "127.0.0.1", 5432, "on")));
        Assert.Equal("::1:5432", GateSixStoreTargetGuard.VerifySession(target with { Host = "localhost" }, new("evaluation_target", "::1", 5432, "on")));
    }

    [Theory]
    [InlineData("some_other_store", "127.0.0.1", 5432, "on")]
    [InlineData("evaluation_target", "127.0.0.1", 5433, "on")]
    [InlineData("evaluation_target", "10.0.0.5", 5432, "on")]
    [InlineData("evaluation_target", null, null, "on")]
    [InlineData("evaluation_target", "127.0.0.1", 5432, "off")]
    [InlineData("evaluation_target", "127.0.0.1", 5432, "")]
    public void A_session_that_is_not_the_explicit_read_only_target_is_refused(string database, string? address, int? port, string readOnly)
    {
        var target = GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(Env(ReadOnly));

        Assert.Throws<GateSixStoreTargetRefusedException>(() =>
            GateSixStoreTargetGuard.VerifySession(target, new GateSixObservedSession(database, address, port, readOnly)));
    }

    [Fact]
    public void A_store_result_without_a_verified_read_only_session_is_never_prepared()
    {
        var result = GateSixFaultTwoEvaluation.Evaluate(
            [new GateSixSeriesInput(new GateSixMember("0000000001", true, "AAA.US", null, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31)), [], [], true)]);

        var context = new GateSixEvaluationContext(
            new DateTime(2026, 9, 14, 7, 0, 0, DateTimeKind.Utc),
            new GateSixEvaluationSource(
                GateSixFaultTwoReport.StoreSource,
                "store",
                "evaluation_target",
                "127.0.0.1:5432",
                GateSixFaultTwoEvaluation.Sha256("identity"),
                GateSixFaultTwoEvaluation.Sha256("manifest"),
                [new("observations", 1)],
                ReadOnlySessionVerified: false),
            GateSixFaultTwoReport.SealedDeclarationSha256,
            GateSixFaultTwoEvaluation.Sha256("evaluator"),
            GateSixFaultTwoEvaluation.Sha256("adjuster"),
            GateSixFaultTwoReport.SealedRecordSha256);

        var directory = Path.Combine(Path.GetTempPath(), "gate6-guard-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, context));
        Assert.False(Directory.Exists(directory));
    }

    // ---- F. guard failures never reach provider or database code ----------------------------------------------------

    [Fact]
    public void The_guard_holds_no_connection_provider_environment_or_clock()
    {
        var source = File.ReadAllText(Universe.RepositoryPath("tests", "AI.Investment.Api.Tests", "GateSixStoreTargetGuard.cs"));

        foreach (var forbidden in new[]
        {
            "new NpgsqlConnection(", "NpgsqlDataSource", "OpenAsync", ".Open(", "DbContext", "AppDbContext", "ExecuteReader",
            "Environment.", "DateTime.UtcNow", "DateTime.Now", "File.", "Dns.", "HttpClient", "IServiceProvider",
        })
        {
            Assert.False(source.Contains(forbidden, StringComparison.Ordinal), $"the guard contains '{forbidden}'");
        }
    }

    /// <summary>
    /// In the store harness, every guard runs before the step it protects: the explicit-target check before any
    /// service is resolved, the effective-target check before any connection is opened, session verification before any
    /// store read, and the result is prepared and committed only after all of them.
    /// </summary>
    [Fact]
    public void In_the_store_harness_every_guard_precedes_the_step_it_protects()
    {
        var source = File.ReadAllText(Universe.RepositoryPath("tests", "AI.Investment.Api.Tests", "GateSixFaultTwoStoreEvaluationTests.cs"));

        int At(string marker)
        {
            var index = source.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(index >= 0, $"'{marker}' is missing from the store harness");
            return index;
        }

        var gate = At("GateSixStoreTargetGuard.IsGateOpen(");
        var explicitTarget = At("GateSixStoreTargetGuard.RequireExplicitReadOnlyTarget(");
        var services = At("_factory.Services");
        var effective = At("GateSixStoreTargetGuard.RequireEffectiveTargetIsExplicit(");
        var open = At("OpenConnectionAsync(");
        var verify = At("GateSixStoreTargetGuard.VerifySession(target, session)");
        var firstRead = At("context.Observations");
        var prepare = At("GateSixFaultTwoReport.Prepare(");
        var commit = At("GateSixFaultTwoReport.Commit(");

        Assert.True(gate < explicitTarget, "the gate must be checked first");
        Assert.True(explicitTarget < services, "the explicit target must be required before any service is resolved");
        Assert.True(services < effective && effective < open, "the effective target must be checked before the connection opens");
        Assert.True(open < verify && verify < firstRead, "the session must be verified before any store read");
        Assert.True(firstRead < prepare && prepare < commit, "the result must be prepared, then committed, after the reads");
        Assert.Contains("ReadOnlySessionVerified: true", source, StringComparison.Ordinal);
    }

    // ---- G. the gate --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData(" 1", false)]
    [InlineData("1 ", false)]
    [InlineData("1", true)]
    public void The_store_evaluation_runs_only_when_the_gate_is_exactly_one(string? value, bool open) =>
        Assert.Equal(open, GateSixStoreTargetGuard.IsGateOpen(name => name == GateSixStoreTargetGuard.GateVariable ? value : null));

    private static Func<string, string?> Env(string? connectionString) =>
        name => name == GateSixStoreTargetGuard.ConnectionStringVariable ? connectionString : null;
}
