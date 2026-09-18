using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The guarded production-backup path: every way it must refuse, driven through the real policy.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the door DOM-5B built, so these are the tests that it is a door and not a hole.</strong>
/// A backup path reaches the evidence database by design, which makes it the one piece of tooling in
/// this repository that must be refused hardest everywhere else. Each test below is a way it could
/// have been pointed somewhere it should not go, or used without anybody having decided to.
/// </para>
/// <para>
/// <c>ProductionBackupPolicy</c> is pure - it opens nothing, reads no environment variable and touches
/// no file - so every branch is reachable here without a database, a disk or a credential. The
/// existence check is injected for exactly that reason.
/// </para>
/// </remarks>
public sealed class ProductionBackupPolicyTests
{
    private const string Production = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p";

    private const string Destination = @"C:\AIInvestmentBackups";

    private static readonly DateTime Instant = new(2026, 9, 18, 14, 24, 13, DateTimeKind.Utc);

    private static readonly Func<string, bool> NothingExists = _ => false;

    private static ProductionBackupDecision Evaluate(
        string? connectionString = Production,
        string? acknowledgement = null,
        string? destination = Destination,
        Func<string, bool>? exists = null) =>
        ProductionBackupPolicy.Evaluate(
            connectionString,
            acknowledgement ?? ProductionBackupPolicy.AcknowledgementToken,
            destination,
            Instant,
            exists ?? NothingExists);

    /// <summary>The one combination that works, so every refusal below is refusing something specific.</summary>
    [Fact]
    public void The_deliberate_combination_is_allowed_and_names_the_file()
    {
        var decision = Evaluate();

        Assert.True(decision.Allowed);
        Assert.Equal(ProductionBackupPolicy.ExitAllowed, decision.ExitCode);
        Assert.Equal("ai_investment", decision.Database);
        Assert.Equal("ai_investment-backup-20260918T142413Z.dump", decision.FileName);
    }

    // ---- the acknowledgement -----------------------------------------------------------------

    /// <summary>No acknowledgement, or nearly the right one, is no backup.</summary>
    /// <remarks>
    /// Case-sensitive on purpose, matching the migration guard: an opt-in somebody half-remembered is
    /// an opt-in nobody made. Surrounding whitespace is tolerated only because a shell adds it.
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("i-understand-this-reads-and-copies-the-evidence-database")]
    [InlineData("I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE")]
    public void A_backup_without_the_exact_acknowledgement_is_refused(string? acknowledgement)
    {
        // Driven through the policy directly rather than the helper, so a null acknowledgement stays
        // null instead of being defaulted to the valid token.
        var decision = ProductionBackupPolicy.Evaluate(
            Production, acknowledgement, Destination, Instant, NothingExists);

        Assert.False(decision.Allowed);
        Assert.Equal(ProductionBackupPolicy.ExitWithoutAcknowledgement, decision.ExitCode);
        Assert.Empty(decision.FileName);
    }

    /// <summary>The migration token and the backup token are deliberately different.</summary>
    /// <remarks>
    /// The last case above is the one that matters: somebody who opted into applying schema to the
    /// evidence database must not thereby be able to copy it, and - more importantly - somebody taking
    /// a backup must not be holding the token that opens it to migrations.
    /// </remarks>
    [Fact]
    public void The_backup_token_is_not_the_migration_token()
    {
        Assert.NotEqual(
            DesignTimeTargetPolicy.AcknowledgementToken,
            ProductionBackupPolicy.AcknowledgementToken);

        Assert.NotEqual(
            DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable,
            ProductionBackupPolicy.AcknowledgementEnvironmentVariable);

        Assert.False(ProductionBackupPolicy.IsAcknowledged(DesignTimeTargetPolicy.AcknowledgementToken));
        Assert.False(DesignTimeTargetPolicy.IsAcknowledged(ProductionBackupPolicy.AcknowledgementToken));
    }

    // ---- the target --------------------------------------------------------------------------

    /// <summary>Only the evidence database is backed up here. Everything else is refused.</summary>
    /// <remarks>
    /// An allow-list rather than a deny-list, and deliberately so: a backup tool that will copy any
    /// database it is pointed at is a data-exfiltration tool with a helpful name. A disposable
    /// <c>_tests</c> clone needs no guarded path and is refused for that reason, not despite it.
    /// </remarks>
    [Theory]
    [InlineData("Host=h;Database=ai_investment_tests;Username=u;Password=p")]
    [InlineData("Host=h;Database=ai_investment_dom5b_a_tests;Username=u;Password=p")]
    [InlineData("Host=h;Database=postgres;Username=u;Password=p")]
    [InlineData("Host=h;Database=some_other_customer;Username=u;Password=p")]
    public void A_backup_of_any_other_database_is_refused(string connectionString)
    {
        var decision = Evaluate(connectionString: connectionString);

        Assert.False(decision.Allowed);
        Assert.Equal(ProductionBackupPolicy.ExitNotAProductionDatabase, decision.ExitCode);
        Assert.Empty(decision.FileName);
    }

    /// <summary>No target, or an ambiguous one, is refused rather than guessed at.</summary>
    [Theory]
    [InlineData(null, ProductionBackupPolicy.ExitNoTarget)]
    [InlineData("", ProductionBackupPolicy.ExitNoTarget)]
    [InlineData("Host=h;Username=u;Password=p", ProductionBackupPolicy.ExitDatabaseNotNamed)]
    [InlineData("Host=h;Database=ai_investment;Database=other;Username=u", ProductionBackupPolicy.ExitDatabaseNotNamed)]
    public void A_target_that_cannot_be_stated_exactly_is_refused(string? connectionString, int expected)
    {
        var decision = Evaluate(connectionString: connectionString);

        Assert.False(decision.Allowed);
        Assert.Equal(expected, decision.ExitCode);
    }

    /// <summary>The target and the migration target are separate variables.</summary>
    [Fact]
    public void The_backup_target_is_its_own_variable()
    {
        Assert.NotEqual(
            DesignTimeDbContextFactory.ConnectionStringEnvironmentVariable,
            ProductionBackupPolicy.TargetEnvironmentVariable);

        Assert.Equal("AIINV_PRODUCTION_BACKUP_DB", ProductionBackupPolicy.TargetEnvironmentVariable);
    }

    // ---- the destination ---------------------------------------------------------------------

    /// <summary>A backup a build can delete is not a backup.</summary>
    /// <remarks>
    /// Each refused segment is either removed by an ordinary clean or excluded from version control.
    /// The stage prompt names four of them explicitly; <c>tmp</c> and <c>.git</c> are the same hazard
    /// under different names.
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("backups")]
    [InlineData(@"..\backups")]
    [InlineData(@"C:\repo\bin\backups")]
    [InlineData(@"C:\repo\obj\backups")]
    [InlineData(@"C:\repo\artifacts\verify")]
    [InlineData(@"C:\repo\temp")]
    [InlineData(@"C:\repo\tmp\x")]
    [InlineData(@"C:\repo\.git\backups")]
    public void A_transient_or_relative_destination_is_refused(string? destination)
    {
        var decision = Evaluate(destination: destination);

        Assert.False(decision.Allowed);
        Assert.Equal(ProductionBackupPolicy.ExitDestinationUnsuitable, decision.ExitCode);
    }

    /// <summary>A forbidden segment is matched whole, so a legitimate name is not refused for its prefix.</summary>
    [Theory]
    [InlineData(@"C:\obsidian\backups")]
    [InlineData(@"C:\binaries\backups")]
    [InlineData(@"C:\temperature")]
    [InlineData(@"C:\AIInvestmentBackups")]
    public void A_durable_destination_is_accepted(string destination)
    {
        Assert.True(ProductionBackupPolicy.IsDurableDestination(destination));
        Assert.True(Evaluate(destination: destination).Allowed);
    }

    // ---- the file ----------------------------------------------------------------------------

    /// <summary>A backup is never written over. The file already there may be the only copy.</summary>
    [Fact]
    public void An_existing_backup_is_never_overwritten()
    {
        var decision = Evaluate(exists: _ => true);

        Assert.False(decision.Allowed);
        Assert.Equal(ProductionBackupPolicy.ExitWouldOverwrite, decision.ExitCode);

        // It still names the file, so the operator can see what it refused to replace.
        Assert.Equal("ai_investment-backup-20260918T142413Z.dump", decision.FileName);
    }

    /// <summary>The overwrite check looks at the full path, not at a bare name.</summary>
    [Fact]
    public void The_overwrite_check_is_against_the_destination_path()
    {
        string? asked = null;

        Evaluate(exists: path =>
        {
            asked = path;
            return false;
        });

        Assert.Equal(Path.Combine(Destination, "ai_investment-backup-20260918T142413Z.dump"), asked);
    }

    /// <summary>
    /// The name is a deterministic function of the database and the instant, and it sorts by time.
    /// </summary>
    /// <remarks>
    /// Derived rather than supplied, so two backups cannot collide and nobody can name one over
    /// another by accident. UTC with a trailing Z, because a local timestamp is ambiguous twice a year
    /// and the one thing a backup's name must never be is ambiguous about when it was taken.
    /// </remarks>
    [Fact]
    public void The_file_name_is_deterministic_and_chronologically_sortable()
    {
        var first = ProductionBackupPolicy.FileNameFor("ai_investment", Instant);
        var again = ProductionBackupPolicy.FileNameFor("ai_investment", Instant);
        var later = ProductionBackupPolicy.FileNameFor("ai_investment", Instant.AddSeconds(1));

        Assert.Equal(first, again);
        Assert.NotEqual(first, later);
        Assert.True(string.CompareOrdinal(first, later) < 0);

        Assert.StartsWith("ai_investment-backup-", first, StringComparison.Ordinal);
        Assert.EndsWith(ProductionBackupPolicy.FileNameExtension, first, StringComparison.Ordinal);
        Assert.Contains("Z", first, StringComparison.Ordinal);
    }

    /// <summary>A local or unspecified instant is refused rather than silently converted.</summary>
    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void A_name_is_never_derived_from_a_non_utc_instant(DateTimeKind kind)
    {
        Assert.Throws<ArgumentException>(() =>
            ProductionBackupPolicy.FileNameFor("ai_investment", DateTime.SpecifyKind(Instant, kind)));
    }

    // ---- what it must never say --------------------------------------------------------------

    /// <summary>No refusal, and no allowance, echoes the connection string back.</summary>
    /// <remarks>
    /// The message is operator-facing and often ends up in a log or a ticket. It may name the database
    /// it parsed out, because that is the decision; it may not carry the credential that reached it.
    /// </remarks>
    [Fact]
    public void No_decision_message_contains_a_credential()
    {
        var messages = new[]
        {
            Evaluate().Message,
            Evaluate(acknowledgement: "nope").Message,
            Evaluate(connectionString: "Host=h;Database=postgres;Username=u;Password=p").Message,
            Evaluate(destination: @"C:\repo\bin").Message,
            Evaluate(exists: _ => true).Message,
            Evaluate(connectionString: null).Message,
            Evaluate(connectionString: "Host=h;Username=u;Password=p").Message,
        };

        Assert.All(messages, message =>
        {
            Assert.DoesNotContain("Password", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Username", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Host=", message, StringComparison.Ordinal);
            Assert.DoesNotContain("127.0.0.1", message, StringComparison.Ordinal);
        });
    }

    /// <summary>The databases this path will copy are exactly the ones the migration guard protects.</summary>
    /// <remarks>
    /// Shared rather than duplicated, so a database that becomes protected later becomes backup-able
    /// at the same moment, and neither list can drift away from the other.
    /// </remarks>
    [Fact]
    public void The_backed_up_set_is_the_protected_set()
    {
        Assert.Equal(DesignTimeTargetPolicy.ProtectedDatabases, ProductionBackupPolicy.BackedUpDatabases);
        Assert.Contains("ai_investment", ProductionBackupPolicy.BackedUpDatabases);
    }
}
