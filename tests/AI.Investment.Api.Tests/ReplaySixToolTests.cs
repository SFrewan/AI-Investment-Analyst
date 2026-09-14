using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AI.Investment.Application;
using AI.Investment.Application.Ingestion;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Tools.ReplaySix;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// F8.14 / F8.16: the six-member replay tool's contract (tools/replay-six/ReplaySixContract.cs, compiled here by link).
/// </summary>
/// <remarks>
/// Database-free and provider-free. The only files read are the committed durable archive inputs and the API appsettings.
/// The database-facing port (tools/replay-six/Program.cs) is exercised only through a fake: no connection is ever opened.
/// </remarks>
public sealed class ReplaySixToolTests
{
    private static readonly DateTime Now = new(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);

    private static readonly string[] ExpectedOrder = ["NGM.US", "SDC.US", "LGIQ.US", "ONEM.US", "QUMU.US", "SHPW.US"];

    private static readonly int[] PinnedCounts = [653, 569, 900, 378, 363, 969];

    private const string RehearsalDatabase = "aiinv_f8replay_20260920t120000000z_a1b2c3_rehearsal";

    private const string ToolCommit = "0123456789abcdef0123456789abcdef01234567";

    private static readonly ReplayTarget RehearsalTarget = new("127.0.0.1", 5432, RehearsalDatabase, "replay_user", "Host=127.0.0.1;Port=5432;Database=" + RehearsalDatabase + ";Username=replay_user;Password=p");

    private static readonly ReplayTarget RealTarget = new("127.0.0.1", 5432, "ai_investment", "replay_user", "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=replay_user;Password=p");

    private static string ArchiveRoot => Universe.RepositoryPath("src", "AI.Investment.Api", "archive");

    private static ReplayMember Member(string symbol) => ReplaySixMembers.All.Single(m => m.Symbol == symbol);

    private static (byte[] Payload, byte[] Sidecar) DurableBytes(ReplayMember member)
    {
        var (payload, sidecar) = ReplayArchive.PathsFor(ArchiveRoot, member.ContentHash);

        return (File.ReadAllBytes(payload), File.ReadAllBytes(sidecar));
    }

    // ==== A. six-member input selection ===============================================================================

    [Fact]
    public void A_exactly_the_six_category_e_members_are_pinned_and_none_of_the_recovered_five()
    {
        Assert.Equal(6, ReplaySixMembers.All.Count);
        Assert.Equal(ExpectedOrder.Order(StringComparer.Ordinal), ReplaySixMembers.All.Select(m => m.Symbol).Order(StringComparer.Ordinal));

        foreach (var recovered in new[] { "CCF.US", "EVBG.US", "GPP.US", "VLDR.US", "WIRE.US" })
        {
            Assert.DoesNotContain(ReplaySixMembers.All, m => m.Symbol == recovered);
        }

        Assert.Equal(6, ReplaySixMembers.All.Select(m => m.ContentHash).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(6, ReplaySixMembers.All.Select(m => m.RunId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(ReplaySixMembers.All, m => Assert.Equal("normalization.record:" + m.RunId, m.IdempotencyKey));
        Assert.All(ReplaySixMembers.All, m => Assert.Equal("batch-" + m.Symbol[..^3] + "-MarketPrices", m.CorrelationId));
        Assert.Equal("43b835579ba97deba547139fdb2c639978c6ba95", ReplaySixMembers.DurableInputCommit);
    }

    [Fact]
    public void A_the_input_set_digest_is_deterministic_and_bound_into_the_authorisation_inputs_clause()
    {
        var digest = ReplaySixMembers.InputSetDigest();

        Assert.True(ReplayDigests.IsSha256Hex(digest));
        Assert.Equal(digest, ReplaySixMembers.InputSetDigest());
        Assert.Equal(digest, ReplayAuthorizationGuard.ExpectedFixedClauses(ReplayPhase.Rehearsal, RehearsalTarget)["Inputs"]!["InputSetDigest"]!.GetValue<string>());
    }

    // ==== B. archive resolution =======================================================================================

    [Fact]
    public void B_payloads_resolve_through_the_content_addressed_durable_layout()
    {
        var member = Member("SHPW.US");
        var (payload, sidecar) = ReplayArchive.PathsFor(ArchiveRoot, member.ContentHash);

        Assert.Equal(Path.Combine(ArchiveRoot, "a4", "52", member.ContentHash + ".bin"), payload);
        Assert.Equal(Path.Combine(ArchiveRoot, "a4", "52", member.ContentHash + ".json"), sidecar);
        Assert.All(ReplaySixMembers.All, m => Assert.True(File.Exists(ReplayArchive.PathsFor(ArchiveRoot, m.ContentHash).Payload)));
        Assert.Throws<ArgumentException>(() => ReplayArchive.PathsFor(ArchiveRoot, "not-a-hash"));
        Assert.Throws<ArgumentException>(() => ReplayArchive.PathsFor(ArchiveRoot, member.ContentHash.ToUpperInvariant()));
    }

    [Fact]
    public void B_only_the_durable_root_is_accepted_and_build_output_never_is()
    {
        var repository = Universe.RepositoryPath();

        Assert.Empty(ReplayArchive.CheckRoot(repository, ArchiveRoot));
        Assert.NotEmpty(ReplayArchive.CheckRoot(repository, Universe.RepositoryPath("tests", "AI.Investment.Api.Tests", "bin", "Release", "net8.0", "archive")));
        Assert.NotEmpty(ReplayArchive.CheckRoot(repository, Universe.RepositoryPath("archive")));
    }

    // ==== C / D. hash, length, CR, sidecar ============================================================================

    [Fact]
    public void C_every_durable_payload_and_sidecar_verifies_against_the_pinned_record()
    {
        foreach (var member in ReplaySixMembers.Ordered())
        {
            var (payload, sidecar) = DurableBytes(member);

            Assert.Empty(ReplayInputVerification.Verify(member, payload, sidecar));
        }
    }

    [Fact]
    public void C_a_changed_byte_a_truncation_a_CR_or_a_missing_payload_is_refused()
    {
        var member = Member("NGM.US");
        var (payload, sidecar) = DurableBytes(member);

        var flipped = (byte[])payload.Clone();
        flipped[100] ^= 0x01;
        Assert.Contains(ReplayInputVerification.Verify(member, flipped, sidecar), f => f.Contains("is not the content address", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, payload[..^1], sidecar), f => f.Contains("payload length", StringComparison.Ordinal));

        var withCr = (byte[])payload.Clone();
        withCr[10] = (byte)'\r';
        Assert.Contains(ReplayInputVerification.Verify(member, withCr, sidecar), f => f.Contains("CR byte", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, null, sidecar), f => f.Contains("payload file missing", StringComparison.Ordinal));
    }

    [Fact]
    public void D_sidecar_retrieval_instant_byte_length_source_and_presence_are_verified()
    {
        var member = Member("LGIQ.US");
        var (payload, sidecar) = DurableBytes(member);
        var text = Encoding.UTF8.GetString(sidecar);

        byte[] Replace(string from, string to) => Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));

        Assert.Contains(ReplayInputVerification.Verify(member, payload, Replace(member.RetrievedAtUtc, "2026-09-05T01:28:07.0935729Z")), f => f.Contains("RetrievedAtUtc", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, payload, Replace("\"ByteLength\":104779", "\"ByteLength\":104780")), f => f.Contains("ByteLength", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, payload, Replace("eodhd-eod", "eodhd-xxx")), f => f.Contains("SourceId", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, payload, null), f => f.Contains("sidecar file missing", StringComparison.Ordinal));
        Assert.Contains(ReplayInputVerification.Verify(member, payload, Encoding.UTF8.GetBytes("{not json")), f => f.Contains("not valid JSON", StringComparison.Ordinal));

        var (_, otherSidecar) = DurableBytes(Member("NGM.US"));
        Assert.NotEmpty(ReplayInputVerification.Verify(member, payload, otherSidecar));
    }

    // ==== E / F. explicit target, hardening, no fallback ==============================================================

    private static Func<string, string?> Environment(Dictionary<string, string> values, List<string>? reads = null) =>
        name =>
        {
            reads?.Add(name);

            return values.TryGetValue(name, out var v) ? v : null;
        };

    private static ReplayTarget? Target(string connection, ReplayPhase phase) =>
        ReplayTargetGuard.Require(Environment(new() { ["AIINV_REPLAY_TARGET"] = connection }), phase).Target;

    [Fact]
    public void E_the_target_must_be_explicit_and_name_an_IP_literal_host_a_port_a_user_and_the_phase_database()
    {
        var (absent, absentFailures) = ReplayTargetGuard.Require(Environment([]), ReplayPhase.Rehearsal);
        Assert.Null(absent);
        Assert.Contains(absentFailures, f => f.Contains("no explicit AIINV_REPLAY_TARGET", StringComparison.Ordinal));

        var rehearsal = Target("Host=127.0.0.1;Port=5432;Database=" + RehearsalDatabase + ";Username=replay_user;Password=p", ReplayPhase.Rehearsal);
        Assert.NotNull(rehearsal);
        Assert.Equal("replay_user", rehearsal!.User);

        Assert.NotNull(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=replay_user;Password=p;Timeout=5;Command Timeout=60;SSL Mode=Disable", ReplayPhase.Real));

        Assert.Null(Target("Host=localhost;Port=5432;Database=ai_investment;Username=u;Password=p", ReplayPhase.Real));
        Assert.Null(Target("Host=db.example;Port=5432;Database=ai_investment;Username=u;Password=p", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1,127.0.0.2;Port=5432;Database=ai_investment;Username=u;Password=p", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1;Database=ai_investment;Username=u;Password=p", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Password=p", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Username=u;Password=p", ReplayPhase.Real));
    }

    [Theory]
    [InlineData("Search Path=evil")]
    [InlineData("SearchPath=evil")]
    [InlineData("Options=-c search_path=evil")]
    [InlineData("Options=-c default_transaction_read_only=on")]
    [InlineData("Passfile=C:\\x\\pgpass")]
    [InlineData("Target Session Attributes=any")]
    [InlineData("Server Compatibility Mode=NoTypeLoading")]
    [InlineData("Root Certificate=C:\\x\\ca.pem")]
    [InlineData("Trust Server Certificate=true")]
    [InlineData("SSL Mode=Require")]
    [InlineData("Pooling=false")]
    [InlineData("Include Error Detail=true")]
    [InlineData("Application Name=x")]
    [InlineData("Database=ai_investment_tests")]
    [InlineData("Host=10.0.0.9")]
    [InlineData("Kerberos Service Name=x")]
    public void E_a_connection_string_key_outside_the_contract_or_a_duplicated_key_is_refused(string extra)
    {
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p;" + extra, ReplayPhase.Real));
    }

    [Fact]
    public void E_quoted_values_and_malformed_segments_are_refused()
    {
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password='p;Search Path=evil'", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=\"p\"", ReplayPhase.Real));
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p;garbage", ReplayPhase.Real));
    }

    [Fact]
    public void E_the_tool_builds_its_own_read_only_and_writable_connections_with_pooling_off()
    {
        var read = new Npgsql.NpgsqlConnectionStringBuilder(RealTarget.ConnectionFor(readOnly: true));
        var write = new Npgsql.NpgsqlConnectionStringBuilder(RealTarget.ConnectionFor(readOnly: false));

        Assert.False(read.Pooling);
        Assert.False(write.Pooling);
        Assert.Equal("-c default_transaction_read_only=on", read.Options);
        Assert.True(string.IsNullOrEmpty(write.Options));
        Assert.Equal("ai_investment", write.Database);
    }

    private static ReplaySessionFacts GoodSession(string readOnly) => new("ai_investment", "127.0.0.1", 5432, readOnly, "replay_user", "\"$user\", public", 0);

    [Fact]
    public void E_the_session_must_report_the_target_database_server_user_default_search_path_no_user_schema_and_the_mode()
    {
        Assert.Empty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off"), expectReadOnly: false));
        Assert.Empty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("on"), expectReadOnly: true));

        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("on"), expectReadOnly: false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off"), expectReadOnly: true));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { Database = "ai_investment_tests" }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { Address = "127.0.0.2" }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { Port = 5433 }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { Address = null, Port = null }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { CurrentUser = "postgres" }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { SearchPath = "evil, public" }, false));
        Assert.NotEmpty(ReplayTargetGuard.VerifySession(RealTarget, GoodSession("off") with { UserNamedSchemas = 1 }, false));
    }

    [Fact]
    public void E_a_census_reads_only_the_real_or_a_generated_rehearsal_database()
    {
        Assert.NotNull(ReplayTargetGuard.RequireCensusTarget(Environment(new() { ["AIINV_REPLAY_TARGET"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p" })).Target);
        Assert.NotNull(ReplayTargetGuard.RequireCensusTarget(Environment(new() { ["AIINV_REPLAY_TARGET"] = "Host=127.0.0.1;Port=5432;Database=" + RehearsalDatabase + ";Username=u;Password=p" })).Target);
        Assert.Null(ReplayTargetGuard.RequireCensusTarget(Environment(new() { ["AIINV_REPLAY_TARGET"] = "Host=127.0.0.1;Port=5432;Database=ai_investment_tests;Username=u;Password=p" })).Target);
        Assert.Null(ReplayTargetGuard.RequireCensusTarget(Environment(new() { ["AIINV_TEST_POSTGRES"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p" })).Target);
    }

    [Fact]
    public void F_test_credentials_design_time_strings_and_ambient_connections_never_become_the_target()
    {
        var reads = new List<string>();
        var ambient = new Dictionary<string, string>
        {
            ["AIINV_TEST_POSTGRES"] = "Host=127.0.0.1;Port=5432;Database=ai_investment_tests;Username=u;Password=p",
            ["AIINV_DESIGNTIME_DB"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p",
            ["Database__ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p",
        };

        var (target, failures) = ReplayTargetGuard.Require(Environment(ambient, reads), ReplayPhase.Real);

        Assert.Null(target);
        Assert.NotEmpty(failures);
        Assert.Equal(["AIINV_REPLAY_TARGET"], reads);

        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Password=p", ReplayPhase.Rehearsal));
        Assert.Null(Target("Host=127.0.0.1;Port=5432;Database=" + RehearsalDatabase + ";Username=u;Password=p", ReplayPhase.Real));

        var guard = ReplayEnvironmentGuard.Check(Facts(ambient.ToDictionary(p => p.Key, p => p.Value)));
        Assert.Contains(guard, f => f.Contains("AIINV_TEST_POSTGRES", StringComparison.Ordinal));
        Assert.Contains(guard, f => f.Contains("AIINV_DESIGNTIME_DB", StringComparison.Ordinal));
        Assert.Contains(guard, f => f.Contains("Database__ConnectionString", StringComparison.Ordinal));
    }

    // ==== G / H. ordering ===============================================================================================

    [Fact]
    public async Task G_the_order_is_NGM_SDC_LGIQ_ONEM_QUMU_SHPW_and_the_runner_follows_it_to_exactly_3832()
    {
        Assert.Equal(ExpectedOrder, ReplaySixMembers.Ordered().Select(m => m.Symbol));

        var port = new FakePort();
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.True(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.Equal(ExpectedOrder, port.Invoked);
        Assert.Equal(3832, result.TotalInsertedObservations);
        Assert.Equal(3832, ReplaySixMembers.TotalExpectedObservations);
        Assert.Equal(ReplayEvidenceRecord.NoAction, result.RequiredAction(new string('d', 64)));
    }

    [Fact]
    public void H_SHPW_is_last_and_is_the_only_member_with_a_split_and_an_interior_rejection_block()
    {
        var ordered = ReplaySixMembers.Ordered();

        Assert.Equal("SHPW.US", ordered[^1].Symbol);
        Assert.Equal(1, ordered[^1].ExpectedSplitObservations);
        Assert.All(ordered.Take(5), m => Assert.Equal(0, m.ExpectedSplitObservations));
        Assert.Equal(20, ordered[^1].ExpectedRejectedRows);
        Assert.All(ordered.Take(5), m => Assert.True(m.ExpectedRejectedRows < ordered[^1].ExpectedRejectedRows));
    }

    // ==== I / J / K / L. preconditions =================================================================================

    private static ReplayStoreFacts ReadyFacts(ReplayMember m) => new(
        [new ReplayRunFact(m.RunId, "Security", m.Symbol, "eodhd-eod", "MarketPrices", "Succeeded", [m.ContentHash], m.CorrelationId)],
        0,
        m.ExpectedSplitObservations,
        false,
        m.HistoricalQuarantineRuleId,
        DateTime.Parse(m.HistoricalQuarantineAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        0);

    private static List<string> Lines(ReplayMember m) => Enumerable.Range(0, m.ExpectedObservations).Select(i => m.Symbol + "|" + i.ToString(CultureInfo.InvariantCulture)).ToList();

    private static ReplayNormalizerProbe ReadyProbe(ReplayMember m) => new(false, m.ExpectedObservations, m.ExpectedRejectedRows, Lines(m));

    [Fact]
    public void Preconditions_pass_for_every_member_with_exactly_the_pinned_facts()
    {
        Assert.All(ReplaySixMembers.All, m => Assert.Equal(ReplayPreconditionVerdict.Ready, ReplayPreconditions.Evaluate(m, ReadyFacts(m), ReadyProbe(m)).Verdict));
    }

    [Fact]
    public async Task I_a_member_that_already_holds_closes_is_refused_without_reconciliation_invocation_or_consumption()
    {
        var m = Member("SDC.US");
        var (verdict, failures) = ReplayPreconditions.Evaluate(m, ReadyFacts(m) with { ExistingCloses = 569 }, ReadyProbe(m));

        Assert.Equal(ReplayPreconditionVerdict.Refused, verdict);
        Assert.Contains(failures, f => f.Contains("already holds 569", StringComparison.Ordinal));

        var port = new FakePort { FactsOverride = s => s == "NGM.US" ? ReadyFacts(Member("NGM.US")) with { ExistingCloses = 1 } : null };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.CompletedAllSix);
        Assert.Empty(port.Invoked);
        Assert.Equal(0, port.Markers);
        Assert.False(result.StartMarkerWritten);
    }

    [Fact]
    public void J_the_split_count_must_be_one_for_SHPW_and_zero_for_the_other_five()
    {
        var shpw = Member("SHPW.US");
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(shpw, ReadyFacts(shpw) with { ExistingSplits = 0 }, ReadyProbe(shpw)).Verdict);

        var ngm = Member("NGM.US");
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(ngm, ReadyFacts(ngm) with { ExistingSplits = 1 }, ReadyProbe(ngm)).Verdict);
    }

    [Fact]
    public void K_a_claimed_idempotency_key_refuses_the_member_and_other_run_mismatches_refuse_too()
    {
        var m = Member("LGIQ.US");

        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, ReadyFacts(m) with { KeyClaimed = true, ExistingCloses = 900 }, ReadyProbe(m)).Verdict);

        var wrongRun = ReadyFacts(m) with { RunsHoldingPayload = [ReadyFacts(m).RunsHoldingPayload[0] with { RunId = Guid.NewGuid().ToString() }] };
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, wrongRun, ReadyProbe(m)).Verdict);

        var twoRuns = ReadyFacts(m) with { RunsHoldingPayload = [ReadyFacts(m).RunsHoldingPayload[0], ReadyFacts(m).RunsHoldingPayload[0]] };
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, twoRuns, ReadyProbe(m)).Verdict);

        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, ReadyFacts(m) with { QuarantineRuleId = null }, ReadyProbe(m)).Verdict);
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, ReadyFacts(m) with { OtherClientSessions = 1 }, ReadyProbe(m)).Verdict);
        Assert.Equal(ReplayPreconditionVerdict.Refused, ReplayPreconditions.Evaluate(m, ReadyFacts(m), ReadyProbe(m) with { Admitted = 899 }).Verdict);
    }

    [Fact]
    public async Task L_a_claimed_key_with_zero_observations_is_recovery_required_and_nothing_is_retried()
    {
        var m = Member("ONEM.US");
        Assert.Equal(ReplayPreconditionVerdict.RecoveryRequired, ReplayPreconditions.Evaluate(m, ReadyFacts(m) with { KeyClaimed = true, ExistingCloses = 0 }, ReadyProbe(m)).Verdict);

        var port = new FakePort { FactsOverride = s => s == "NGM.US" ? ReadyFacts(Member("NGM.US")) with { KeyClaimed = true } : null };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.True(result.RecoveryRequired);
        Assert.Empty(port.Invoked);

        var after = ReplayOutcomeClassifier.Classify(m, Executed(m) with { ClosesAfter = 0, Deltas = new ReplayDeltas(0, 1, 1, 2, 0, 0) });
        Assert.Equal((ReplayOutcome.Failed, true), (after.Outcome, after.RecoveryRequired));
    }

    // ==== M / N / O / P. classification ================================================================================

    private static ReplayInvocationFacts Executed(ReplayMember m) => new(
        ArchivedReplayStatus.Replayed, null,
        ReplayDeltas.ExpectedFor(m),
        [new("a1", AuditEventType.PolicyEvaluated, "Execute"), new("a2", AuditEventType.ActionExecuted, "Execute")],
        [new("e1", ActionExecutionStatus.Succeeded)],
        true, "2026-09-20T12:00:00.0000000Z", m.ExpectedObservations);

    [Fact]
    public void M_a_policy_denial_is_Denied_and_never_AlreadyRecorded_or_Duplicate()
    {
        var m = Member("NGM.US");

        foreach (var denial in new[] { AuditEventType.ActionDenied, AuditEventType.ApprovalRequired })
        {
            var facts = new ReplayInvocationFacts(ArchivedReplayStatus.AlreadyRecorded, null, new ReplayDeltas(0, 0, 0, 1, 0, 0), [new("a1", denial, "Deny")], [], false, null, 0);
            var (outcome, recovery, _) = ReplayOutcomeClassifier.Classify(m, facts);

            Assert.Equal(ReplayOutcome.Denied, outcome);
            Assert.False(recovery);
        }

        Assert.DoesNotContain("AlreadyRecorded", Enum.GetNames<ReplayOutcome>());
    }

    [Fact]
    public void N_an_exception_or_a_failed_execution_is_Failed_with_recovery_required_and_never_Duplicate()
    {
        var m = Member("QUMU.US");

        var threw = new ReplayInvocationFacts(null, "Npgsql.NpgsqlException", new ReplayDeltas(0, 1, 1, 2, 0, 0),
            [new("a1", AuditEventType.PolicyEvaluated, "Execute"), new("a2", AuditEventType.ActionFailed, "Execute")], [new("e1", ActionExecutionStatus.Failed)], true, "x", 0);
        Assert.Equal((ReplayOutcome.Failed, true), (ReplayOutcomeClassifier.Classify(m, threw).Outcome, ReplayOutcomeClassifier.Classify(m, threw).RecoveryRequired));

        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, threw with { ExceptionType = null, KeyClaimedAfter = false }).Outcome);
        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, threw with { ServiceStatus = ArchivedReplayStatus.AlreadyRecorded, ExceptionType = null }).Outcome);
    }

    [Fact]
    public async Task O_a_true_duplicate_is_Duplicate_and_stops_the_run_without_recovery()
    {
        var m = Member("NGM.US");
        var duplicate = new ReplayInvocationFacts(ArchivedReplayStatus.AlreadyRecorded, null, new ReplayDeltas(0, 0, 0, 2, 0, 0),
            [new("a1", AuditEventType.PolicyEvaluated, "Execute"), new("a2", AuditEventType.DuplicateSuppressed, "Execute")], [], true, "x", 653);

        Assert.Equal((ReplayOutcome.Duplicate, false), (ReplayOutcomeClassifier.Classify(m, duplicate).Outcome, ReplayOutcomeClassifier.Classify(m, duplicate).RecoveryRequired));

        var port = new FakePort { InvocationOverride = s => s == "NGM.US" ? duplicate : null };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.CompletedAllSix);
        Assert.Equal(["NGM.US"], port.Invoked);
        Assert.Equal("Duplicate", Assert.Single(result.WrittenRecords).Outcome);
    }

    [Fact]
    public void P_only_the_exact_authorised_signature_is_Executed_in_any_audit_order_and_a_refusal_before_the_seam_is_Refused()
    {
        var m = Member("LGIQ.US");

        Assert.Equal(ReplayOutcome.Executed, ReplayOutcomeClassifier.Classify(m, Executed(m)).Outcome);

        // F-10: the same audit records in the opposite order are the same signature.
        Assert.Equal(ReplayOutcome.Executed, ReplayOutcomeClassifier.Classify(m, Executed(m) with { Audits = [.. Executed(m).Audits.Reverse()] }).Outcome);

        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, Executed(m) with { Deltas = new ReplayDeltas(899, 1, 1, 2, 0, 0), ClosesAfter = 899 }).Outcome);
        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, Executed(m) with { Deltas = new ReplayDeltas(900, 1, 1, 2, 1, 0) }).Outcome);
        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, Executed(m) with { Audits = [new("a1", AuditEventType.PolicyEvaluated, "Execute")] }).Outcome);
        Assert.Equal(ReplayOutcome.Failed, ReplayOutcomeClassifier.Classify(m, Executed(m) with { Audits = [new("a1", AuditEventType.PolicyEvaluated, "RequireApproval"), new("a2", AuditEventType.ActionExecuted, "RequireApproval")] }).Outcome);

        var refused = new ReplayInvocationFacts(ArchivedReplayStatus.MoreThanOneRunHoldsThisPayload, null, new ReplayDeltas(0, 0, 0, 0, 0, 0), [], [], false, null, 0);
        Assert.Equal(ReplayOutcome.Refused, ReplayOutcomeClassifier.Classify(m, refused).Outcome);
    }

    // ==== F-01. every exception after the first possible write is Failed and recovery required =======================

    [Theory]
    [InlineData("invoke")]
    [InlineData("after-census")]
    [InlineData("read-inserted")]
    [InlineData("evidence")]
    [InlineData("inputs-after")]
    public async Task F01_an_exception_after_the_first_possible_write_is_Failed_recovery_required_and_nothing_continues(string where)
    {
        var port = new FakePort { ThrowAt = ("LGIQ.US", where) };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.True(result.RecoveryRequired);
        Assert.False(result.CompletedAllSix);
        Assert.Equal("LGIQ.US", result.StoppedAt);
        Assert.Equal(["NGM.US", "SDC.US", "LGIQ.US"], port.Invoked);
        Assert.Equal(1, port.Invoked.Count(s => s == "LGIQ.US"));
        Assert.Equal(1, port.Markers);
        Assert.DoesNotContain(result.WrittenRecords, r => r.Member == "LGIQ.US" && r.Outcome == "Executed");
        Assert.StartsWith("STOP. Restore the target database from the verified backup", result.RequiredAction(new string('d', 64)), StringComparison.Ordinal);

        if (where == "evidence")
        {
            Assert.NotNull(result.UnwrittenRecord);
            Assert.Equal("Failed", result.UnwrittenRecord!.Outcome);
            Assert.True(result.UnwrittenRecord.RecoveryRequired);
            Assert.DoesNotContain(result.WrittenRecords, r => r.Member == "LGIQ.US");
            Assert.Contains(result.Failures, f => f.Contains("NOT written", StringComparison.Ordinal));
        }
        else
        {
            var record = result.WrittenRecords.Single(r => r.Member == "LGIQ.US");
            Assert.Equal("Failed", record.Outcome);
            Assert.True(record.RecoveryRequired);
            Assert.Null(result.UnwrittenRecord);
        }
    }

    [Fact]
    public async Task F01_a_failed_execution_reported_by_the_invocation_is_Failed_and_the_run_stops()
    {
        var threw = new ReplayInvocationFacts(null, "System.TimeoutException", new ReplayDeltas(0, 1, 1, 2, 0, 0),
            [new("a1", AuditEventType.PolicyEvaluated, "Execute"), new("a2", AuditEventType.ActionFailed, "Execute")], [new("e1", ActionExecutionStatus.Failed)], true, "x", 0);

        var port = new FakePort { InvocationOverride = s => s == "SDC.US" ? threw : null };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.True(result.RecoveryRequired);
        Assert.Equal(["NGM.US", "SDC.US"], port.Invoked);
        Assert.Equal("Failed", result.WrittenRecords.Single(r => r.Member == "SDC.US").Outcome);
    }

    [Fact]
    public async Task F01_an_exception_before_any_write_stops_without_recovery_invocation_or_consumption()
    {
        var port = new FakePort { ThrowAt = ("NGM.US", "facts") };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.RecoveryRequired);
        Assert.False(result.StartMarkerWritten);
        Assert.Empty(port.Invoked);
        Assert.Contains(result.Failures, f => f.Contains("before any write", StringComparison.Ordinal));
    }

    // ==== F-02. Executed only when every invariant passes ===============================================================

    [Fact]
    public async Task F02_a_mutation_outside_the_approved_tables_turns_Executed_into_Failed_recovery_required()
    {
        var port = new FakePort { MutateOtherTableAfter = "LGIQ.US" };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        var record = result.WrittenRecords[^1];
        Assert.True(result.RecoveryRequired);
        Assert.Equal("LGIQ.US", result.StoppedAt);
        Assert.Equal(["NGM.US", "SDC.US", "LGIQ.US"], port.Invoked);
        Assert.Equal("Failed", record.Outcome);
        Assert.False(record.InvariantsPassed);
        Assert.True(record.RecoveryRequired);
        Assert.Contains(record.Failures, f => f.Contains("mutation outside the approved tables", StringComparison.Ordinal));
    }

    [Fact]
    public async Task F02_an_exact_delta_mismatch_or_an_audit_mismatch_is_never_Executed()
    {
        var m = Member("NGM.US");

        var deltaMismatch = new FakePort { InvocationOverride = s => s == "NGM.US" ? Executed(m) with { Deltas = new ReplayDeltas(653, 1, 1, 3, 0, 0) } : null };
        var first = await ReplaySixRunner.RunAsync(deltaMismatch, Authorization());
        Assert.Equal("Failed", first.WrittenRecords.Single().Outcome);
        Assert.True(first.RecoveryRequired);

        var auditMismatch = new FakePort { InvocationOverride = s => s == "NGM.US" ? Executed(m) with { Audits = [new("a1", AuditEventType.PolicyEvaluated, "Execute"), new("a2", AuditEventType.DuplicateSuppressed, "Execute")] } : null };
        var second = await ReplaySixRunner.RunAsync(auditMismatch, Authorization());
        Assert.Equal("Failed", second.WrittenRecords.Single().Outcome);
        Assert.True(second.RecoveryRequired);
    }

    [Fact]
    public async Task F09_stored_rows_that_differ_from_the_normaliser_output_or_inputs_changed_after_the_write_are_Failed()
    {
        var changedContent = new FakePort { InsertedLinesOverride = s => s == "SDC.US" ? [.. Lines(Member("SDC.US")).Skip(1), "SDC.US|other"] : null };
        var content = await ReplaySixRunner.RunAsync(changedContent, Authorization());
        Assert.Equal("Failed", content.WrittenRecords[^1].Outcome);
        Assert.Contains(content.WrittenRecords[^1].Failures, f => f.Contains("not exactly the normaliser's output", StringComparison.Ordinal));

        var changedInputs = new FakePort { CorruptInputsAfterInvokeFor = "SDC.US" };
        var inputs = await ReplaySixRunner.RunAsync(changedInputs, Authorization());
        Assert.Equal("Failed", inputs.WrittenRecords[^1].Outcome);
        Assert.True(inputs.RecoveryRequired);
    }

    // ==== census continuity, baseline, expiry ===========================================================================

    [Fact]
    public async Task A_census_change_between_members_stops_before_the_next_write_without_recovery()
    {
        var port = new FakePort { DriftBeforeCensusOf = "SDC.US" };
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.True(result.StartMarkerWritten);
        Assert.Equal(["NGM.US"], port.Invoked);
        Assert.Contains(result.Failures, f => f.Contains("previous member's verified census", StringComparison.Ordinal));
        Assert.Equal(ReplayEvidenceRecord.ReviewAction, result.RequiredAction(new string('d', 64)));
    }

    [Fact]
    public async Task The_baseline_census_must_match_the_authorisation_before_the_first_write()
    {
        var port = new FakePort();
        var result = await ReplaySixRunner.RunAsync(port, Authorization() with { BaselineCensusDigest = new string('f', 64) });

        Assert.False(result.CompletedAllSix);
        Assert.Empty(port.Invoked);
        Assert.Equal(0, port.Markers);
    }

    [Fact]
    public async Task An_authorisation_that_expires_mid_run_stops_before_the_next_member_write()
    {
        var port = new FakePort();
        var authorization = Authorization() with { ExpiresAtUtc = Now.AddSeconds(30) };
        var result = await ReplaySixRunner.RunAsync(port, authorization);

        Assert.False(result.CompletedAllSix);
        Assert.NotEmpty(port.Invoked);
        Assert.True(port.Invoked.Count < 6);
        Assert.Contains(result.Failures, f => f.Contains("expired", StringComparison.Ordinal));
    }

    // ==== F-05. single use by content digest ============================================================================

    [Fact]
    public async Task F05_a_copied_or_reformatted_authorisation_has_the_same_digest_and_is_refused_once_consumed()
    {
        var document = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget);
        var digest = DigestOf(document);

        // A copy at another path, re-indented, is byte-different but canonically identical.
        var reformatted = JsonNode.Parse(document)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        Assert.NotEqual(document, reformatted);
        Assert.Equal(digest, DigestOf(reformatted));

        Assert.Empty(ReplayEvidenceLocation.CheckUnconsumed([], digest, "replay-gate6-six-test"));
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(digest, "replay-gate6-six-test")], digest, "replay-gate6-six-test"));

        // The digest alone refuses: the same content consumed under a different recorded identifier is still consumed.
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(digest, "a-different-identifier")], digest, "replay-gate6-six-test"));
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(new string('e', 64), "replay-gate6-six-test")], digest, "replay-gate6-six-test"));
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(new string('e', 64), null)], digest, "replay-gate6-six-test"));

        // The database state: a second run over the same store is refused by the member preconditions (M5) before any write.
        var port = new FakePort();
        var authorization = Authorization();
        var first = await ReplaySixRunner.RunAsync(port, authorization);
        Assert.True(first.CompletedAllSix);
        Assert.Equal(1, port.Markers);

        var again = await ReplaySixRunner.RunAsync(port, authorization);
        Assert.False(again.CompletedAllSix);
        Assert.Equal(6, port.Invoked.Count);
        Assert.Equal(1, port.Markers);
    }

    // ==== F-06. replay-authorization@1 complete =========================================================================

    private static string AuthorizationDocument(ReplayPhase phase, ReplayTarget target, Action<JsonObject>? mutate = null, bool recomputeDigest = true)
    {
        var document = ReplayAuthorizationGuard.ExpectedFixedClauses(phase, target);
        document["AuthorizationId"] = "replay-gate6-six-test";
        document["Issuer"] = "owner";
        document["IssuedAtUtc"] = "2026-09-20T00:00:00Z";
        document["ExpiresAtUtc"] = "2026-09-21T00:00:00Z";
        document["ToolCommit"] = ToolCommit;
        document["Recovery"] = new JsonObject { ["PartialFailurePolicy"] = "M", ["BackupSha256"] = new string('d', 64), ["BaselineCensusDigest"] = FakePort.BaselineDigest };
        document["Rehearsal"] = phase == ReplayPhase.Real ? new JsonObject { ["AuthorizationDigest"] = new string('b', 64), ["SummarySha256"] = new string('c', 64) } : null;
        document["AuthorizationDigest"] = "0";

        if (recomputeDigest)
        {
            mutate?.Invoke(document);
            document["AuthorizationDigest"] = DigestOf(document.ToJsonString());
        }
        else
        {
            document["AuthorizationDigest"] = DigestOf(document.ToJsonString());
            mutate?.Invoke(document);
        }

        return document.ToJsonString();
    }

    private static string DigestOf(string json)
    {
        using var parsed = JsonDocument.Parse(json);

        return ReplayAuthorizationGuard.ComputeDigest(parsed.RootElement);
    }

    private static (ReplayAuthorization? Authorization, IReadOnlyList<string> Failures) Validate(string json, ReplayPhase phase = ReplayPhase.Rehearsal, ReplayTarget? target = null, DateTime? now = null) =>
        ReplayAuthorizationGuard.Validate(Encoding.UTF8.GetBytes(json), DigestOf(json), now ?? Now, phase, target ?? RehearsalTarget);

    [Fact]
    public void F06_a_complete_authorisation_binds_every_contract_value_explicitly()
    {
        var json = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget);
        var (authorization, failures) = Validate(json);

        Assert.Empty(failures);
        Assert.NotNull(authorization);

        var root = JsonNode.Parse(json)!;

        Assert.Equal("owner", root["Issuer"]!.GetValue<string>());
        Assert.Equal(6, root["Members"]!.AsArray().Count);
        Assert.Equal("0001784851", root["Members"]![5]!["Cik"]!.GetValue<string>());
        Assert.Equal("a4527d807a7006e0f9c989fe7383bb466b2fa73c26b85a03b48e865446095458", root["Members"]![5]!["PayloadSha256"]!.GetValue<string>());
        Assert.Equal("a5ff9a715ae89c838026c65d7daac66a14214b7d49dde0dc57bcc6d415202a03", root["Members"]![5]!["SidecarSha256"]!.GetValue<string>());
        Assert.Equal("f1e15943-f09d-4780-903c-381119841084", root["Members"]![5]!["OriginalRunId"]!.GetValue<string>());
        Assert.Equal("normalization.record:f1e15943-f09d-4780-903c-381119841084", root["Members"]![5]!["IdempotencyKey"]!.GetValue<string>());
        Assert.Equal(12, root["Inputs"]!["DurableFileCount"]!.GetValue<int>());
        Assert.Equal("ac100afd97a2568d8152a2962242bc00674aa9a2d1bbd18515c3ee941491d513", root["Inputs"]!["InputManifestSha256"]!.GetValue<string>());
        Assert.Equal("replay_user", root["Target"]!["User"]!.GetValue<string>());
        Assert.Equal("Development", root["Target"]!["Environment"]!.GetValue<string>());
        Assert.Equal("DataIngestion", root["Target"]!["RequiredCapability"]!.GetValue<string>());
        Assert.Equal("Disengaged", root["Target"]!["KillSwitch"]!.GetValue<string>());
        Assert.True(root["Target"]!["ProvidersDisabled"]!.GetValue<bool>());
        Assert.Equal("strictly-greater-than-0.5", root["V1Semantics"]!["Comparator"]!.GetValue<string>());
        Assert.Equal("refusal-before-no-series-and-gap-checks", root["V1Semantics"]!["RefusalPrecedence"]!.GetValue<string>());
        Assert.True(root["V1Semantics"]!["FirstQualifyingRefusalOnly"]!.GetValue<bool>());
        Assert.Contains("whole-stored-series", root["V1Semantics"]!["SpanScope"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(PinnedCounts, root["Deltas"]!["PerMemberObservations"]!.AsArray().Select(n => n!["Observations"]!.GetValue<int>()));
        Assert.Equal(3832, root["Deltas"]!["TotalObservations"]!.GetValue<int>());
        Assert.Equal(1, root["Deltas"]!["ProcessedActionsPerMember"]!.GetValue<int>());
        Assert.Equal(1, root["Deltas"]!["ActionExecutionsPerMember"]!.GetValue<int>());
        Assert.Equal(2, root["Deltas"]!["AuditRecordsPerMember"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["IngestionRuns"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["QuarantinedPayloads"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["UpdatesOrDeletes"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["UnrelatedTableMutations"]!.GetValue<int>());
        Assert.Equal(1, root["PostReplayEvaluation"]!["Count"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(root["StopConditions"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(root["Prohibitions"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(root["EvidenceRequirements"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(root["SingleUse"]!.GetValue<string>()));
        Assert.Equal("M", root["Recovery"]!["PartialFailurePolicy"]!.GetValue<string>());
    }

    public static TheoryData<string> ClauseMutations() =>
    [
        "Issuer", "Members.cik", "Members.payload", "Members.sidecar", "Members.run", "Members.key", "Members.order", "Members.count",
        "Inputs.manifest", "Inputs.commit", "Target.user", "Target.host", "Target.environment", "Target.capability", "Target.killswitch",
        "Target.providers", "Target.searchpath", "Purpose", "NoAcquisition", "V1.comparator", "V1.precedence", "V1.firstrefusal", "V1.span",
        "Deltas.member", "Deltas.total", "Deltas.processed", "Deltas.executions", "Deltas.audits", "Deltas.runs", "Deltas.quarantine",
        "Deltas.updates", "Deltas.unrelated", "Recovery.backup", "Recovery.baseline", "Recovery.policy", "PostEval.count", "StopConditions",
        "Prohibitions", "EvidenceRequirements", "SingleUse", "Schema", "ToolCommit.upper", "ExtraClause", "MissingClause", "Rehearsal.present",
        "Expires.beforeIssued", "Expires.notUtc",
    ];

    [Theory]
    [MemberData(nameof(ClauseMutations))]
    public void F06_any_changed_missing_or_extra_clause_is_refused_even_with_a_matching_digest(string mutation)
    {
        void Mutate(JsonObject d)
        {
            var first = d["Members"]![0]!.AsObject();

            switch (mutation)
            {
                case "Issuer": d["Issuer"] = " "; break;
                case "Members.cik": first["Cik"] = "0000000001"; break;
                case "Members.payload": first["PayloadSha256"] = new string('0', 64); break;
                case "Members.sidecar": first["SidecarSha256"] = new string('0', 64); break;
                case "Members.run": first["OriginalRunId"] = Guid.Empty.ToString(); break;
                case "Members.key": first["IdempotencyKey"] = "normalization.record:x"; break;
                case "Members.order": d["Members"]!.AsArray().RemoveAt(0); break;
                case "Members.count": d["Members"]!.AsArray().RemoveAt(5); break;
                case "Inputs.manifest": d["Inputs"]!["InputManifestSha256"] = new string('0', 64); break;
                case "Inputs.commit": d["Inputs"]!["DurableInputCommit"] = ToolCommit; break;
                case "Target.user": d["Target"]!["User"] = "postgres"; break;
                case "Target.host": d["Target"]!["Host"] = "127.0.0.2"; break;
                case "Target.environment": d["Target"]!["Environment"] = "Production"; break;
                case "Target.capability": d["Target"]!["RequiredCapability"] = "SimulatedExecution"; break;
                case "Target.killswitch": d["Target"]!["KillSwitch"] = "Engaged"; break;
                case "Target.providers": d["Target"]!["ProvidersDisabled"] = false; break;
                case "Target.searchpath": d["Target"]!["SearchPath"] = "evil"; break;
                case "Purpose": d["Purpose"] = "gate-6 repair"; break;
                case "NoAcquisition": d["NoAcquisition"] = "provider calls allowed"; break;
                case "V1.comparator": d["V1Semantics"]!["Comparator"] = "greater-than-or-equal-0.5"; break;
                case "V1.precedence": d["V1Semantics"]!["RefusalPrecedence"] = "gaps-first"; break;
                case "V1.firstrefusal": d["V1Semantics"]!["FirstQualifyingRefusalOnly"] = false; break;
                case "V1.span": d["V1Semantics"]!["SpanScope"] = "membership-span"; break;
                case "Deltas.member": d["Deltas"]!["PerMemberObservations"]![0]!["Observations"] = 654; break;
                case "Deltas.total": d["Deltas"]!["TotalObservations"] = 3833; break;
                case "Deltas.processed": d["Deltas"]!["ProcessedActionsPerMember"] = 2; break;
                case "Deltas.executions": d["Deltas"]!["ActionExecutionsPerMember"] = 2; break;
                case "Deltas.audits": d["Deltas"]!["AuditRecordsPerMember"] = 3; break;
                case "Deltas.runs": d["Deltas"]!["IngestionRuns"] = 1; break;
                case "Deltas.quarantine": d["Deltas"]!["QuarantinedPayloads"] = 1; break;
                case "Deltas.updates": d["Deltas"]!["UpdatesOrDeletes"] = 1; break;
                case "Deltas.unrelated": d["Deltas"]!["UnrelatedTableMutations"] = 1; break;
                case "Recovery.backup": d["Recovery"]!["BackupSha256"] = "not-a-digest"; break;
                case "Recovery.baseline": d["Recovery"]!.AsObject().Remove("BaselineCensusDigest"); break;
                case "Recovery.policy": d["Recovery"]!["PartialFailurePolicy"] = "S"; break;
                case "PostEval.count": d["PostReplayEvaluation"]!["Count"] = 2; break;
                case "StopConditions": d["StopConditions"] = "retry allowed"; break;
                case "Prohibitions": d["Prohibitions"] = "none"; break;
                case "EvidenceRequirements": d["EvidenceRequirements"] = "none"; break;
                case "SingleUse": d["SingleUse"] = "reusable"; break;
                case "Schema": d["Schema"] = "replay-authorization@2"; break;
                case "ToolCommit.upper": d["ToolCommit"] = ToolCommit.ToUpperInvariant(); break;
                case "ExtraClause": d["AllowUpdates"] = true; break;
                case "MissingClause": d.Remove("Prohibitions"); break;
                case "Rehearsal.present": d["Rehearsal"] = new JsonObject { ["AuthorizationDigest"] = new string('b', 64), ["SummarySha256"] = new string('c', 64) }; break;
                case "Expires.beforeIssued": d["ExpiresAtUtc"] = "2026-09-19T00:00:00Z"; break;
                case "Expires.notUtc": d["ExpiresAtUtc"] = "2026-09-21T00:00:00"; break;
                default: throw new InvalidOperationException(mutation);
            }
        }

        var (authorization, failures) = Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, Mutate));

        Assert.Null(authorization);
        Assert.NotEmpty(failures);
    }

    [Fact]
    public void F06_digest_command_line_expiry_phase_and_duplicate_property_are_enforced()
    {
        var valid = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget);
        var bytes = Encoding.UTF8.GetBytes(valid);

        Assert.Null(ReplayAuthorizationGuard.Validate(null, DigestOf(valid), Now, ReplayPhase.Rehearsal, RehearsalTarget).Authorization);
        Assert.Null(ReplayAuthorizationGuard.Validate(bytes, new string('0', 64), Now, ReplayPhase.Rehearsal, RehearsalTarget).Authorization);
        Assert.Null(ReplayAuthorizationGuard.Validate(bytes, DigestOf(valid), Now.AddDays(2), ReplayPhase.Rehearsal, RehearsalTarget).Authorization);
        Assert.Null(ReplayAuthorizationGuard.Validate(bytes, DigestOf(valid), Now, ReplayPhase.Real, RealTarget).Authorization);

        // Edited after digesting: the embedded digest no longer matches the content.
        var tampered = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Issuer"] = "someone else", recomputeDigest: false);
        Assert.Null(Validate(tampered).Authorization);

        var duplicated = valid.Insert(1, "\"Issuer\":\"x\",");
        Assert.Null(ReplayAuthorizationGuard.Validate(Encoding.UTF8.GetBytes(duplicated), DigestOf(valid), Now, ReplayPhase.Rehearsal, RehearsalTarget).Authorization);

        var real = AuthorizationDocument(ReplayPhase.Real, RealTarget);
        Assert.NotNull(Validate(real, ReplayPhase.Real, RealTarget).Authorization);
        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Real, RealTarget, d => d["Rehearsal"] = null), ReplayPhase.Real, RealTarget).Authorization);
    }

    [Fact]
    public void F06_a_real_replay_requires_the_committed_completed_rehearsal_summary_it_names()
    {
        var authorization = Validate(AuthorizationDocument(ReplayPhase.Real, RealTarget), ReplayPhase.Real, RealTarget).Authorization!;

        byte[] Summary(Action<Dictionary<string, object?>>? change = null)
        {
            var summary = new Dictionary<string, object?>
            {
                ["Schema"] = "replay-run-summary@1",
                ["Phase"] = "rehearsal",
                ["AuthorizationDigest"] = new string('b', 64),
                ["ToolCommit"] = ToolCommit,
                ["InputSetDigest"] = ReplaySixMembers.InputSetDigest(),
                ["BaselineCensusDigest"] = FakePort.BaselineDigest,
                ["CompletedAllSix"] = true,
                ["RecoveryRequired"] = false,
            };

            change?.Invoke(summary);

            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(summary));
        }

        ReplayAuthorization With(byte[] summary) => authorization with { RehearsalSummarySha256 = ReplayDigests.Sha256(summary) };

        var good = Summary();
        Assert.Empty(ReplayEvidenceLocation.VerifyRehearsal(With(good), good));
        Assert.NotEmpty(ReplayEvidenceLocation.VerifyRehearsal(With(good), null));
        Assert.NotEmpty(ReplayEvidenceLocation.VerifyRehearsal(authorization, good));

        foreach (var change in new Action<Dictionary<string, object?>>[]
        {
            s => s["CompletedAllSix"] = false,
            s => s["RecoveryRequired"] = true,
            s => s["Phase"] = "real",
            s => s["ToolCommit"] = new string('9', 40),
            s => s["InputSetDigest"] = new string('9', 64),
            s => s["BaselineCensusDigest"] = new string('9', 64),
            s => s["AuthorizationDigest"] = new string('9', 64),
        })
        {
            var bad = Summary(change);
            Assert.NotEmpty(ReplayEvidenceLocation.VerifyRehearsal(With(bad), bad));
        }
    }

    // ==== F-07. binary revision binding ==================================================================================

    private static ReplayRevisionFacts CleanRevision() => new(ToolCommit, "false", ToolCommit + "\n", string.Empty, true, [], false);

    [Fact]
    public void F07_the_running_binary_must_be_a_clean_build_of_the_authorised_commit_on_a_clean_descendant_checkout()
    {
        Assert.Empty(ReplayRevisionGuard.Check(CleanRevision(), ToolCommit));

        const string later = "fedcba9876543210fedcba9876543210fedcba98";
        Assert.Empty(ReplayRevisionGuard.Check(CleanRevision() with { Head = later, PathsChangedSinceToolCommit = ["tools/replay-six/evidence/abc/started.json", "declarations/replay-authorization-2026-09.json"] }, ToolCommit));

        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { EmbeddedSourceRevision = later }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { EmbeddedSourceRevision = null }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { EmbeddedSourceDirty = "true" }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { EmbeddedSourceDirty = null }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { Head = later, ToolCommitIsAncestorOfHead = false }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { Head = later, PathsChangedSinceToolCommit = ["tools/replay-six/ReplaySixContract.cs"] }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { Head = later, PathsChangedSinceToolCommit = ["src/AI.Investment.Application/Ingestion/ArchivedPayloadReplayService.cs"] }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { Head = later, PathsChangedSinceToolCommit = null }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { PorcelainStatus = " M src/x.cs" }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { PorcelainStatus = null }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { LockPresent = true }, ToolCommit));
        Assert.NotEmpty(ReplayRevisionGuard.Check(CleanRevision() with { Head = null }, ToolCommit));
    }

    [Fact]
    public void F07_the_tool_project_stamps_its_build_revision_and_dirty_state_into_the_binary()
    {
        var project = File.ReadAllText(Universe.RepositoryPath("tools", "replay-six", "ReplaySix.csproj"));
        var program = File.ReadAllText(Universe.RepositoryPath("tools", "replay-six", "Program.cs"));

        Assert.Contains("ReplaySixSourceRevision", project, StringComparison.Ordinal);
        Assert.Contains("ReplaySixSourceDirty", project, StringComparison.Ordinal);
        Assert.Contains("BeforeTargets=\"GetAssemblyAttributes\"", project, StringComparison.Ordinal);
        Assert.Contains("GetValueOrDefault(\"ReplaySixSourceRevision\")", program, StringComparison.Ordinal);
        Assert.Contains("GetValueOrDefault(\"ReplaySixSourceDirty\")", program, StringComparison.Ordinal);
    }

    // ==== command line =================================================================================================

    [Fact]
    public void The_command_line_accepts_exactly_one_mode_and_no_member_or_order_selection()
    {
        Assert.Equal(ReplayToolMode.VerifyInputs, ReplayCommandLineParser.Parse(["--verify-inputs", "--repository", "C:\\r"])!.Mode);
        Assert.Equal(ReplayToolMode.Census, ReplayCommandLineParser.Parse(["--census", "--repository", "C:\\r", "--out", "c.json"])!.Mode);

        var execute = ReplayCommandLineParser.Parse(["--execute", "--phase", "rehearsal", "--repository", "C:\\r", "--authorization", "a.json", "--authorization-digest", new string('a', 64)]);
        Assert.Equal(ReplayToolMode.Execute, execute!.Mode);
        Assert.Equal(ReplayPhase.Rehearsal, execute.Phase);

        Assert.Null(ReplayCommandLineParser.Parse([]));
        Assert.Null(ReplayCommandLineParser.Parse(["--repository", "C:\\r"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--verify-inputs", "--census", "--repository", "C:\\r"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--execute", "--phase", "real", "--repository", "C:\\r", "--authorization", "a.json"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--execute", "--phase", "both", "--repository", "C:\\r", "--authorization", "a.json", "--authorization-digest", "x"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--execute", "--phase", "real", "--repository", "C:\\r", "--authorization", "a.json", "--authorization-digest", "x", "--member", "SHPW.US"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--execute", "--phase", "real", "--repository", "C:\\r", "--repository", "C:\\s", "--authorization", "a.json", "--authorization-digest", "x"]));
        Assert.Null(ReplayCommandLineParser.Parse(["--verify-inputs", "--repository", "C:\\r", "--out", "x"]));
    }

    // ==== R / S. providers, environment ================================================================================

    private static ReplayEnvironmentFacts Facts(Dictionary<string, string>? env = null) => new(
        env ?? new Dictionary<string, string> { ["AIINV_REPLAY_TARGET"] = "x", ["Path"] = "C:\\" },
        "Development",
        KillSwitchState.Disengaged,
        true,
        0,
        "false",
        "false");

    [Fact]
    public void R_providers_must_be_unregistered_and_disabled_and_the_tool_reaches_no_network_or_acquisition_type()
    {
        Assert.Empty(ReplayEnvironmentGuard.Check(Facts()));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { RegisteredDataProviders = 1 }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { EodhdEnabledSetting = "true" }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts(new() { ["AIINV_REPLAY_TARGET"] = "x", ["Providers__SecEdgar__Enabled"] = "true" })));

        foreach (var file in new[] { "ReplaySixContract.cs", "Program.cs" })
        {
            var source = File.ReadAllText(Universe.RepositoryPath("tools", "replay-six", file));

            foreach (var forbidden in new[] { "HttpClient", "System.Net.Http", "WebRequest", "Dns.", "AcquisitionAuthorization", "IDataAcquisition", "SecEdgarProvider", "EodhdProvider", "Migrate", "EnsureCreated", "SaveChanges", "ExecuteSql" })
            {
                Assert.False(source.Contains(forbidden, StringComparison.Ordinal), file + " contains " + forbidden);
            }
        }

        var parameters = typeof(ArchivedPayloadReplayService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType.Name).ToArray();
        Assert.Equal(["IArchivedRunLookup", "IRawResponseArchive", "INormalizationPipeline"], parameters);
    }

    [Fact]
    public void S_environment_kill_switch_capability_and_AIINV_variables_are_checked_before_any_write()
    {
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { KillSwitch = KillSwitchState.Engaged }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { KillSwitch = KillSwitchState.Unknown }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { DataIngestionEnabled = false }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts() with { HostEnvironmentName = "Production" }));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts(new() { ["AIINV_REPLAY_TARGET"] = "x", ["AIINV_KILL_SWITCH"] = "0" })));
        Assert.NotEmpty(ReplayEnvironmentGuard.Check(Facts(new() { ["AIINV_REPLAY_TARGET"] = "x", ["AIINV_GATE6_FAULT2_EVALUATION"] = "1" })));
    }

    // ==== U / F-03. provenance evidence ================================================================================

    [Fact]
    public async Task U_every_executed_member_writes_a_complete_deterministic_evidence_record()
    {
        var port = new FakePort();
        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.Equal(6, result.WrittenRecords.Count);
        Assert.Equal(6, port.Evidence.Count);
        Assert.Equal(1, port.Markers);

        foreach (var record in port.Evidence)
        {
            var member = Member(record.Member);

            Assert.Equal(ReplayEvidenceRecord.SchemaName, record.Schema);
            Assert.Equal("replay-gate6-six-test", record.AuthorizationId);
            Assert.True(ReplayDigests.IsSha256Hex(record.AuthorizationDigest));
            Assert.Equal(ToolCommit, record.ToolCommit);
            Assert.Equal("replay_user", record.TargetUser);
            Assert.Equal(member.RunId, record.OriginalRunId);
            Assert.Equal(member.IdempotencyKey, record.IdempotencyKey);
            Assert.Equal(member.ContentHash, record.PayloadSha256);
            Assert.Equal(member.SidecarSha256, record.SidecarSha256);
            Assert.Equal("Executed", record.Outcome);
            Assert.False(record.RecoveryRequired);
            Assert.Equal(ReplayEvidenceRecord.NoAction, record.RequiredAction);
            Assert.True(record.InvariantsPassed);
            Assert.Equal("Replayed", record.ServiceStatus);
            Assert.Null(record.ExceptionType);
            Assert.Equal([AuditEventType.PolicyEvaluated, AuditEventType.ActionExecuted], record.Audits.Select(a => a.EventType));
            Assert.All(record.Audits, a => Assert.Equal("Execute", a.PolicyOutcome));
            Assert.Equal(ActionExecutionStatus.Succeeded, Assert.Single(record.Executions).Status);
            Assert.True(record.ProcessedActionClaimed);
            Assert.NotNull(record.ProcessedActionClaimedAtUtc);
            Assert.Equal(record.RowDeltas.Expected, record.RowDeltas.Actual);
            Assert.Equal(member.ExpectedObservations, record.RowDeltas.Expected["observations"]);
            Assert.Equal(2, record.RowDeltas.Expected["audit_records"]);
            Assert.Equal(record.TableDeltas.Expected, record.TableDeltas.Actual);
            Assert.Equal(0, record.TableDeltas.Expected["public.ingestion_runs"]);
            Assert.Equal(member.ExpectedObservations, record.ProbeAdmitted.Actual);
            Assert.Equal(member.ExpectedRejectedRows, record.ProbeRejected.Actual);
            Assert.Equal(member.ExpectedObservations, record.Observations.Actual);
            Assert.Equal(0, record.ObservationsBefore);
            Assert.Equal(member.ExpectedObservations, record.InsertedObservationCount);
            Assert.True(ReplayDigests.IsSha256Hex(record.InsertedObservationIdsDigest));
            Assert.True(ReplayDigests.IsSha256Hex(record.InsertedObservationContentDigest));
            Assert.True(ReplayDigests.IsSha256Hex(record.CensusBeforeDigest));
            Assert.True(ReplayDigests.IsSha256Hex(record.CensusAfterDigest));
            Assert.NotEqual(record.CensusBeforeDigest, record.CensusAfterDigest);
            Assert.Equal(record.ToJson(), record.ToJson());
        }

        for (var i = 1; i < port.Evidence.Count; i++)
        {
            Assert.Equal(port.Evidence[i - 1].CensusAfterDigest, port.Evidence[i].CensusBeforeDigest);
        }
    }

    // ==== V. the real normaliser's counts on the durable bytes ==========================================================

    [Fact]
    public async Task V_the_current_normaliser_admits_exactly_the_pinned_counts_from_the_durable_payloads()
    {
        var expected = new Dictionary<string, (int Admitted, int Rejected)>(StringComparer.Ordinal)
        {
            ["NGM.US"] = (653, 1), ["SDC.US"] = (569, 2), ["LGIQ.US"] = (900, 3), ["ONEM.US"] = (378, 3), ["QUMU.US"] = (363, 5), ["SHPW.US"] = (969, 20),
        };

        var configuration = new ConfigurationBuilder()
            .SetBasePath(Universe.RepositoryPath("src", "AI.Investment.Api"))
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=replay_six_no_database;Username=none;Password=none;Timeout=1",
                ["RawArchive:RootPath"] = ArchiveRoot,
                ["Providers:Eodhd:Enabled"] = "false",
                ["Providers:SecEdgar:Enabled"] = "false",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);

        await using var provider = services.BuildServiceProvider();
        var source = SourceId.Create("eodhd-eod");
        var normalizer = provider.GetServices<INormalizer>().Single(n => n.CanNormalize(source, DataCategory.MarketPrices));

        foreach (var member in ReplaySixMembers.Ordered())
        {
            var (payload, _) = DurableBytes(member);
            var retrieved = DateTime.Parse(member.RetrievedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

            var result = await normalizer.NormalizeAsync(new NormalizationInput(
                source, DataCategory.MarketPrices, IngestionSubject.Create("Security", member.Symbol), ContentHash.Create(member.ContentHash), payload, retrieved));

            Assert.False(result.IsQuarantined);
            Assert.Equal(expected[member.Symbol].Admitted, result.Observations.Count);
            Assert.Equal(expected[member.Symbol].Rejected, result.RejectedRows);
            Assert.Equal(member.ExpectedObservations, result.Observations.Count);
            Assert.Equal(member.ExpectedRejectedRows, result.RejectedRows);
            Assert.All(result.Observations, o => Assert.Equal(retrieved, o.Provenance.RetrievedAtUtc));
            Assert.All(result.Observations, o => Assert.Equal("security.close", o.Attribute));

            var lines = result.Observations.Select(o => ReplayDigests.ObservationLine(o.Provenance.AsOfUtc, o.Provenance.PublishedAtUtc, o.Provenance.RetrievedAtUtc, o.Value.Canonical, o.Provenance.SourceId.Value, o.Provenance.SourceRecordId)).ToList();
            Assert.Equal(member.ExpectedObservations, lines.Distinct(StringComparer.Ordinal).Count());
            Assert.All(lines, l => Assert.Contains("|eodhd-eod|" + member.Symbol, l, StringComparison.Ordinal));
            Assert.Empty(provider.GetServices<IDataProvider>());
        }

        Assert.Equal(3832, ReplaySixMembers.All.Sum(m => m.ExpectedObservations));
    }

    [Fact]
    public void The_canonical_observation_line_is_identical_for_an_in_memory_instant_and_its_stored_microsecond_value()
    {
        var inMemory = new DateTime(2026, 9, 5, 1, 31, 47, DateTimeKind.Utc).AddTicks(1127109);
        var stored = DateTime.SpecifyKind(new DateTime(inMemory.Ticks - (inMemory.Ticks % 10)), DateTimeKind.Unspecified);

        Assert.Equal(ReplayDigests.ObservationLine(inMemory, inMemory, inMemory, "1.5", "eodhd-eod", "NGM.US"), ReplayDigests.ObservationLine(stored, stored, stored, "1.5", "eodhd-eod", "NGM.US"));
    }

    [Fact]
    public void The_census_digest_is_order_independent_and_sensitive_to_every_count_checksum_and_schema_digest()
    {
        ReplayCensus Census(long rows, decimal checksum, string migrations, bool reversed = false)
        {
            var pairs = new List<KeyValuePair<string, ReplayTableCensus>>
            {
                new("public.observations", new(rows, checksum)),
                new("public.audit_records", new(7, 3m)),
            };

            if (reversed)
            {
                pairs.Reverse();
            }

            return new ReplayCensus(new Dictionary<string, ReplayTableCensus>(pairs, StringComparer.Ordinal), "r", "c", migrations);
        }

        var baseline = Census(10, 5m, "m").Digest();

        Assert.True(ReplayDigests.IsSha256Hex(baseline));
        Assert.Equal(baseline, Census(10, 5m, "m", reversed: true).Digest());
        Assert.NotEqual(baseline, Census(11, 5m, "m").Digest());
        Assert.NotEqual(baseline, Census(10, 6m, "m").Digest());
        Assert.NotEqual(baseline, Census(10, 5m, "m2").Digest());
    }

    // ==== the fake port =================================================================================================

    private static ReplayAuthorization Authorization() =>
        new("replay-gate6-six-test", new string('a', 64), "owner", Now.AddHours(-1), Now.AddHours(12), ReplayPhase.Rehearsal, ToolCommit,
            RehearsalTarget, FakePort.BaselineDigest, new string('d', 64), null, null);

    /// <summary>An in-memory store that behaves like a correct seam unless told otherwise. No database.</summary>
    private sealed class FakePort : IReplaySixPort
    {
        public static readonly string BaselineDigest = Census(0, 0, 0, 0, 0m, 0m).Digest();

        private long _observations;
        private long _processed;
        private long _executions;
        private long _audits;
        private decimal _observationChecksum;
        private decimal _otherChecksum;
        private int _clock;
        private string? _current;
        private bool _invokedCurrent;

        public List<string> Invoked { get; } = [];

        public List<ReplayEvidenceRecord> Evidence { get; } = [];

        public int Markers { get; private set; }

        public Func<string, ReplayStoreFacts?> FactsOverride { get; init; } = _ => null;

        public Func<string, ReplayInvocationFacts?> InvocationOverride { get; init; } = _ => null;

        public Func<string, List<string>?> InsertedLinesOverride { get; init; } = _ => null;

        public string? MutateOtherTableAfter { get; init; }

        public string? DriftBeforeCensusOf { get; init; }

        public string? CorruptInputsAfterInvokeFor { get; init; }

        public (string Member, string Where)? ThrowAt { get; init; }

        public DateTime UtcNow() => Now.AddSeconds(10 * _clock++);

        private void MaybeThrow(string where)
        {
            if (ThrowAt is { } t && t.Member == _current && t.Where == where)
            {
                throw where == "evidence" ? new InvalidOperationException("injected") : new TimeoutException("injected");
            }
        }

        public (byte[]? Payload, byte[]? Sidecar) ReadInputs(ReplayMember member)
        {
            if (member.Symbol != _current)
            {
                _current = member.Symbol;
                _invokedCurrent = false;
            }

            if (_invokedCurrent)
            {
                MaybeThrow("inputs-after");

                if (CorruptInputsAfterInvokeFor == member.Symbol)
                {
                    var (p, s) = DurableBytes(member);
                    p[0] ^= 0x01;

                    return (p, s);
                }
            }

            return DurableBytes(member);
        }

        public Task<ReplayNormalizerProbe> ProbeNormalizerAsync(ReplayMember member, byte[] payload) => Task.FromResult(ReadyProbe(member));

        public Task<ReplayStoreFacts> ReadStoreFactsAsync(ReplayMember member)
        {
            _current = member.Symbol;
            _invokedCurrent = false;
            MaybeThrow("facts");

            var facts = FactsOverride(member.Symbol) ?? ReadyFacts(member);

            // After a completed member the key and closes exist: a second run over the same state must see them.
            return Task.FromResult(Invoked.Contains(member.Symbol) ? facts with { ExistingCloses = member.ExpectedObservations, KeyClaimed = true } : facts);
        }

        public Task<ReplayCensus> CensusAsync()
        {
            if (_invokedCurrent)
            {
                MaybeThrow("after-census");
            }
            else if (DriftBeforeCensusOf == _current)
            {
                _otherChecksum += 1m;
            }

            return Task.FromResult(Census(_observations, _processed, _executions, _audits, _observationChecksum, _otherChecksum));
        }

        public Task WriteStartMarkerAsync()
        {
            Markers++;

            return Task.CompletedTask;
        }

        public Task<ReplayInvocationFacts> InvokeAsync(ReplayMember member)
        {
            Invoked.Add(member.Symbol);
            _invokedCurrent = true;

            _observations += member.ExpectedObservations;
            _processed++;
            _executions++;
            _audits += 2;
            _observationChecksum += InsertedChecksum(member);

            if (MutateOtherTableAfter == member.Symbol)
            {
                _otherChecksum += 1m;
            }

            MaybeThrow("invoke");

            return Task.FromResult(InvocationOverride(member.Symbol) ?? Executed(member));
        }

        public Task<ReplayInsertedFacts> ReadInsertedAsync(ReplayMember member)
        {
            MaybeThrow("read-inserted");

            var ids = Enumerable.Range(0, member.ExpectedObservations).Select(i => new Guid(i, (short)member.Order, 0, new byte[8]).ToString("d")).ToList();
            var lines = InsertedLinesOverride(member.Symbol) ?? Lines(member);
            var retrieved = DateTime.Parse(member.RetrievedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

            return Task.FromResult(new ReplayInsertedFacts(ids, lines, InsertedChecksum(member), Enumerable.Repeat(retrieved, member.ExpectedObservations).ToList(), 0));
        }

        public void WriteEvidence(ReplayEvidenceRecord record)
        {
            MaybeThrow("evidence");
            Evidence.Add(record);
        }

        private static decimal InsertedChecksum(ReplayMember member) => member.ExpectedObservations * 1000m + member.Order;

        private static ReplayCensus Census(long observations, long processed, long executions, long audits, decimal observationChecksum, decimal otherChecksum) =>
            new(new Dictionary<string, ReplayTableCensus>(StringComparer.Ordinal)
            {
                ["public.observations"] = new(1_077_380 + observations, 5m + observationChecksum),
                ["public.processed_actions"] = new(3_754 + processed, 7m),
                ["public.action_executions"] = new(3_753 + executions, 11m),
                ["public.audit_records"] = new(7_592 + audits, 13m),
                ["public.ingestion_runs"] = new(2_290, 17m),
                ["public.quarantined_payloads"] = new(60, 19m + otherChecksum),
            }, "relations", "columns", "migrations");
    }
}
