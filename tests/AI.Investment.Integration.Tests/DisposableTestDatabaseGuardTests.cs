using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests;

/// <summary>Case 58 (+ work package E): the safe test database guard refuses every protected or foreign database.</summary>
public sealed class DisposableTestDatabaseGuardTests
{
    private const string Nonce = "0123456789abcdef0123456789abcdef";
    private const string Good = "Host=127.0.0.1;Port=5432;Database=ai_investment_t0123456789ab_tests;Username=aiinv_test;Password=fabricated-test-only-not-a-credential";

    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=aiinv_test", "ProductionDatabase")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment_tests;Username=aiinv_test", "SharedLegacyTestDatabase")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=aiinv_test", "PaperDatabase")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment_paper_t0123456789ab_tests;Username=aiinv_test", "PaperDatabase")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=aiinv_test", "PaperDisposableDatabase")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_t0123456789ab_tests;Username=aiinv_test", "PaperClusterPort")]
    [InlineData("Host=10.0.0.5;Port=5432;Database=ai_investment_t0123456789ab_tests;Username=aiinv_test", "NonLoopbackHost")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment_gate6_shadow_tests;Username=aiinv_test", "NameNotDisposablePattern")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=anything_tests;Username=aiinv_test", "NameNotDisposablePattern")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment_tffffffffffff_tests;Username=aiinv_test", "NameNotBoundToRunNonce")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=AI_INVESTMENT_T0123456789AB_TESTS;Username=aiinv_test", "NameNotDisposablePattern")]
    public void Static_refusals(string cs, string reason)
    {
        var e = Assert.Throws<InvalidOperationException>(() => DisposableTestDatabaseGuard.CheckStatic(cs, Nonce));
        Assert.Contains(reason, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef")]
    public void Missing_or_malformed_nonce_refuses(string? nonce)
    {
        var e = Assert.Throws<InvalidOperationException>(() => DisposableTestDatabaseGuard.CheckStatic(Good, nonce));
        Assert.Contains("RunNonceMissingOrMalformed", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_disposable_shape_bound_to_the_nonce_passes_the_static_checks() => DisposableTestDatabaseGuard.CheckStatic(Good, Nonce);

    [Fact]
    public async Task Paper_cluster_identity_is_refused_before_connecting()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DisposableTestDatabaseGuard.VerifyLiveAsync(Good, Nonce, "aiinv_test", DisposableTestDatabaseGuard.PaperClusterSystemIdentifier));
        Assert.Contains("ExpectedClusterIsPaper", e.Message, StringComparison.Ordinal);
    }

    /// <summary>Live negatives against the run's own database: wrong nonce, role, cluster each refuse; the right ones pass.</summary>
    [SkippableFact]
    public async Task Live_identity_refusals_on_the_run_database()
    {
        var cs = Environment.GetEnvironmentVariable("AIINV_TEST_POSTGRES");
        var nonce = Environment.GetEnvironmentVariable(DisposableTestDatabaseGuard.NonceVariable);
        var cluster = Environment.GetEnvironmentVariable(DisposableTestDatabaseGuard.ClusterVariable);
        Skip.If(string.IsNullOrEmpty(cs) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(cluster), "Runs only inside scripts/run-isolated-suite.ps1.");

        await DisposableTestDatabaseGuard.VerifyLiveAsync(cs!, nonce!, "aiinv_test", cluster!);

        var otherNonce = new string(nonce!.Reverse().ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => DisposableTestDatabaseGuard.VerifyLiveAsync(cs!, otherNonce, "aiinv_test", cluster!));
        var wrongRole = await Assert.ThrowsAsync<InvalidOperationException>(() => DisposableTestDatabaseGuard.VerifyLiveAsync(cs!, nonce!, "postgres", cluster!));
        Assert.Contains("UnexpectedRole", wrongRole.Message, StringComparison.Ordinal);
        var wrongCluster = await Assert.ThrowsAsync<InvalidOperationException>(() => DisposableTestDatabaseGuard.VerifyLiveAsync(cs!, nonce!, "aiinv_test", "1"));
        Assert.Contains("UnexpectedCluster", wrongCluster.Message, StringComparison.Ordinal);

        // The legacy shared database, reached with the same role, is refused by name before any connection.
        var legacy = new NpgsqlConnectionStringBuilder(cs) { Database = "ai_investment_tests" }.ConnectionString;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DisposableTestDatabaseGuard.VerifyLiveAsync(legacy, nonce!, "aiinv_test", cluster!));
    }
}
