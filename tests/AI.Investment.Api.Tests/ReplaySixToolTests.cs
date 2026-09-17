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

    private static readonly int[] PinnedRawRows = [654, 571, 903, 381, 368, 989];

    private static readonly int[] PinnedRejectedRows = [1, 2, 3, 3, 5, 20];

    private static readonly string[] ExternalStops = ["unexpected-network-activity"];

    private static readonly string[] RequiredCaptureFields = ["EvaluationResultArtifact", "Fault2Count", "FaultEventCount", "FaultMemberCount", "InputsDigest", "NoSeriesCount", "ResultDigest"];

    private static readonly string[] InjectedBackupFailure = ["backup-hash-mismatch: injected"];

    private static readonly string[] PreconsumptionOnly = ["preconsumption"];

    private static readonly string[] SumsFailure = ["unexpected-observation-delta: Deltas totals are not the sums of the member RawRows, RejectedRows and ExpectedWrittenRows"];

    private static readonly string[] ConsumptionThenWrites = ["preconsumption", "marker", "invoke:NGM.US", "invoke:SDC.US", "invoke:LGIQ.US", "invoke:ONEM.US", "invoke:QUMU.US", "invoke:SHPW.US"];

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

    /// <summary>A synthetic, never-opened backup path for documents that are only validated. Absolute and outside the repository.</summary>
    private static readonly string SyntheticBackupPath = Path.Combine(Path.GetTempPath(), "aiinv-replay-six-tests", "synthetic-never-opened.pgdump");

    private const string EvidenceCommit = "fedcba9876543210fedcba9876543210fedcba98";

    /// <summary>Synthetic Gate-6 result lines, digested by the report writer's own rule (SHA-256 of the LF-joined lines).</summary>
    private static readonly string[] Gate6FixtureCanonicalLines =
        ["result-kind=gate6-v1-fault2-faithful-evaluation", "rule=gate6-coverage@1", "unexplained-move.ratio=0.5", "unexplained-move.refusal=strictly-greater-than-ratio", "fault2.wired=true", "synthetic-result-line"];

    private static readonly string[] Gate6FixtureInputLines = ["input|0000000001|TEST.US|ready|2024-01-01|2024-01-31|requested|synthetic"];

    private static readonly string Gate6FixtureResultDigest = ReplayDigests.Sha256Lines(Gate6FixtureCanonicalLines);

    private static readonly string Gate6FixtureInputsDigest = ReplayDigests.Sha256Lines(Gate6FixtureInputLines);

    /// <summary>Synthetic rehearsal values (deliberately not any real rehearsal's): the next rehearsal produces the real ones.</summary>
    private static JsonObject RehearsalBinding() => new()
    {
        ["AuthorizationDigest"] = new string('b', 64),
        ["SummarySha256"] = new string('c', 64),
        ["FinalCensusDigest"] = new string('9', 64),
        ["Gate6InputsDigest"] = Gate6FixtureInputsDigest,
        ["Gate6ResultDigest"] = Gate6FixtureResultDigest,
        ["Gate6FaultMembers"] = 11,
        ["Gate6FaultEvents"] = 12,
        ["Gate6Fault2Count"] = 10,
        ["Gate6NoSeriesCount"] = 1,
    };

    private static string AuthorizationDocument(ReplayPhase phase, ReplayTarget target, Action<JsonObject>? mutate = null, bool recomputeDigest = true)
    {
        var document = ReplayAuthorizationGuard.ExpectedFixedClauses(phase, target);
        document["AuthorizationId"] = "replay-gate6-six-test";
        document["Issuer"] = "owner";
        document["IssuedAtUtc"] = "2026-09-20T00:00:00Z";
        document["ExpiresAtUtc"] = "2026-09-21T00:00:00Z";
        document["ToolCommit"] = ToolCommit;
        document["EvidenceCommit"] = phase == ReplayPhase.Real ? EvidenceCommit : null;
        document["Recovery"] = new JsonObject
        {
            ["PartialFailurePolicy"] = "M",
            ["BackupPath"] = SyntheticBackupPath,
            ["BackupSizeBytes"] = 4096,
            ["BackupSha256"] = new string('d', 64),
            ["BaselineCensusDigest"] = FakePort.BaselineDigest,
        };
        document["Rehearsal"] = phase == ReplayPhase.Real ? RehearsalBinding() : null;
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
        Assert.Equal(PinnedCounts, root["Members"]!.AsArray().Select(n => n!["ExpectedWrittenRows"]!.GetValue<int>()));
        Assert.Equal(PinnedRawRows, root["Members"]!.AsArray().Select(n => n!["RawRows"]!.GetValue<int>()));
        Assert.Equal(PinnedRejectedRows, root["Members"]!.AsArray().Select(n => n!["RejectedRows"]!.GetValue<int>()));
        Assert.Equal("batch-SHPW-MarketPrices", root["Members"]![5]!["OriginalCorrelationId"]!.GetValue<string>());
        Assert.Equal(3866, root["Deltas"]!["TotalRawRows"]!.GetValue<int>());
        Assert.Equal(34, root["Deltas"]!["TotalRejectedRows"]!.GetValue<int>());
        Assert.Equal(3832, root["Deltas"]!["TotalExpectedWrittenRows"]!.GetValue<int>());
        Assert.Equal("replay-authorization@2", root["Schema"]!.GetValue<string>());
        Assert.Null(root["EvidenceCommit"]);
        Assert.Equal(SyntheticBackupPath, root["Recovery"]!["BackupPath"]!.GetValue<string>());
        Assert.Equal(4096, root["Recovery"]!["BackupSizeBytes"]!.GetValue<long>());
        Assert.Equal(ReplayAuthorizationGuard.EvaluationKind, root["PostReplayEvaluation"]!["Kind"]!.GetValue<string>());
        Assert.False(root["PostReplayEvaluation"]!["ExpectedProductionResultPreAuthorized"]!.GetValue<bool>());
        Assert.Equal(1, root["Deltas"]!["ProcessedActionsPerMember"]!.GetValue<int>());
        Assert.Equal(1, root["Deltas"]!["ActionExecutionsPerMember"]!.GetValue<int>());
        Assert.Equal(2, root["Deltas"]!["AuditRecordsPerMember"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["IngestionRuns"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["QuarantinedPayloads"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["UpdatesOrDeletes"]!.GetValue<int>());
        Assert.Equal(0, root["Deltas"]!["UnrelatedTableMutations"]!.GetValue<int>());
        Assert.Equal(1, root["PostReplayEvaluation"]!["Count"]!.GetValue<int>());
        Assert.Equal(ReplayStopConditions.ToolEnforced, root["StopConditions"]!["ToolEnforced"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(ExternalStops, root["StopConditions"]!["ExternallyEnforced"]!.AsArray().Select(n => n!.GetValue<string>()));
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
        "Expires.beforeIssued", "Expires.notUtc", "EvidenceCommit.present", "Recovery.path", "Recovery.size", "Members.raw", "Members.correlation",
        "PostEval.kind", "PostEval.capture", "Stops.missing",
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
                case "Deltas.member": d["Members"]![0]!["ExpectedWrittenRows"] = 654; break;
                case "Deltas.total": d["Deltas"]!["TotalExpectedWrittenRows"] = 3833; break;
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
                case "Schema": d["Schema"] = "replay-authorization@1"; break;
                case "ToolCommit.upper": d["ToolCommit"] = ToolCommit.ToUpperInvariant(); break;
                case "ExtraClause": d["AllowUpdates"] = true; break;
                case "MissingClause": d.Remove("Prohibitions"); break;
                case "Rehearsal.present": d["Rehearsal"] = RehearsalBinding(); break;
                case "Expires.beforeIssued": d["ExpiresAtUtc"] = "2026-09-19T00:00:00Z"; break;
                case "Expires.notUtc": d["ExpiresAtUtc"] = "2026-09-21T00:00:00"; break;
                case "EvidenceCommit.present": d["EvidenceCommit"] = EvidenceCommit; break;
                case "Recovery.path": d["Recovery"]!["BackupPath"] = "backups/relative.pgdump"; break;
                case "Recovery.size": d["Recovery"]!["BackupSizeBytes"] = 0; break;
                case "Members.raw": first["RawRows"] = 655; break;
                case "Members.correlation": first["OriginalCorrelationId"] = "batch-NGM-Other"; break;
                case "PostEval.kind": d["PostReplayEvaluation"]!["Kind"] = "gate6-v2"; break;
                case "PostEval.capture": d["PostReplayEvaluation"]!["RequiredCapture"]!.AsArray().RemoveAt(0); break;
                case "Stops.missing": d["StopConditions"]!["ToolEnforced"]!.AsArray().RemoveAt(0); break;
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

    // ==== F8.22. replay-authorization@2: rehearsal binding =============================================================

    private static ReplayAuthorization RealAuthorization() =>
        Validate(AuthorizationDocument(ReplayPhase.Real, RealTarget), ReplayPhase.Real, RealTarget).Authorization!;

    /// <summary>Synthetic committed rehearsal evidence matching <see cref="RehearsalBinding"/>. Each part can be changed.</summary>
    private static (byte[] Summary, byte[] Final, byte[] Gate6) RehearsalEvidence(
        Action<Dictionary<string, object?>>? summary = null,
        Action<Dictionary<string, object?>>? final = null,
        Action<Dictionary<string, object?>>? gate6 = null,
        Action<Dictionary<string, long>>? counts = null,
        string? toolCommit = null)
    {
        var s = new Dictionary<string, object?>
        {
            ["Schema"] = "replay-run-summary@1",
            ["Phase"] = "rehearsal",
            ["AuthorizationDigest"] = new string('b', 64),
            ["ToolCommit"] = toolCommit ?? ToolCommit,
            ["InputSetDigest"] = ReplaySixMembers.InputSetDigest(),
            ["BaselineCensusDigest"] = FakePort.BaselineDigest,
            ["Target"] = "127.0.0.1:5432/" + RehearsalDatabase + " as replay_user",
            ["CompletedAllSix"] = true,
            ["RecoveryRequired"] = false,
        };
        summary?.Invoke(s);

        var f = new Dictionary<string, object?>
        {
            ["Schema"] = "replay-evidence@1",
            ["Phase"] = "rehearsal",
            ["AuthorizationDigest"] = new string('b', 64),
            ["ToolCommit"] = toolCommit ?? ToolCommit,
            ["Member"] = "SHPW.US",
            ["Outcome"] = "Executed",
            ["RecoveryRequired"] = false,
            ["CensusAfterDigest"] = new string('9', 64),
        };
        final?.Invoke(f);

        var c = new Dictionary<string, long>
        {
            ["Fault members"] = 11,
            ["Fault events"] = 12,
            ["Fault[2] coverage events recorded"] = 10,
            ["no-series members"] = 1,
            ["Silent refusals"] = 0,
        };
        counts?.Invoke(c);

        var g = new Dictionary<string, object?>
        {
            ["ResultKind"] = "gate6-v1-fault2-faithful-evaluation",
            ["IsSealedHistoricalResult"] = false,
            ["ReplacesSealedResult"] = false,
            ["DeclarationSha256"] = ReplayAuthorizationGuard.V1DeclarationSha256,
            ["InputsDigest"] = Gate6FixtureInputsDigest,
            ["ResultDigest"] = Gate6FixtureResultDigest,
            ["CanonicalLines"] = Gate6FixtureCanonicalLines,
            ["MemberInputLines"] = Gate6FixtureInputLines,
            ["Source"] = new Dictionary<string, object?> { ["Database"] = RehearsalDatabase, ["ReadOnlySessionVerified"] = true },
            ["Counts"] = c.Select(kv => new Dictionary<string, object?> { ["Name"] = kv.Key, ["Value"] = kv.Value }).ToList(),
        };
        gate6?.Invoke(g);

        return (Encoding.UTF8.GetBytes(JsonSerializer.Serialize(s)), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(f)), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(g)));
    }

    private static ReplayAuthorization BoundTo(byte[] summary) => RealAuthorization() with { RehearsalSummarySha256 = ReplayDigests.Sha256(summary) };

    [Fact]
    public void F06_a_real_replay_requires_the_committed_completed_rehearsal_it_names_with_its_final_census_and_gate6_result()
    {
        var (summary, final, gate6) = RehearsalEvidence();
        var authorization = BoundTo(summary);

        Assert.Empty(ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, gate6));

        // Missing parts, or a summary other than the authorised bytes.
        Assert.Contains(ReplayEvidenceLocation.VerifyRehearsal(authorization, null, final, gate6), f => f.StartsWith("rehearsal-evidence-mismatch", StringComparison.Ordinal));
        Assert.Contains(ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, null, gate6), f => f.Contains("final member record", StringComparison.Ordinal));
        Assert.Contains(ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, null), f => f.Contains("Gate-6 evaluation", StringComparison.Ordinal));
        Assert.Contains(ReplayEvidenceLocation.VerifyRehearsal(RealAuthorization(), summary, final, gate6), f => f.Contains("SHA-256", StringComparison.Ordinal));

        foreach (var change in new Action<Dictionary<string, object?>>[]
        {
            s => s["CompletedAllSix"] = false,
            s => s["RecoveryRequired"] = true,
            s => s["Phase"] = "real",
            s => s["ToolCommit"] = new string('9', 40),
            s => s["InputSetDigest"] = new string('9', 64),
            s => s["BaselineCensusDigest"] = new string('9', 64),
            s => s["AuthorizationDigest"] = new string('9', 64),
            s => s["Target"] = "127.0.0.1:5432/ai_investment as replay_user",
        })
        {
            var (bad, badFinal, badGate6) = RehearsalEvidence(summary: change);
            Assert.NotEmpty(ReplayEvidenceLocation.VerifyRehearsal(BoundTo(bad), bad, badFinal, badGate6));
        }
    }

    public static TheoryData<string> RehearsalBindingMutations() =>
    [
        "final-census", "final-not-executed", "final-recovery", "final-other-member", "final-other-rehearsal", "gate6-inputs", "gate6-result",
        "gate6-fault-members", "gate6-fault-events", "gate6-fault2", "gate6-no-series", "gate6-silent", "gate6-kind", "gate6-database", "gate6-not-read-only",
        "authorised-final-census", "authorised-inputs", "authorised-result", "authorised-fault-members", "authorised-fault-events", "authorised-fault2",
        "authorised-no-series",
    ];

    [Theory]
    [MemberData(nameof(RehearsalBindingMutations))]
    public void F22_the_rehearsal_final_census_and_gate6_result_must_equal_the_authorised_values(string mutation)
    {
        var (summary, final, gate6) = mutation switch
        {
            "final-census" => RehearsalEvidence(final: f => f["CensusAfterDigest"] = new string('6', 64)),
            "final-not-executed" => RehearsalEvidence(final: f => f["Outcome"] = "Failed"),
            "final-recovery" => RehearsalEvidence(final: f => f["RecoveryRequired"] = true),
            "final-other-member" => RehearsalEvidence(final: f => f["Member"] = "QUMU.US"),
            "final-other-rehearsal" => RehearsalEvidence(final: f => f["AuthorizationDigest"] = new string('5', 64)),
            "gate6-inputs" => RehearsalEvidence(gate6: g => g["InputsDigest"] = new string('6', 64)),
            "gate6-result" => RehearsalEvidence(gate6: g => g["ResultDigest"] = new string('6', 64)),
            "gate6-fault-members" => RehearsalEvidence(counts: c => c["Fault members"] = 12),
            "gate6-fault-events" => RehearsalEvidence(counts: c => c["Fault events"] = 13),
            "gate6-fault2" => RehearsalEvidence(counts: c => c["Fault[2] coverage events recorded"] = 9),
            "gate6-no-series" => RehearsalEvidence(counts: c => c["no-series members"] = 2),
            "gate6-silent" => RehearsalEvidence(counts: c => c["Silent refusals"] = 1),
            "gate6-kind" => RehearsalEvidence(gate6: g => g["ResultKind"] = "gate6-sealed-historical"),
            "gate6-database" => RehearsalEvidence(gate6: g => g["Source"] = new Dictionary<string, object?> { ["Database"] = "ai_investment", ["ReadOnlySessionVerified"] = true }),
            "gate6-not-read-only" => RehearsalEvidence(gate6: g => g["Source"] = new Dictionary<string, object?> { ["Database"] = RehearsalDatabase, ["ReadOnlySessionVerified"] = false }),
            _ => RehearsalEvidence(),
        };

        var authorization = BoundTo(summary);
        var expected = authorization.RehearsalGate6!;

        authorization = mutation switch
        {
            "authorised-final-census" => authorization with { RehearsalFinalCensusDigest = new string('6', 64) },
            "authorised-inputs" => authorization with { RehearsalGate6 = expected with { InputsDigest = new string('6', 64) } },
            "authorised-result" => authorization with { RehearsalGate6 = expected with { ResultDigest = new string('6', 64) } },
            "authorised-fault-members" => authorization with { RehearsalGate6 = expected with { FaultMembers = 10 } },
            "authorised-fault-events" => authorization with { RehearsalGate6 = expected with { FaultEvents = 11 } },
            "authorised-fault2" => authorization with { RehearsalGate6 = expected with { Fault2Count = 11 } },
            "authorised-no-series" => authorization with { RehearsalGate6 = expected with { NoSeriesCount = 0 } },
            _ => authorization,
        };

        var failures = ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, gate6);

        Assert.NotEmpty(failures);
        Assert.All(failures, f => Assert.StartsWith("rehearsal-evidence-mismatch: ", f, StringComparison.Ordinal));
    }

    [Fact]
    public void F22_the_historical_F818_rehearsal_evidence_stays_readable_but_cannot_satisfy_a_replay_authorization_at_2()
    {
        const string Digest = "dabd0a10856d974ec1b0d3e9d15dc2772e9f74922114e0bb08ca34601007bddd";
        var directory = Universe.RepositoryPath("tools", "replay-six", "evidence", Digest);
        var summary = File.ReadAllBytes(Path.Combine(directory, "replay-run-summary.json"));
        var final = File.ReadAllBytes(Path.Combine(directory, "06-shpw-us.replay-evidence.json"));

        // Byte-identical to what F8.19/F8.20 recorded; readable as historical evidence.
        Assert.Equal("20dca6ee826999efa9129ec44532e75963b5ec1856832220987e3d834dac3c04", ReplayDigests.Sha256(summary));
        Assert.Equal("5956d361144f7ac40b07affa2fe8f2d507cd7f17a388ddc889b682787c2d6c99", ReplayDigests.Sha256(final));
        using (var parsed = JsonDocument.Parse(summary))
        {
            Assert.Equal("rehearsal", parsed.RootElement.GetProperty("Phase").GetString());
            Assert.Equal("7eba4bde9248ede0b190e766ba31ac09539695d6", parsed.RootElement.GetProperty("ToolCommit").GetString());
            Assert.Equal(ReplaySixMembers.InputSetDigest(), parsed.RootElement.GetProperty("InputSetDigest").GetString());
        }

        Assert.False(File.Exists(Path.Combine(directory, ReplayEvidenceLocation.Gate6EvaluationName)));

        // Even an authorisation that copies every historical value is refused: that rehearsal committed no Gate-6 evaluation.
        var historical = RealAuthorization() with
        {
            ToolCommit = "7eba4bde9248ede0b190e766ba31ac09539695d6",
            RehearsalAuthorizationDigest = Digest,
            RehearsalSummarySha256 = ReplayDigests.Sha256(summary),
            BaselineCensusDigest = "50ed83c3d13952897d246d02dea2bd30ba6ae780ef8f1a068f875492a885bc73",
            RehearsalFinalCensusDigest = "05115e0090c6ece0f3a88a94da2d913c86b3b7b1328acce0f2dcea2aad875279",
        };

        var failures = ReplayEvidenceLocation.VerifyRehearsal(historical, summary, final, null);
        Assert.Equal(new[] { "rehearsal-evidence-mismatch: the post-rehearsal Gate-6 evaluation " + ReplayEvidenceLocation.Gate6EvaluationName + " is not present in the EvidenceCommit" }, failures);

        // Under any other tool commit - which F8.22 creates - the historical summary and record are also refused.
        Assert.True(ReplayEvidenceLocation.VerifyRehearsal(historical with { ToolCommit = ToolCommit }, summary, final, null).Count >= 3);
    }

    // ==== F8.22. schema evolution, EvidenceCommit ======================================================================

    [Fact]
    public void F22_the_schema_is_replay_authorization_at_2_and_an_at_1_document_is_historical_and_refused()
    {
        Assert.Equal("replay-authorization@2", ReplayAuthorizationGuard.Schema);
        Assert.Equal("replay-authorization@1", ReplayAuthorizationGuard.HistoricalSchema);

        // An @1-shaped document: @1 key set, @1 Recovery, no EvidenceCommit.
        var atOne = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d =>
        {
            d["Schema"] = "replay-authorization@1";
            d.Remove("EvidenceCommit");
            d["Recovery"] = new JsonObject { ["PartialFailurePolicy"] = "M", ["BackupSha256"] = new string('d', 64), ["BaselineCensusDigest"] = FakePort.BaselineDigest };
        });

        var (authorization, failures) = Validate(atOne);

        Assert.Null(authorization);
        Assert.Contains(failures, f => f.Contains("replay-authorization@1 is historical", StringComparison.Ordinal));
    }

    public static TheoryData<string> EvidenceCommitDocumentMutations() => ["missing", "null", "upper", "short", "not-hex", "tool-commit", "number"];

    [Theory]
    [MemberData(nameof(EvidenceCommitDocumentMutations))]
    public void F22_a_real_authorisation_binds_an_explicit_well_formed_EvidenceCommit(string mutation)
    {
        var json = AuthorizationDocument(ReplayPhase.Real, RealTarget, d =>
        {
            switch (mutation)
            {
                case "missing": d.Remove("EvidenceCommit"); break;
                case "null": d["EvidenceCommit"] = null; break;
                case "upper": d["EvidenceCommit"] = EvidenceCommit.ToUpperInvariant(); break;
                case "short": d["EvidenceCommit"] = EvidenceCommit[..39]; break;
                case "not-hex": d["EvidenceCommit"] = new string('g', 40); break;
                case "tool-commit": d["EvidenceCommit"] = ToolCommit; break;
                case "number": d["EvidenceCommit"] = 7; break;
                default: throw new InvalidOperationException(mutation);
            }
        });

        var (authorization, failures) = Validate(json, ReplayPhase.Real, RealTarget);

        Assert.Null(authorization);
        Assert.NotEmpty(failures);
    }

    [Fact]
    public void F22_EvidenceCommit_is_part_of_the_digest_and_is_never_taken_from_HEAD()
    {
        var baseline = DigestOf(AuthorizationDocument(ReplayPhase.Real, RealTarget));
        var other = DigestOf(AuthorizationDocument(ReplayPhase.Real, RealTarget, d => d["EvidenceCommit"] = new string('1', 40)));

        Assert.NotEqual(baseline, other);
        Assert.Equal(EvidenceCommit, RealAuthorization().EvidenceCommit);

        // A rehearsal authorisation cannot carry one: its evidence does not exist yet.
        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["EvidenceCommit"] = EvidenceCommit)).Authorization);
    }

    private static ReplayEvidenceCommitFacts GoodEvidenceFacts(byte[] summary, byte[] final, byte[] gate6)
    {
        var directory = "tools/replay-six/evidence/" + new string('b', 64) + "/";

        return new ReplayEvidenceCommitFacts(true, true, true,
            [directory + "started.json", directory + "01-ngm-us.replay-evidence.json", directory + "06-shpw-us.replay-evidence.json", directory + "replay-run-summary.json", directory + ReplayEvidenceLocation.Gate6EvaluationName, "tools/replay-six/evidence/.gitattributes"],
            ["declarations/replay-authorization-2026-10-real.json"],
            summary, final, gate6);
    }

    public static TheoryData<string> EvidenceCommitFactMutations() =>
    [
        "not-exists", "not-descended-from-tool", "head-not-descended", "range-unreadable", "range-touches-source", "summary-not-in-range", "gate6-not-in-range",
        "evidence-changed-after", "source-changed-after", "after-unreadable", "summary-bytes-changed", "final-missing", "gate6-missing",
    ];

    [Theory]
    [MemberData(nameof(EvidenceCommitFactMutations))]
    public void F22_the_EvidenceCommit_must_exist_descend_from_the_tool_commit_lead_to_HEAD_and_hold_the_unchanged_rehearsal_evidence(string mutation)
    {
        var (summary, final, gate6) = RehearsalEvidence();
        var authorization = BoundTo(summary);
        var good = GoodEvidenceFacts(summary, final, gate6);
        var directory = "tools/replay-six/evidence/" + new string('b', 64) + "/";

        Assert.Empty(ReplayEvidenceCommitGuard.Check(authorization, good));

        var facts = mutation switch
        {
            "not-exists" => good with { EvidenceCommitExists = false },
            "not-descended-from-tool" => good with { ToolCommitIsAncestorOfEvidenceCommit = false },
            "head-not-descended" => good with { EvidenceCommitIsAncestorOfHead = false },
            "range-unreadable" => good with { PathsChangedToolCommitToEvidenceCommit = null },
            "range-touches-source" => good with { PathsChangedToolCommitToEvidenceCommit = [.. good.PathsChangedToolCommitToEvidenceCommit!, "tools/replay-six/ReplaySixContract.cs"] },
            "summary-not-in-range" => good with { PathsChangedToolCommitToEvidenceCommit = good.PathsChangedToolCommitToEvidenceCommit!.Where(p => p != directory + "replay-run-summary.json").ToList() },
            "gate6-not-in-range" => good with { PathsChangedToolCommitToEvidenceCommit = good.PathsChangedToolCommitToEvidenceCommit!.Where(p => !p.EndsWith(ReplayEvidenceLocation.Gate6EvaluationName, StringComparison.Ordinal)).ToList() },
            "evidence-changed-after" => good with { PathsChangedEvidenceCommitToHead = [directory + "06-shpw-us.replay-evidence.json"] },
            "source-changed-after" => good with { PathsChangedEvidenceCommitToHead = ["src/AI.Investment.Application/Ingestion/ArchivedPayloadReplayService.cs"] },
            "after-unreadable" => good with { PathsChangedEvidenceCommitToHead = null },
            "summary-bytes-changed" => good with { Summary = [.. summary, (byte)' '] },
            "final-missing" => good with { FinalMemberRecord = null },
            "gate6-missing" => good with { Gate6Evaluation = null },
            _ => throw new InvalidOperationException(mutation),
        };

        var failures = ReplayEvidenceCommitGuard.Check(authorization, facts);

        Assert.NotEmpty(failures);
        Assert.All(failures, f => Assert.True(
            f.StartsWith("evidence-commit-mismatch: ", StringComparison.Ordinal) || f.StartsWith("rehearsal-evidence-mismatch: ", StringComparison.Ordinal), f));

        if (mutation == "evidence-changed-after")
        {
            Assert.Contains(failures, f => f.StartsWith("rehearsal-evidence-mismatch: a commit after EvidenceCommit changed", StringComparison.Ordinal));
        }
    }

    // ==== F8.22/F8.24. backup identity (F8.23 M-2, M-3): the production ReplayBackupFile on real files ====================

    /// <summary>A real, external backup fixture (outside the repository, in the temp directory), removed afterwards.</summary>
    private sealed class BackupFixture : IDisposable
    {
        private readonly List<string> _links = [];

        public BackupFixture()
        {
            Directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aiinv-replay-six-backup-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            Path = System.IO.Path.Combine(Directory, "fixture.pgdump");

            // Just over three 1 MiB buffers, so streaming crosses buffer boundaries.
            var bytes = new byte[(3 << 20) + 17];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)((i * 31) ^ (i >> 9));
            }

            File.WriteAllBytes(Path, bytes);
            Size = bytes.Length;
            Sha256 = ReplayDigests.Sha256(bytes);
        }

        public string Directory { get; }

        public string Path { get; }

        public long Size { get; }

        public string Sha256 { get; }

        public ReplayAuthorization Bind(ReplayAuthorization authorization, string? path = null) =>
            authorization with { BackupPath = path ?? Path, BackupSizeBytes = Size, BackupSha256 = Sha256 };

        /// <summary>A sub-directory acting as a repository that holds a byte-identical copy of the backup.</summary>
        public (string Repository, string Inner) RepositoryWithCopy()
        {
            var repository = System.IO.Path.Combine(Directory, "fake-repository");
            var inner = System.IO.Path.Combine(repository, "artifacts", "ai_investment.pgdump");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(inner)!);
            File.Copy(Path, inner);

            return (repository, inner);
        }

        /// <summary>Creates a junction with cmd's mklink /J (no privilege needed); the test fails if it cannot be created.</summary>
        public string Junction(string name, string target)
        {
            var link = System.IO.Path.Combine(Directory, name);
            Assert.Equal(0, Cmd("mklink", "/J", link, target));
            Assert.True((new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint) != 0, "junction was not created");
            _links.Add(link);

            return link;
        }

        public void Dispose()
        {
            foreach (var link in _links.Where(System.IO.Directory.Exists))
            {
                System.IO.Directory.Delete(link, recursive: false);
            }

            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }

    private static int Cmd(params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, "cmd.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/c");

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }

    private static string RepositoryRoot => Universe.RepositoryPath(".");

    private static IReadOnlyList<string> VerifyBackup(ReplayAuthorization authorization, string? repository = null) =>
        ReplayBackupFile.Verify(authorization, repository ?? RepositoryRoot, hold: false).Failures;

    [Fact]
    public void F22_a_valid_external_backup_verifies_by_exact_path_size_and_streamed_sha256()
    {
        using var backup = new BackupFixture();

        Assert.Empty(VerifyBackup(backup.Bind(Authorization())));
        Assert.Empty(VerifyBackup(backup.Bind(RealAuthorization())));

        var (failures, held) = ReplayBackupFile.Verify(backup.Bind(Authorization()), RepositoryRoot, hold: false);
        Assert.Empty(failures);
        Assert.Null(held);
    }

    public static TheoryData<string> BackupMutations() =>
    [
        "missing", "relative", "dot-dot", "dot-segment", "trailing-separator", "unc", "device", "inside-repository", "repository-root", "wrong-size-larger",
        "wrong-size-smaller", "wrong-sha", "changed-bytes-same-path", "changed-size-same-path", "other-file-same-size", "empty-path", "alternate-data-stream",
        "directory", "missing-parent",
    ];

    [Theory]
    [MemberData(nameof(BackupMutations))]
    public void F22_any_backup_path_size_or_content_other_than_the_authorised_one_is_refused(string mutation)
    {
        using var backup = new BackupFixture();
        var authorization = backup.Bind(Authorization());
        var name = Path.GetFileName(backup.Path);

        switch (mutation)
        {
            case "missing": authorization = authorization with { BackupPath = Path.Combine(backup.Directory, "absent.pgdump") }; break;
            case "relative": authorization = authorization with { BackupPath = name }; break;
            case "dot-dot": authorization = authorization with { BackupPath = backup.Directory + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + Path.GetFileName(backup.Directory) + Path.DirectorySeparatorChar + name }; break;
            case "dot-segment": authorization = authorization with { BackupPath = backup.Directory + Path.DirectorySeparatorChar + "." + Path.DirectorySeparatorChar + name }; break;
            case "trailing-separator": authorization = authorization with { BackupPath = backup.Path + Path.DirectorySeparatorChar }; break;
            case "unc": authorization = authorization with { BackupPath = @"\\backup-server\share\" + name }; break;
            case "device": authorization = authorization with { BackupPath = @"\\?\" + backup.Path }; break;
            case "inside-repository": authorization = authorization with { BackupPath = Path.GetFullPath(Universe.RepositoryPath("artifacts", "ai_investment.pgdump")) }; break;
            case "repository-root": authorization = authorization with { BackupPath = Path.GetFullPath(RepositoryRoot).TrimEnd(Path.DirectorySeparatorChar) }; break;
            case "wrong-size-larger": authorization = authorization with { BackupSizeBytes = backup.Size + 1 }; break;
            case "wrong-size-smaller": authorization = authorization with { BackupSizeBytes = backup.Size - 1 }; break;
            case "wrong-sha": authorization = authorization with { BackupSha256 = new string('0', 64) }; break;
            case "changed-bytes-same-path":
                using (var stream = new FileStream(backup.Path, FileMode.Open, FileAccess.ReadWrite))
                {
                    stream.Position = (2 << 20) + 5;
                    var b = stream.ReadByte();
                    stream.Position = (2 << 20) + 5;
                    stream.WriteByte((byte)(b ^ 0x01));
                }

                break;
            case "changed-size-same-path":
                using (var stream = new FileStream(backup.Path, FileMode.Append, FileAccess.Write))
                {
                    stream.WriteByte(0x2A);
                }

                break;
            case "other-file-same-size":
                var copy = Path.Combine(backup.Directory, "copy.pgdump");
                File.WriteAllBytes(copy, new byte[backup.Size]);
                authorization = authorization with { BackupPath = copy };
                break;
            case "empty-path": authorization = authorization with { BackupPath = "" }; break;
            case "alternate-data-stream":
                File.WriteAllBytes(backup.Path + ":alternate", File.ReadAllBytes(backup.Path));
                authorization = authorization with { BackupPath = backup.Path + ":alternate" };
                break;
            case "directory":
                var directory = Path.Combine(backup.Directory, "directory.pgdump");
                Directory.CreateDirectory(directory);
                authorization = authorization with { BackupPath = directory };
                break;
            case "missing-parent": authorization = authorization with { BackupPath = Path.Combine(backup.Directory, "no-such-dir", name) }; break;
            default: throw new InvalidOperationException(mutation);
        }

        var failures = VerifyBackup(authorization);

        Assert.Single(failures);
        var expectedCode = mutation switch
        {
            "missing" or "missing-parent" => "backup-missing: ",
            "wrong-size-larger" or "wrong-size-smaller" or "changed-size-same-path" => "backup-size-mismatch: ",
            "wrong-sha" or "changed-bytes-same-path" or "other-file-same-size" => "backup-hash-mismatch: ",
            _ => "backup-path-refused: ",
        };
        Assert.StartsWith(expectedCode, failures[0], StringComparison.Ordinal);

        if (mutation is "inside-repository" or "repository-root")
        {
            Assert.Contains("inside the repository", failures[0], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void F24_a_junction_outside_the_repository_that_reaches_into_it_is_refused()
    {
        // F8.23 M-2 reproduction: the path is canonical and lexically outside the repository, but a junction reaches inside.
        using var backup = new BackupFixture();
        var (repository, inner) = backup.RepositoryWithCopy();
        var junction = backup.Junction("junction-outside", Path.GetDirectoryName(inner)!);
        var aliased = Path.Combine(junction, Path.GetFileName(inner));

        Assert.True(File.Exists(aliased));
        Assert.Equal(aliased, Path.GetFullPath(aliased));
        Assert.False(aliased.StartsWith(repository, StringComparison.OrdinalIgnoreCase));

        var failures = VerifyBackup(backup.Bind(Authorization(), aliased), repository);

        Assert.Equal("backup-path-refused: a reparse point (junction, symbolic link or mount point) is in the backup path: " + junction, Assert.Single(failures));

        // The same bytes at their real, inside path are refused as inside the repository.
        Assert.Contains("inside the repository", Assert.Single(VerifyBackup(backup.Bind(Authorization(), inner), repository)), StringComparison.Ordinal);
    }

    [Fact]
    public void F24_a_repository_reached_through_a_junction_still_contains_its_real_files()
    {
        using var backup = new BackupFixture();
        var (repository, inner) = backup.RepositoryWithCopy();
        var repositoryAlias = backup.Junction("repository-alias", repository);

        // The operator names the repository by its alias; the backup names the real path inside it.
        var failures = VerifyBackup(backup.Bind(Authorization(), inner), repositoryAlias);

        Assert.Contains("inside the repository", Assert.Single(failures), StringComparison.Ordinal);
    }

    [Fact]
    public void F24_a_backup_path_that_is_itself_a_reparse_point_is_refused()
    {
        using var backup = new BackupFixture();
        var target = Path.Combine(backup.Directory, "target-directory");
        Directory.CreateDirectory(target);
        var junction = backup.Junction("backup-is-a-junction.pgdump", target);

        var failures = VerifyBackup(backup.Bind(Authorization(), junction));

        Assert.StartsWith("backup-path-refused: a reparse point", Assert.Single(failures), StringComparison.Ordinal);
    }

    [SkippableFact]
    public void F24_a_symbolic_link_to_a_file_inside_the_repository_is_refused_where_symbolic_links_can_be_created()
    {
        using var backup = new BackupFixture();
        var (repository, inner) = backup.RepositoryWithCopy();
        var link = Path.Combine(backup.Directory, "symlink.pgdump");

        try
        {
            File.CreateSymbolicLink(link, inner);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Skip.If(true, "This Windows session may not create symbolic links (privilege SeCreateSymbolicLinkPrivilege or developer mode absent): " + exception.GetType().Name);
        }

        try
        {
            var failures = VerifyBackup(backup.Bind(Authorization(), link), repository);

            Assert.StartsWith("backup-path-refused: a reparse point", Assert.Single(failures), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(link);
        }
    }

    [SkippableFact]
    public void F24_a_drive_letter_alias_without_any_reparse_point_is_refused_by_the_handle_final_path()
    {
        // subst maps a drive letter onto a directory: no path component is a reparse point, so only the opened handle's final
        // path reveals that the authorised path is an alias.
        using var backup = new BackupFixture();
        var letter = "PQRSTUVWXYZ".Select(c => c + ":").FirstOrDefault(d => !DriveInfo.GetDrives().Any(x => x.Name.StartsWith(d, StringComparison.OrdinalIgnoreCase)));
        Skip.If(letter is null, "no free drive letter for a subst alias");
        Skip.If(Cmd("subst", letter!, backup.Directory) != 0, "subst could not map " + letter + " in this session");

        try
        {
            var aliased = letter + @"\" + Path.GetFileName(backup.Path);
            Assert.True(File.Exists(aliased));

            var failures = VerifyBackup(backup.Bind(Authorization(), aliased));

            Assert.Equal("backup-path-refused: the opened backup resolves to " + backup.Path + ", not the authorised path " + aliased, Assert.Single(failures));
        }
        finally
        {
            Cmd("subst", letter!, "/d");
        }
    }

    [Fact]
    public void F24_a_hard_linked_backup_is_refused_because_external_ownership_cannot_be_proven()
    {
        using var backup = new BackupFixture();
        var (repository, inner) = backup.RepositoryWithCopy();
        var hardLink = Path.Combine(backup.Directory, "hard-link.pgdump");

        Assert.Equal(0, Cmd("mklink", "/H", hardLink, inner));

        var viaLink = VerifyBackup(backup.Bind(Authorization(), hardLink), repository);
        Assert.Equal("backup-path-refused: the backup has 2 hard links; its external ownership cannot be proven", Assert.Single(viaLink));

        // The same refusal when the external original itself has gained a second name.
        var secondName = Path.Combine(backup.Directory, "second-name.pgdump");
        Assert.Equal(0, Cmd("mklink", "/H", secondName, backup.Path));
        Assert.Contains("hard links", Assert.Single(VerifyBackup(backup.Bind(Authorization()))), StringComparison.Ordinal);
    }

    [Fact]
    public void F24_a_held_backup_cannot_be_written_renamed_or_deleted_until_released()
    {
        using var backup = new BackupFixture();

        var (failures, held) = ReplayBackupFile.Verify(backup.Bind(Authorization()), RepositoryRoot, hold: true);

        Assert.Empty(failures);
        Assert.NotNull(held);

        using (held)
        {
            Assert.ThrowsAny<IOException>(() => new FileStream(backup.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
            Assert.ThrowsAny<IOException>(() => File.Move(backup.Path, backup.Path + ".moved"));
            Assert.ThrowsAny<IOException>(() => File.Delete(backup.Path));
        }

        using (new FileStream(backup.Path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
        }

        // A failed verification never holds anything.
        var (refused, notHeld) = ReplayBackupFile.Verify(backup.Bind(Authorization()) with { BackupSha256 = new string('0', 64) }, RepositoryRoot, hold: true);
        Assert.NotEmpty(refused);
        Assert.Null(notHeld);
    }

    [Fact]
    public void F24_an_unopenable_backup_is_a_refusal_not_an_exception()
    {
        using var backup = new BackupFixture();

        using (new FileStream(backup.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failures = VerifyBackup(backup.Bind(Authorization()));

            Assert.StartsWith("backup-missing: the authorised backup cannot be opened for verification (IOException)", Assert.Single(failures), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void F22_the_backup_is_hashed_in_bounded_chunks_and_never_read_whole()
    {
        using var backup = new BackupFixture();
        using var counting = new ChunkRecordingStream(File.ReadAllBytes(backup.Path));

        Assert.Empty(ReplayBackupGuard.VerifyStream(backup.Bind(Authorization()), counting));
        Assert.True(counting.Reads >= 4);
        Assert.True(counting.LargestRequest <= 1 << 20);
    }

    /// <summary>A non-seekable stream recording how much the guard asks for at once.</summary>
    private sealed class ChunkRecordingStream(byte[] bytes) : Stream
    {
        private int _position;

        public int Reads { get; private set; }

        public int LargestRequest { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            LargestRequest = Math.Max(LargestRequest, count);
            var n = Math.Min(count, bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, n);
            _position += n;

            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void F22_the_document_refuses_a_relative_ambiguous_or_sizeless_backup_binding_before_any_file_is_touched()
    {
        foreach (var path in new[] { "ai_investment.pgdump", @"backups\ai_investment.pgdump", Path.Combine(Path.GetTempPath(), "x", "..", "y.pgdump"), @"\\server\share\b.pgdump", Path.Combine(Path.GetTempPath(), "b.pgdump:stream"), "" })
        {
            Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Recovery"]!["BackupPath"] = path)).Authorization);
        }

        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Recovery"]!["BackupSizeBytes"] = -1)).Authorization);
        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Recovery"]!.AsObject().Remove("BackupSizeBytes"))).Authorization);
        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Recovery"]!.AsObject().Remove("BackupPath"))).Authorization);
        Assert.Null(Validate(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d => d["Recovery"]!["AlternateBackupPath"] = SyntheticBackupPath)).Authorization);
    }

    // ==== F8.22. rows, capture, stop conditions =========================================================================

    [Fact]
    public void F22_the_pinned_rows_are_raw_minus_rejected_equals_written_and_raw_rows_are_measured_from_the_durable_payloads()
    {
        var ordered = ReplaySixMembers.Ordered();

        Assert.Equal(3866, ReplaySixMembers.TotalRawRows);
        Assert.Equal(34, ReplaySixMembers.TotalRejectedRows);
        Assert.Equal(3832, ReplaySixMembers.TotalExpectedObservations);
        Assert.All(ordered, m => Assert.Equal(m.ExpectedObservations, m.RawRows - m.ExpectedRejectedRows));

        foreach (var member in ordered)
        {
            var (payload, sidecar) = DurableBytes(member);
            Assert.Equal(member.RawRows, ReplayInputVerification.RawRowCount(payload));
            Assert.Empty(ReplayInputVerification.Verify(member, payload, sidecar));
            Assert.Contains(ReplayInputVerification.Verify(member with { RawRows = member.RawRows + 1 }, payload, sidecar), f => f.Contains("raw rows", StringComparison.Ordinal));
        }

        // A normaliser that loses a row silently is refused even when the admitted count is right.
        var shpw = Member("SHPW.US");
        var (verdict, failures) = ReplayPreconditions.Evaluate(shpw, ReadyFacts(shpw), ReadyProbe(shpw) with { Rejected = shpw.ExpectedRejectedRows - 1 });
        Assert.Equal(ReplayPreconditionVerdict.Refused, verdict);
        Assert.Contains(failures, f => f.Contains("raw rows", StringComparison.Ordinal));
    }

    public static TheoryData<string> RowMutations() =>
    [
        "raw", "rejected", "written", "consistent-but-not-pinned", "total-raw", "total-rejected", "total-written", "totals-consistent-but-not-sums", "missing-raw", "duplicate-member",
    ];

    [Theory]
    [MemberData(nameof(RowMutations))]
    public void F22_member_and_total_raw_rejected_and_written_rows_must_be_arithmetically_exact(string mutation)
    {
        var json = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d =>
        {
            var member = d["Members"]![2]!.AsObject();
            var deltas = d["Deltas"]!.AsObject();

            switch (mutation)
            {
                case "raw": member["RawRows"] = 904; break;
                case "rejected": member["RejectedRows"] = 4; break;
                case "written": member["ExpectedWrittenRows"] = 899; break;
                case "consistent-but-not-pinned": member["RawRows"] = 904; member["ExpectedWrittenRows"] = 901; deltas["TotalRawRows"] = 3867; deltas["TotalExpectedWrittenRows"] = 3833; break;
                case "total-raw": deltas["TotalRawRows"] = 3867; break;
                case "total-rejected": deltas["TotalRejectedRows"] = 35; break;
                case "total-written": deltas["TotalExpectedWrittenRows"] = 3798; break;
                case "totals-consistent-but-not-sums": deltas["TotalRawRows"] = 3832; deltas["TotalExpectedWrittenRows"] = 3798; break;
                case "missing-raw": member.Remove("RawRows"); break;
                case "duplicate-member": d["Members"]![3] = JsonNode.Parse(d["Members"]![2]!.ToJsonString()); break;
                default: throw new InvalidOperationException(mutation);
            }
        });

        var (authorization, failures) = Validate(json);

        Assert.Null(authorization);

        if (mutation is not "consistent-but-not-pinned")
        {
            Assert.Contains(failures, f => f.StartsWith("unexpected-observation-delta: ", StringComparison.Ordinal) || f.StartsWith("previous-member-replay: ", StringComparison.Ordinal));
        }
        else
        {
            // Arithmetic alone is not enough: the pinned values are still bound exactly.
            Assert.Contains(failures, f => f.Contains("clause Members is not exactly", StringComparison.Ordinal));
        }
    }

    public static TheoryData<string> CaptureMutations() =>
        ["missing-field", "duplicate-field", "unknown-field-instead", "two-evaluations", "zero-evaluations", "kind", "result-pre-authorized", "no-evaluation", "count-text"];

    [Theory]
    [MemberData(nameof(CaptureMutations))]
    public void F22_exactly_one_post_replay_evaluation_with_every_required_capture_field_and_no_pre_authorised_result(string mutation)
    {
        var json = AuthorizationDocument(ReplayPhase.Real, RealTarget, d =>
        {
            var evaluation = d["PostReplayEvaluation"]!.AsObject();
            var capture = evaluation["RequiredCapture"]!.AsArray();

            switch (mutation)
            {
                case "missing-field": capture.RemoveAt(capture.Count - 1); break;
                case "duplicate-field": capture.Add("InputsDigest"); break;
                case "unknown-field-instead": capture[0] = "SomethingElse"; break;
                case "two-evaluations": evaluation["Count"] = 2; break;
                case "zero-evaluations": evaluation["Count"] = 0; break;
                case "kind": evaluation["Kind"] = "gate6-sealed-historical"; break;
                case "result-pre-authorized": evaluation["ExpectedProductionResultPreAuthorized"] = true; break;
                case "no-evaluation": d.Remove("PostReplayEvaluation"); break;
                case "count-text": evaluation["Count"] = "1"; break;
                default: throw new InvalidOperationException(mutation);
            }
        });

        var (authorization, failures) = Validate(json, ReplayPhase.Real, RealTarget);

        Assert.Null(authorization);
        Assert.Equal(RequiredCaptureFields, ReplayAuthorizationGuard.RequiredCapture);

        // Each dedicated check fires on its own, not only through the exact-clause comparison.
        var expected = mutation switch
        {
            "missing-field" or "unknown-field-instead" => "missing-evidence: required post-replay capture field",
            "duplicate-field" => "capture field is listed more than once",
            "two-evaluations" or "zero-evaluations" or "count-text" => "exactly one post-replay evaluation is required",
            "kind" => "evaluation kind must be",
            "result-pre-authorized" => "cannot be pre-authorised",
            "no-evaluation" => "PostReplayEvaluation is missing",
            _ => throw new InvalidOperationException(mutation),
        };
        Assert.Contains(failures, f => f.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void F22_each_row_arithmetic_rule_fires_on_its_own()
    {
        static IReadOnlyList<string> Check(Action<JsonObject> change)
        {
            var document = JsonNode.Parse(AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget))!.AsObject();
            change(document);
            using var parsed = JsonDocument.Parse(document.ToJsonString());

            return ReplayAuthorizationGuard.RowArithmetic(parsed.RootElement);
        }

        Assert.Empty(Check(_ => { }));

        // A member whose own arithmetic is broken while every total still equals the member sums.
        var member = Check(d => { d["Members"]![2]!["RawRows"] = 904; d["Deltas"]!["TotalRawRows"] = 3868; d["Deltas"]!["TotalExpectedWrittenRows"] = 3833; d["Members"]![0]!["ExpectedWrittenRows"] = 654; d["Members"]![0]!["RawRows"] = 655; });
        Assert.Contains(member, f => f.Contains("member LGIQ.US RawRows - RejectedRows is not ExpectedWrittenRows", StringComparison.Ordinal));

        // Totals that are internally consistent but are not the member sums.
        var sums = Check(d => { d["Deltas"]!["TotalRawRows"] = 3900; d["Deltas"]!["TotalExpectedWrittenRows"] = 3866; });
        Assert.Equal(SumsFailure, sums);

        // Totals whose own arithmetic is broken.
        var totals = Check(d => { d["Members"]![0]!["RawRows"] = 655; d["Members"]![0]!["RejectedRows"] = 2; d["Deltas"]!["TotalRawRows"] = 3867; d["Deltas"]!["TotalRejectedRows"] = 35; d["Deltas"]!["TotalExpectedWrittenRows"] = 3833; });
        Assert.Contains(totals, f => f.Contains("TotalRawRows - TotalRejectedRows is not TotalExpectedWrittenRows", StringComparison.Ordinal));

        Assert.Contains(Check(d => d["Members"]![3] = JsonNode.Parse(d["Members"]![2]!.ToJsonString())), f => f.StartsWith("previous-member-replay: ", StringComparison.Ordinal));
    }

    [Fact]
    public void F22_the_stop_condition_vocabulary_holds_every_mandatory_condition_and_classifies_network_as_external()
    {
        string[] mandatory =
        [
            "source-census-mismatch", "backup-missing", "backup-size-mismatch", "backup-hash-mismatch", "rehearsal-evidence-mismatch", "tool-commit-mismatch",
            "evidence-commit-mismatch", "dirty-binary", "dirty-working-tree", "target-mismatch", "server-mismatch", "user-mismatch", "search-path-mismatch",
            "kill-switch-engaged", "provider-enabled", "acquisition-enabled", "unexpected-table-delta", "unexpected-observation-delta",
            "unexpected-processed-action-delta", "unexpected-action-execution-delta", "unexpected-audit-delta", "post-write-invariant-failure", "missing-evidence",
            "duplicate-authorization", "previous-member-replay", "claimed-key-zero-observations", "recovery-required",
        ];

        Assert.All(mandatory, c => Assert.Contains(c, ReplayStopConditions.ToolEnforced));
        Assert.Equal(ExternalStops, ReplayStopConditions.ExternallyEnforced);
        Assert.Empty(ReplayStopConditions.ToolEnforced.Intersect(ReplayStopConditions.ExternallyEnforced));
        Assert.Equal(ReplayStopConditions.ToolEnforced.Order(StringComparer.Ordinal), ReplayStopConditions.ToolEnforced);
        Assert.Equal(ReplayStopConditions.ToolEnforced.Count, ReplayStopConditions.ToolEnforced.Distinct().Count());
    }

    public static TheoryData<string> StopMutations() =>
        ["missing", "duplicate", "unknown", "network-as-tool", "tool-as-external", "string-instead", "extra-class", "empty-external"];

    [Theory]
    [MemberData(nameof(StopMutations))]
    public void F22_the_stop_conditions_must_be_the_exact_vocabulary_each_once_in_its_enforcement_class(string mutation)
    {
        var json = AuthorizationDocument(ReplayPhase.Rehearsal, RehearsalTarget, d =>
        {
            var stops = d["StopConditions"]!.AsObject();
            var tool = stops["ToolEnforced"]!.AsArray();
            var external = stops["ExternallyEnforced"]!.AsArray();

            switch (mutation)
            {
                case "missing": tool.RemoveAt(tool.Count - 1); break;
                case "duplicate": tool.Add("backup-hash-mismatch"); break;
                case "unknown": tool.Add("retry-once"); break;
                case "network-as-tool": external.RemoveAt(0); tool.Add("unexpected-network-activity"); break;
                case "tool-as-external": tool.RemoveAt(0); external.Add("acquisition-enabled"); break;
                case "string-instead": d["StopConditions"] = "F8.13 D7 stop conditions 1-25"; break;
                case "extra-class": stops["Advisory"] = new JsonArray(); break;
                case "empty-external": external.RemoveAt(0); break;
                default: throw new InvalidOperationException(mutation);
            }
        });

        var (authorization, failures) = Validate(json);

        Assert.Null(authorization);

        var expected = mutation switch
        {
            "missing" or "empty-external" => "is missing",
            "duplicate" => "more than once",
            "unknown" => "not in the contract vocabulary",
            "network-as-tool" or "tool-as-external" => "wrong enforcement class",
            _ => "StopConditions",
        };
        Assert.Contains(failures, f => f.Contains(expected, StringComparison.Ordinal));
    }

    // ==== F8.22. canonical digest and single use =========================================================================

    [Fact]
    public void F22_the_digest_ignores_order_and_whitespace_but_changes_with_every_bound_value()
    {
        var json = AuthorizationDocument(ReplayPhase.Real, RealTarget);
        var digest = DigestOf(json);

        static JsonNode Reverse(JsonNode node) => node switch
        {
            JsonObject o => new JsonObject(o.Reverse().Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value is null ? null : Reverse(kv.Value)))),
            JsonArray a => new JsonArray(a.Select(n => n is null ? null : Reverse(n)).ToArray()),
            _ => JsonNode.Parse(node.ToJsonString())!,
        };

        Assert.Equal(digest, DigestOf(Reverse(JsonNode.Parse(json)!).ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        Assert.Equal(digest, DigestOf("\n\t " + JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + " \r\n"));

        // Every leaf other than the digest itself, changed on its own, changes the digest.
        var leaves = new List<string>();
        void Walk(JsonNode? node, string path)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, value) in o)
                    {
                        Walk(value, path + "/" + key);
                    }

                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        Walk(a[i], path + "/" + i.ToString(CultureInfo.InvariantCulture));
                    }

                    break;
                default:
                    leaves.Add(path);
                    break;
            }
        }

        Walk(JsonNode.Parse(json), string.Empty);
        leaves.Remove("/AuthorizationDigest");
        Assert.True(leaves.Count > 150);

        foreach (var leaf in leaves)
        {
            var changed = JsonNode.Parse(json)!;
            var segments = leaf.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var parent = segments[..^1].Aggregate(changed, (n, s) => n is JsonArray arr ? arr[int.Parse(s, CultureInfo.InvariantCulture)]! : n[s]!);
            var last = segments[^1];
            var current = parent is JsonArray pa ? pa[int.Parse(last, CultureInfo.InvariantCulture)] : parent[last];
            JsonNode? replacement = current is null ? JsonValue.Create("x") : current.GetValueKind() switch
            {
                JsonValueKind.String => JsonValue.Create(current.GetValue<string>() + "x"),
                JsonValueKind.Number => JsonValue.Create(current.GetValue<decimal>() + 1),
                JsonValueKind.True => JsonValue.Create(false),
                JsonValueKind.False => JsonValue.Create(true),
                _ => JsonValue.Create("x"),
            };

            if (parent is JsonArray target)
            {
                target[int.Parse(last, CultureInfo.InvariantCulture)] = replacement;
            }
            else
            {
                parent[last] = replacement;
            }

            Assert.True(digest != DigestOf(changed.ToJsonString()), "changing " + leaf + " did not change the digest");
        }

        Assert.Throws<JsonException>(() => DigestOf(json.Insert(1, "\"Issuer\":\"x\",")));
    }

    [Fact]
    public void F22_a_copied_or_reformatted_real_authorisation_is_the_same_single_use_digest_and_id()
    {
        var json = AuthorizationDocument(ReplayPhase.Real, RealTarget);
        var copy = JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var digest = DigestOf(json);

        Assert.Equal(digest, DigestOf(copy));
        Assert.Equal(digest, Validate(copy, ReplayPhase.Real, RealTarget).Authorization!.AuthorizationDigest);

        (string, string?)[] consumed = [(digest, "replay-gate6-six-test")];
        Assert.Contains(ReplayEvidenceLocation.CheckUnconsumed(consumed, DigestOf(copy), "replay-gate6-six-test"), f => f.StartsWith("duplicate-authorization: ", StringComparison.Ordinal));
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(new string('e', 64), "replay-gate6-six-test")], digest, "replay-gate6-six-test"));
        Assert.NotEmpty(ReplayEvidenceLocation.CheckUnconsumed([(digest, "another-id")], digest, "a-new-id"));
        Assert.Empty(ReplayEvidenceLocation.CheckUnconsumed([(new string('e', 64), "another-id")], digest, "a-new-id"));
    }

    // ==== F8.22. pre-consumption ordering ================================================================================

    [Fact]
    public async Task F22_a_backup_or_evidence_failure_stops_before_consumption_idempotency_action_and_observation_writes()
    {
        var port = new FakePort { PreconsumptionFailures = InjectedBackupFailure };

        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.False(result.StartMarkerWritten);
        Assert.Equal("NGM.US", result.StoppedAt);
        Assert.Equal(InjectedBackupFailure, result.Failures);
        Assert.Equal(0, port.Markers);
        Assert.Empty(port.Invoked);
        Assert.Empty(port.Evidence);
        Assert.Equal(PreconsumptionOnly, port.Events);
        Assert.Equal("STOP before any write. The authorisation is not consumed.", result.RequiredAction(new string('d', 64)));
    }

    [Fact]
    public async Task F22_the_pre_consumption_verification_runs_once_immediately_before_the_start_marker_and_the_first_write()
    {
        var port = new FakePort();

        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.True(result.CompletedAllSix);
        Assert.Equal(ConsumptionThenWrites, port.Events);
    }

    [Fact]
    public void F22_the_executable_verifies_backup_and_evidence_before_the_lock_and_any_connection_and_reads_evidence_from_the_commit()
    {
        var program = File.ReadAllText(Universe.RepositoryPath("tools", "replay-six", "Program.cs"));
        var contract = File.ReadAllText(Universe.RepositoryPath("tools", "replay-six", "ReplaySixContract.cs"));

        int At(string text, string marker)
        {
            var index = text.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(index >= 0, "marker not found: " + marker);

            return index;
        }

        // Executable order: validate -> revision -> single use -> backup + evidence -> providers -> lock -> sessions -> runner.
        Assert.True(At(program, "ReplayAuthorizationGuard.Validate(") < At(program, "ReplayRevisionGuard.Check("));
        Assert.True(At(program, "ReplayRevisionGuard.Check(") < At(program, "ReplayEvidenceLocation.CheckUnconsumed("));
        Assert.True(At(program, "ReplayEvidenceLocation.CheckUnconsumed(") < At(program, "refusals.AddRange(VerifyPreconsumption(preconsumption));"));
        Assert.True(At(program, "refusals.AddRange(VerifyPreconsumption(preconsumption));") < At(program, "BuildProvider(repository, archiveRoot, target.ConnectionFor(readOnly: false))"));
        Assert.True(At(program, "refusals.AddRange(VerifyPreconsumption(preconsumption));") < At(program, "new FileStream(LockPath, FileMode.CreateNew"));
        Assert.True(At(program, "new FileStream(LockPath, FileMode.CreateNew") < At(program, "ObserveSessionAsync(readProvider)"));
        Assert.True(At(program, "ObserveSessionAsync(readProvider)") < At(program, "ReplaySixRunner.RunAsync(port, authorization)"));
        // Supplementary only: the behaviour itself is exercised by the F8.24 ReplayGit, ReplayBackupFile and ReplayPreconsumption tests.
        Assert.Contains("ReplayGit.RevisionFacts(", program, StringComparison.Ordinal);
        Assert.Contains("new ReplayPreconsumption(repository, authorization)", program, StringComparison.Ordinal);
        Assert.Contains("_preconsumption.Verify(holdBackup: true)", program, StringComparison.Ordinal);
        Assert.DoesNotContain("\"--name-only\"", program, StringComparison.Ordinal);
        Assert.DoesNotContain("new ProcessStartInfo(\"git\")", program, StringComparison.Ordinal);
        Assert.DoesNotContain("File.ReadAllBytesAsync(summaryPath)", program, StringComparison.Ordinal);

        // Runner order: census continuity -> pre-consumption verification -> start marker -> the one write.
        Assert.True(At(contract, "port.VerifyBeforeConsumptionAsync()") < At(contract, "await port.WriteStartMarkerAsync()"));
        Assert.True(At(contract, "await port.WriteStartMarkerAsync()") < At(contract, "invocation = await port.InvokeAsync(member)"));
    }

    // ==== F8.24. host adapters: git (F8.23 M-1, M-3) - the production ReplayGit against temporary repositories =============

    /// <summary>
    /// A temporary git repository. Setup commands (init, add, mv, rm, commit, tag) run through the same production process runner;
    /// every assertion is about the production facts and guards, never a reimplementation of them.
    /// </summary>
    private sealed class TempGitRepository : IDisposable
    {
        public TempGitRepository()
        {
            // Checked before anything is created, so a missing git leaves no temporary directory behind.
            Assert.True(ReplayGit.Run(Path.GetTempPath(), ["--version"]).ExitCode == 0, "git must be on PATH for the F8.24 behavioural tests");
            Root = Path.Combine(Path.GetTempPath(), "aiinv-replay-six-git-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Git("init", "-q", "-b", "main");
            Git("config", "user.email", "replay-six-tests@example.invalid");
            Git("config", "user.name", "replay-six tests");
            Git("config", "commit.gpgsign", "false");
            Git("config", "tag.gpgsign", "false");
            Git("config", "core.autocrlf", "false");
        }

        public string Root { get; }

        public void Write(string relative, string content) => WriteBytes(relative, Encoding.UTF8.GetBytes(content));

        public void WriteBytes(string relative, byte[] content)
        {
            var full = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
        }

        public string Commit(string message)
        {
            Git("add", "-A");
            Git("commit", "-q", "--no-verify", "-m", message);

            return Text("rev-parse", "HEAD").Trim();
        }

        /// <summary>git mv, creating the destination's parent first (git mv does not create directories).</summary>
        public void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, to.Replace('/', Path.DirectorySeparatorChar)))!);
            Git("mv", from, to);
        }

        public void Git(params string[] arguments)
        {
            var result = ReplayGit.Run(Root, arguments);
            Assert.True(result.ExitCode == 0, "setup failed: git " + string.Join(' ', arguments) + " exited " + result.ExitCode);
        }

        public string Text(params string[] arguments) => Encoding.UTF8.GetString(ReplayGit.Run(Root, arguments).Stdout);

        public void Dispose()
        {
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.Attributes = FileAttributes.Normal;
            }

            Directory.Delete(Root, recursive: true);
        }
    }

    private const string EvidencePrefix = "tools/replay-six/evidence/";

    /// <summary>The tool commit of a scenario repository: production-like files inside and outside the allowed prefixes.</summary>
    private static string SeedToolCommit(TempGitRepository repository)
    {
        repository.Write("src/AI.Investment.Api/appsettings.Development.json", "{ \"Safety\": { \"Capabilities\": [ { \"Capability\": \"DataIngestion\", \"Enabled\": true } ] } }\n");
        repository.Write("src/other/code.cs", "internal static class Code { }\n");
        repository.Write(EvidencePrefix + "abc/record.json", "{ \"n\": 1 }\n");
        repository.Write(EvidencePrefix + "with space/file name.json", "{ \"n\": 2 }\n");
        repository.Write("docs/with space/a b.txt", "text\n");

        return repository.Commit("tool");
    }

    public static TheoryData<string, bool> RevisionScenarios() => new()
    {
        { "A-modify-evidence", true },
        { "B-add-evidence", true },
        { "C-delete-outside", false },
        { "D-move-outside-into-evidence", false },
        { "E-move-evidence-outside", false },
        { "F-rename-outside-to-outside", false },
        { "G-spaces-modify-evidence", true },
        { "G-spaces-rename-outside", false },
        { "H-unicode-add-evidence", true },
        { "I-move-outside-into-authorization-prefix", false },
        { "J-add-authorization-declaration", true },
    };

    [Theory]
    [MemberData(nameof(RevisionScenarios))]
    public void F24_the_revision_guard_sees_every_touched_path_including_both_sides_of_a_rename(string scenario, bool allowed)
    {
        using var repository = new TempGitRepository();
        var tool = SeedToolCommit(repository);

        switch (scenario)
        {
            case "A-modify-evidence": repository.Write(EvidencePrefix + "abc/record.json", "{ \"n\": 10 }\n"); break;
            case "B-add-evidence": repository.Write(EvidencePrefix + "abc/new.json", "{}\n"); break;
            case "C-delete-outside": repository.Git("rm", "-q", "src/other/code.cs"); break;
            case "D-move-outside-into-evidence": repository.Move("src/AI.Investment.Api/appsettings.Development.json", EvidencePrefix + "appsettings.Development.json"); break;
            case "E-move-evidence-outside": repository.Move(EvidencePrefix + "abc/record.json", "src/other/record.json"); break;
            case "F-rename-outside-to-outside": repository.Move("src/other/code.cs", "src/other/renamed.cs"); break;
            case "G-spaces-modify-evidence": repository.Write(EvidencePrefix + "with space/file name.json", "{ \"n\": 20 }\n"); break;
            case "G-spaces-rename-outside": repository.Move("docs/with space/a b.txt", "docs/with space/c d.txt"); break;
            case "H-unicode-add-evidence": repository.Write(EvidencePrefix + "ünïcødé ✓/π file.json", "{}\n"); break;
            case "I-move-outside-into-authorization-prefix": repository.Move("src/other/code.cs", "declarations/replay-authorization-moved.json"); break;
            case "J-add-authorization-declaration": repository.Write("declarations/replay-authorization-2026-10-real.json", "{}\n"); break;
            default: throw new InvalidOperationException(scenario);
        }

        var head = repository.Commit(scenario);
        var facts = ReplayGit.RevisionFacts(repository.Root, tool, tool, "false", lockPresent: false);
        var failures = ReplayRevisionGuard.Check(facts, tool);
        var changed = ReplayGit.ChangedPaths(repository.Root, tool, head)!;

        Assert.Equal(head, facts.Head);
        Assert.True(facts.ToolCommitIsAncestorOfHead);
        Assert.Equal(string.Empty, facts.PorcelainStatus);
        Assert.Equal(allowed, failures.Count == 0);
        Assert.All(failures, f => Assert.StartsWith("a commit after the authorised tool commit changed ", f, StringComparison.Ordinal));
        Assert.Equal(changed.Select(c => c.Path).ToList(), facts.PathsChangedSinceToolCommit);

        switch (scenario)
        {
            case "D-move-outside-into-evidence":
                Assert.Contains(new ReplayChangedPath('D', "src/AI.Investment.Api/appsettings.Development.json"), changed);
                Assert.Contains(new ReplayChangedPath('A', EvidencePrefix + "appsettings.Development.json"), changed);
                Assert.Contains("a commit after the authorised tool commit changed src/AI.Investment.Api/appsettings.Development.json", failures);
                break;
            case "E-move-evidence-outside":
                Assert.Contains(new ReplayChangedPath('D', EvidencePrefix + "abc/record.json"), changed);
                Assert.Contains(new ReplayChangedPath('A', "src/other/record.json"), changed);
                break;
            case "G-spaces-modify-evidence":
                Assert.Equal(new ReplayChangedPath('M', EvidencePrefix + "with space/file name.json"), Assert.Single(changed));
                break;
            case "G-spaces-rename-outside":
                Assert.Contains(new ReplayChangedPath('D', "docs/with space/a b.txt"), changed);
                Assert.Contains(new ReplayChangedPath('A', "docs/with space/c d.txt"), changed);
                break;
            case "H-unicode-add-evidence":
                Assert.Equal(new ReplayChangedPath('A', EvidencePrefix + "ünïcødé ✓/π file.json"), Assert.Single(changed));
                break;
        }
    }

    [Fact]
    public void F24_the_F823_rename_bypass_is_reproduced_with_name_only_and_closed_by_the_production_diff()
    {
        using var repository = new TempGitRepository();
        var tool = SeedToolCommit(repository);
        repository.Move("src/AI.Investment.Api/appsettings.Development.json", EvidencePrefix + "appsettings.Development.json");
        var head = repository.Commit("move production config into the evidence prefix");

        // The pre-F8.24 form collapses the move into its destination alone - exactly the F8.23 M-1 bypass ...
        var nameOnly = repository.Text("diff", "--name-only", tool, head).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(EvidencePrefix + "appsettings.Development.json", Assert.Single(nameOnly));
        Assert.Empty(ReplayRevisionGuard.Check(new ReplayRevisionFacts(tool, "false", head, string.Empty, true, nameOnly, false), tool));

        // ... while the production diff exposes the deletion, and the guard refuses.
        Assert.Contains("a commit after the authorised tool commit changed src/AI.Investment.Api/appsettings.Development.json",
            ReplayRevisionGuard.Check(ReplayGit.RevisionFacts(repository.Root, tool, tool, "false", false), tool));
        Assert.Contains("--no-renames", ReplayGit.DiffArguments);
        Assert.Contains("-z", ReplayGit.DiffArguments);
    }

    [Fact]
    public void F24_the_name_status_parser_is_NUL_exact_and_refuses_malformed_output()
    {
        var parsed = ReplayGit.ParseNameStatus(Encoding.UTF8.GetBytes(
            "M\0tools/replay-six/evidence/a\nb.json\0R087\0src/x\ty.cs\0tools/replay-six/evidence/x\ty.cs\0D\0docs/ünï ✓ \"q\" ;.txt\0C050\0a b\0c d\0"));

        ReplayChangedPath[] expected =
        [
            new ReplayChangedPath('M', "tools/replay-six/evidence/a\nb.json"),
            new ReplayChangedPath('R', "src/x\ty.cs"),
            new ReplayChangedPath('R', "tools/replay-six/evidence/x\ty.cs"),
            new ReplayChangedPath('D', "docs/ünï ✓ \"q\" ;.txt"),
            new ReplayChangedPath('C', "a b"),
            new ReplayChangedPath('C', "c d"),
        ];

        Assert.Equal(expected, parsed);

        Assert.Empty(ReplayGit.ParseNameStatus([])!);

        foreach (var malformed in new[]
        {
            Encoding.UTF8.GetBytes("M\0no-terminator"),
            Encoding.UTF8.GetBytes("Z\0unknown-status\0"),
            Encoding.UTF8.GetBytes("R100\0only-one-path\0"),
            Encoding.UTF8.GetBytes("M\0\0"),
            Encoding.UTF8.GetBytes("M5x\0bad-score\0"),
            Encoding.UTF8.GetBytes("\0path\0"),
            new byte[] { (byte)'M', 0, 0xFF, 0xFE, 0 },
        })
        {
            Assert.Null(ReplayGit.ParseNameStatus(malformed));
        }
    }

    [Fact]
    public void F24_an_unstartable_git_is_a_refusal_and_never_an_exception()
    {
        using var repository = new TempGitRepository();
        var tool = SeedToolCommit(repository);
        var missingGit = Path.Combine(Path.GetTempPath(), "aiinv-no-such-git-" + Guid.NewGuid().ToString("N") + ".exe");

        Assert.Equal(-1, ReplayGit.Run(repository.Root, ["--version"], missingGit).ExitCode);

        var facts = ReplayGit.RevisionFacts(repository.Root, tool, tool, "false", false, missingGit);
        Assert.Null(facts.Head);
        Assert.Null(facts.PorcelainStatus);
        Assert.Null(facts.PathsChangedSinceToolCommit);
        Assert.False(facts.ToolCommitIsAncestorOfHead);
        Assert.NotEmpty(ReplayRevisionGuard.Check(facts, tool));
    }

    // ==== F8.24. committed rehearsal evidence from the git object database ================================================

    private sealed record EvidenceRepository(TempGitRepository Repository, string Tool, string Evidence, string Directory, byte[] Summary, byte[] Final, byte[] Gate6)
    {
        public ReplayAuthorization Authorization() =>
            RealAuthorization() with { ToolCommit = Tool, EvidenceCommit = Evidence, RehearsalSummarySha256 = ReplayDigests.Sha256(Summary) };
    }

    private static EvidenceRepository CommittedEvidence(TempGitRepository repository, Action<TempGitRepository>? alsoInEvidenceCommit = null)
    {
        var tool = SeedToolCommit(repository);
        var (summary, final, gate6) = RehearsalEvidence(toolCommit: tool);
        var directory = EvidencePrefix + new string('b', 64) + "/";

        repository.WriteBytes(directory + ReplayEvidenceLocation.SummaryName, summary);
        repository.WriteBytes(directory + ReplayEvidenceLocation.FinalMemberRecordName, final);
        repository.WriteBytes(directory + ReplayEvidenceLocation.Gate6EvaluationName, gate6);
        repository.Write(directory + ReplayEvidenceLocation.StartMarkerName, "{\"AuthorizationId\":\"synthetic-rehearsal\"}");
        alsoInEvidenceCommit?.Invoke(repository);

        return new EvidenceRepository(repository, tool, repository.Commit("rehearsal evidence"), directory, summary, final, gate6);
    }

    [Fact]
    public void F24_committed_rehearsal_evidence_is_read_from_the_object_database_bound_to_the_EvidenceCommit()
    {
        using var repository = new TempGitRepository();
        var committed = CommittedEvidence(repository);
        var authorization = committed.Authorization();

        var facts = ReplayGit.EvidenceFacts(repository.Root, authorization);

        Assert.True(facts.EvidenceCommitExists);
        Assert.True(facts.ToolCommitIsAncestorOfEvidenceCommit);
        Assert.True(facts.EvidenceCommitIsAncestorOfHead);
        Assert.Equal(committed.Summary, facts.Summary);
        Assert.Equal(committed.Final, facts.FinalMemberRecord);
        Assert.Equal(committed.Gate6, facts.Gate6Evaluation);
        Assert.Empty(ReplayEvidenceCommitGuard.Check(authorization, facts));

        // A later authorisation declaration is the only change allowed after the EvidenceCommit.
        repository.Write("declarations/replay-authorization-2026-10-real.json", "{}\n");
        repository.Commit("authorisation declaration");
        Assert.Empty(ReplayEvidenceCommitGuard.Check(authorization, ReplayGit.EvidenceFacts(repository.Root, authorization)));

        // An uncommitted working-tree substitution is never read; the dirty tree is refused by the revision guard instead.
        repository.WriteBytes(committed.Directory + ReplayEvidenceLocation.SummaryName, Encoding.UTF8.GetBytes("{\"substituted\":true}"));
        var substituted = ReplayGit.EvidenceFacts(repository.Root, authorization);
        Assert.Equal(committed.Summary, substituted.Summary);
        Assert.Empty(ReplayEvidenceCommitGuard.Check(authorization, substituted));
        Assert.Contains("working tree is not clean", ReplayRevisionGuard.Check(ReplayGit.RevisionFacts(repository.Root, committed.Tool, committed.Tool, "false", false), committed.Tool));

        // Committing a changed summary after the EvidenceCommit is refused.
        repository.Commit("change the rehearsal summary");
        Assert.Contains(ReplayEvidenceCommitGuard.Check(authorization, ReplayGit.EvidenceFacts(repository.Root, authorization)),
            f => f.StartsWith("rehearsal-evidence-mismatch: a commit after EvidenceCommit changed " + committed.Directory + ReplayEvidenceLocation.SummaryName, StringComparison.Ordinal));
    }

    public static TheoryData<string> EvidenceCommitRepositoryScenarios() =>
    [
        "rename-source-into-evidence-within-evidence-commit", "rename-source-into-evidence-after-evidence-commit", "delete-source-after-evidence-commit",
        "annotated-tag-instead-of-commit", "tree-instead-of-commit", "absent-commit", "evidence-commit-not-descended-from-tool", "head-not-descended-from-evidence",
        "git-unavailable",
    ];

    [Theory]
    [MemberData(nameof(EvidenceCommitRepositoryScenarios))]
    public void F24_the_EvidenceCommit_guard_refuses_every_unsafe_repository_shape(string scenario)
    {
        using var repository = new TempGitRepository();
        var committed = CommittedEvidence(repository, scenario == "rename-source-into-evidence-within-evidence-commit"
            ? r => r.Move("src/other/code.cs", EvidencePrefix + new string('b', 64) + "/code.cs")
            : null);
        var authorization = committed.Authorization();
        var executable = ReplayGit.DefaultExecutable;

        switch (scenario)
        {
            case "rename-source-into-evidence-within-evidence-commit":
                break;
            case "rename-source-into-evidence-after-evidence-commit":
                repository.Move("src/AI.Investment.Api/appsettings.Development.json", EvidencePrefix + "moved/appsettings.Development.json");
                repository.Commit("move after evidence");
                break;
            case "delete-source-after-evidence-commit":
                repository.Git("rm", "-q", "src/other/code.cs");
                repository.Commit("delete after evidence");
                break;
            case "annotated-tag-instead-of-commit":
                repository.Git("tag", "-a", "rehearsal", "-m", "tag", committed.Evidence);
                authorization = authorization with { EvidenceCommit = repository.Text("rev-parse", "rehearsal").Trim() };
                Assert.NotEqual(committed.Evidence, authorization.EvidenceCommit);
                break;
            case "tree-instead-of-commit":
                authorization = authorization with { EvidenceCommit = repository.Text("rev-parse", committed.Evidence + "^{tree}").Trim() };
                break;
            case "absent-commit":
                authorization = authorization with { EvidenceCommit = new string('a', 40) };
                break;
            case "evidence-commit-not-descended-from-tool":
                authorization = authorization with { ToolCommit = committed.Evidence, EvidenceCommit = committed.Tool };
                break;
            case "head-not-descended-from-evidence":
                repository.Git("checkout", "-q", "-b", "elsewhere", committed.Tool);
                break;
            case "git-unavailable":
                executable = Path.Combine(Path.GetTempPath(), "aiinv-no-such-git-" + Guid.NewGuid().ToString("N") + ".exe");
                break;
            default:
                throw new InvalidOperationException(scenario);
        }

        var failures = ReplayEvidenceCommitGuard.Check(authorization, ReplayGit.EvidenceFacts(repository.Root, authorization, executable));

        Assert.NotEmpty(failures);
        Assert.All(failures, f => Assert.True(
            f.StartsWith("evidence-commit-mismatch: ", StringComparison.Ordinal) || f.StartsWith("rehearsal-evidence-mismatch: ", StringComparison.Ordinal), f));

        if (scenario == "rename-source-into-evidence-within-evidence-commit")
        {
            Assert.Contains("evidence-commit-mismatch: EvidenceCommit changed a path outside the evidence location: src/other/code.cs", failures);
        }

        if (scenario is "rename-source-into-evidence-after-evidence-commit" or "delete-source-after-evidence-commit")
        {
            Assert.Contains(failures, f => f.StartsWith("evidence-commit-mismatch: a commit after EvidenceCommit changed src/", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void F24_the_committed_F818_evidence_is_read_byte_exact_from_this_repository_object_database()
    {
        const string EvidenceCommitF818 = "d2d5c71c3911eade801090c92f850d23a0673d9c";
        const string Directory = "tools/replay-six/evidence/dabd0a10856d974ec1b0d3e9d15dc2772e9f74922114e0bb08ca34601007bddd/";

        Assert.True(ReplayGit.IsCommit(RepositoryRoot, EvidenceCommitF818));
        Assert.False(ReplayGit.IsCommit(RepositoryRoot, "66fea601dbd6f2e7dedede1dcece18dffaaef53f"));
        Assert.Equal("20dca6ee826999efa9129ec44532e75963b5ec1856832220987e3d834dac3c04", ReplayDigests.Sha256(ReplayGit.Blob(RepositoryRoot, EvidenceCommitF818, Directory + "replay-run-summary.json")!));
        Assert.Equal("5956d361144f7ac40b07affa2fe8f2d507cd7f17a388ddc889b682787c2d6c99", ReplayDigests.Sha256(ReplayGit.Blob(RepositoryRoot, EvidenceCommitF818, Directory + "06-shpw-us.replay-evidence.json")!));
        Assert.Null(ReplayGit.Blob(RepositoryRoot, EvidenceCommitF818, Directory + ReplayEvidenceLocation.Gate6EvaluationName));
    }

    // ==== F8.24. pre-consumption behaviour with the production verifier ===================================================

    [Fact]
    public async Task F24_a_production_preconsumption_refusal_stops_the_runner_before_consumption_without_recovery()
    {
        var absent = Authorization() with { BackupPath = Path.Combine(Path.GetTempPath(), "aiinv-absent-" + Guid.NewGuid().ToString("N"), "ai_investment.pgdump") };
        using var preconsumption = new ReplayPreconsumption(RepositoryRoot, absent);
        var port = new FakePort { PreconsumptionVerifier = () => preconsumption.Verify(holdBackup: true) };

        var result = await ReplaySixRunner.RunAsync(port, absent);

        Assert.False(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.False(result.StartMarkerWritten);
        Assert.StartsWith("backup-missing: ", Assert.Single(result.Failures), StringComparison.Ordinal);
        Assert.Equal(0, port.Markers);
        Assert.Empty(port.Invoked);
        Assert.Empty(port.Evidence);
        Assert.Equal(PreconsumptionOnly, port.Events);
        Assert.False(preconsumption.HoldsBackup);
    }

    [Fact]
    public async Task F24_a_verified_backup_is_held_from_check_B_through_every_write_and_released_on_disposal()
    {
        using var backup = new BackupFixture();
        var authorization = backup.Bind(Authorization());
        var preconsumption = new ReplayPreconsumption(RepositoryRoot, authorization);
        var writeAttemptsDuringRun = new List<bool>();
        var port = new FakePort
        {
            PreconsumptionVerifier = () => preconsumption.Verify(holdBackup: true),
            OnInvoke = () => writeAttemptsDuringRun.Add(CanOpenForWrite(backup.Path)),
        };

        try
        {
            var result = await ReplaySixRunner.RunAsync(port, authorization);

            Assert.True(result.CompletedAllSix);
            Assert.True(preconsumption.HoldsBackup);
            Assert.Equal(6, writeAttemptsDuringRun.Count);
            Assert.All(writeAttemptsDuringRun, attempt => Assert.False(attempt));
        }
        finally
        {
            preconsumption.Dispose();
        }

        Assert.False(preconsumption.HoldsBackup);
        Assert.True(CanOpenForWrite(backup.Path));
    }

    private static bool CanOpenForWrite(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// F8.26: write and delete access with no sharing at all. This fails while <em>any</em> other handle on the file is
    /// open - including the read-sharing handle the preconsumption holds - so it proves release, not merely that
    /// <c>HoldsBackup</c> went false. No collection or finalization is involved.
    /// </summary>
    private static bool CanOpenExclusively(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // ==== F8.26. LOW-1: the verified backup handle is owned once and released deterministically ==========================

    [Fact]
    public async Task F26_an_evidence_refusal_releases_the_verified_backup_handle_before_consumption()
    {
        using var backup = new BackupFixture();
        using var repository = new TempGitRepository();
        var committed = CommittedEvidence(repository);

        // A commit after the EvidenceCommit changes the committed rehearsal summary, so the backup is opened, verified
        // and held first, and the evidence check then refuses - the exact window LOW-1 was about.
        repository.WriteBytes(committed.Directory + ReplayEvidenceLocation.SummaryName, Encoding.UTF8.GetBytes("{\"substituted\":true}"));
        repository.Commit("change the rehearsal summary after the EvidenceCommit");

        var authorization = backup.Bind(Authorization()) with
        {
            Phase = ReplayPhase.Real,
            ToolCommit = committed.Tool,
            EvidenceCommit = committed.Evidence,
            RehearsalAuthorizationDigest = new string('b', 64),
            RehearsalSummarySha256 = ReplayDigests.Sha256(committed.Summary),
        };

        using var preconsumption = new ReplayPreconsumption(repository.Root, authorization);
        var port = new FakePort { PreconsumptionVerifier = () => preconsumption.Verify(holdBackup: true) };

        var result = await ReplaySixRunner.RunAsync(port, authorization);

        Assert.False(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.False(result.StartMarkerWritten);
        Assert.Contains(result.Failures, f => f.StartsWith("rehearsal-evidence-mismatch: a commit after EvidenceCommit changed ", StringComparison.Ordinal));
        Assert.Equal(0, port.Markers);
        Assert.Empty(port.Invoked);
        Assert.Empty(port.Evidence);
        Assert.Equal(PreconsumptionOnly, port.Events);
        Assert.False(preconsumption.HoldsBackup);

        // Released now, not at the next collection: exclusive write and delete access is available immediately.
        Assert.True(CanOpenExclusively(backup.Path));
    }

    [Fact]
    public void F26_the_verified_backup_is_owned_exactly_once_and_never_outlives_a_refusal()
    {
        using var backup = new BackupFixture();
        using var repository = new TempGitRepository();
        var committed = CommittedEvidence(repository);
        var authorization = backup.Bind(committed.Authorization());
        using var preconsumption = new ReplayPreconsumption(repository.Root, authorization);

        // Every check passes: ownership transfers once, and the held handle really does block exclusive access.
        Assert.Empty(preconsumption.Verify(holdBackup: true));
        Assert.True(preconsumption.HoldsBackup);
        Assert.False(CanOpenExclusively(backup.Path));

        repository.WriteBytes(committed.Directory + ReplayEvidenceLocation.SummaryName, Encoding.UTF8.GetBytes("{\"substituted\":true}"));
        repository.Commit("change the rehearsal summary after the EvidenceCommit");

        // A second verification releases the first handle before re-verifying, and its refusal keeps nothing.
        Assert.NotEmpty(preconsumption.Verify(holdBackup: true));
        Assert.False(preconsumption.HoldsBackup);
        Assert.True(CanOpenExclusively(backup.Path));

        // Disposal after a refusal is safe and idempotent: there is no handle left, and no double-dispose to depend on.
        preconsumption.Dispose();
        preconsumption.Dispose();
        Assert.False(preconsumption.HoldsBackup);
        Assert.True(CanOpenExclusively(backup.Path));
    }

    [Fact]
    public async Task F24_an_exception_inside_the_preconsumption_verification_is_a_pre_write_stop()
    {
        var port = new FakePort { ThrowAt = ("NGM.US", "preconsumption") };

        var result = await ReplaySixRunner.RunAsync(port, Authorization());

        Assert.False(result.CompletedAllSix);
        Assert.False(result.RecoveryRequired);
        Assert.False(result.StartMarkerWritten);
        Assert.Contains(result.Failures, f => f.Contains("exception before any write", StringComparison.Ordinal));
        Assert.Equal(0, port.Markers);
        Assert.Empty(port.Invoked);
        Assert.Empty(port.Evidence);
    }

    [Fact]
    public void F24_a_real_preconsumption_verifies_backup_and_committed_evidence_and_refuses_without_git()
    {
        using var backup = new BackupFixture();
        using var repository = new TempGitRepository();
        var committed = CommittedEvidence(repository);
        var authorization = backup.Bind(committed.Authorization());

        using (var preconsumption = new ReplayPreconsumption(repository.Root, authorization))
        {
            Assert.Empty(preconsumption.Verify(holdBackup: true));
            Assert.True(preconsumption.HoldsBackup);
        }

        using var withoutGit = new ReplayPreconsumption(repository.Root, authorization, Path.Combine(Path.GetTempPath(), "aiinv-no-such-git-" + Guid.NewGuid().ToString("N") + ".exe"));
        var failures = withoutGit.Verify(holdBackup: true);

        Assert.NotEmpty(failures);
        Assert.All(failures, f => Assert.StartsWith("evidence-commit-mismatch: ", f, StringComparison.Ordinal));
        Assert.False(withoutGit.HoldsBackup);
    }

    // ==== F8.24. Gate-6 rehearsal evaluation: the real report writer's output =============================================

    [Fact]
    public void F24_a_gate6_result_written_by_the_real_report_writer_satisfies_the_rehearsal_binding_and_its_own_integrity()
    {
        var closes = new List<AI.Investment.Domain.Opportunities.Equity.ClosingPrice>
        {
            new(new DateTime(2024, 1, 2, 21, 0, 0, DateTimeKind.Utc), 10m),
            new(new DateTime(2024, 1, 3, 21, 0, 0, DateTimeKind.Utc), 10.2m),
            new(new DateTime(2024, 1, 4, 21, 0, 0, DateTimeKind.Utc), 30m),
            new(new DateTime(2024, 1, 5, 21, 0, 0, DateTimeKind.Utc), 30.5m),
        };
        var result = GateSixFaultTwoEvaluation.Evaluate(
            [new GateSixSeriesInput(new GateSixMember("0000000001", true, "AAA.US", "Common Stock", new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31)), closes, [], true)]);
        var context = new GateSixEvaluationContext(
            new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
            new GateSixEvaluationSource(GateSixFaultTwoReport.StoreSource, "rehearsal fixture", RehearsalDatabase, "127.0.0.1:5432",
                GateSixFaultTwoEvaluation.Sha256("identity"), GateSixFaultTwoEvaluation.Sha256("manifest"), [new("observations", 4)], ReadOnlySessionVerified: true),
            GateSixFaultTwoReport.SealedDeclarationSha256,
            GateSixFaultTwoEvaluation.Sha256("coverage-evaluation"),
            GateSixFaultTwoEvaluation.Sha256("split-adjustment"),
            GateSixFaultTwoReport.SealedRecordSha256);
        var gate6 = Encoding.UTF8.GetBytes(GateSixFaultTwoReport.Json(result, context));

        using var parsed = JsonDocument.Parse(gate6);
        long Count(string name) => parsed.RootElement.GetProperty("Counts").EnumerateArray().Single(c => c.GetProperty("Name").GetString() == name).GetProperty("Value").GetInt64();

        var (summary, final, _) = RehearsalEvidence();
        var authorization = BoundTo(summary) with
        {
            RehearsalGate6 = new ReplayGate6Result(result.InputsDigest, result.ResultDigest, (int)Count("Fault members"), (int)Count("Fault events"),
                (int)Count("Fault[2] coverage events recorded"), (int)Count("no-series members")),
        };

        Assert.Equal(1, Count("Fault[2] coverage events recorded"));
        Assert.Empty(ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, gate6));

        // The writer's own lines are integrity-bound: a changed line with unchanged digests is refused.
        var tampered = JsonNode.Parse(gate6)!;
        tampered["CanonicalLines"]!.AsArray().Add("tampered-line");
        Assert.Contains(ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, Encoding.UTF8.GetBytes(tampered.ToJsonString())),
            f => f.Contains("do not match its own CanonicalLines", StringComparison.Ordinal));
    }

    [Fact]
    public void F24_the_gate6_evaluation_must_carry_its_contract_identity_the_sealed_declaration_and_new_result_flags()
    {
        string[] otherIdentity = ["result-kind=gate6-v1-fault2-faithful-evaluation", "rule=gate6-coverage@2", "unexplained-move.ratio=0.5", "unexplained-move.refusal=strictly-greater-than-ratio", "fault2.wired=true", "synthetic"];

        foreach (var (name, change, expected) in new (string, Action<Dictionary<string, object?>>, string)[]
        {
            ("identity", g => { g["CanonicalLines"] = otherIdentity; g["ResultDigest"] = ReplayDigests.Sha256Lines(otherIdentity); }, "contract identity lines"),
            ("declaration", g => g["DeclarationSha256"] = new string('0', 64), "sealed Gate-6 V1 declaration"),
            ("sealed-historical", g => g["IsSealedHistoricalResult"] = true, "neither is nor replaces"),
            ("replaces-sealed", g => g["ReplacesSealedResult"] = true, "neither is nor replaces"),
            ("inputs-lines", g => g["MemberInputLines"] = new[] { "input|changed" }, "do not match its own"),
            ("lines-missing", g => g.Remove("CanonicalLines"), "do not match its own"),
        })
        {
            var (summary, final, gate6) = RehearsalEvidence(gate6: change);
            var authorization = BoundTo(summary);

            if (name == "identity")
            {
                authorization = authorization with { RehearsalGate6 = authorization.RehearsalGate6! with { ResultDigest = ReplayDigests.Sha256Lines(otherIdentity) } };
            }

            var failures = ReplayEvidenceLocation.VerifyRehearsal(authorization, summary, final, gate6);
            Assert.True(failures.Any(f => f.Contains(expected, StringComparison.Ordinal)), name + ": " + string.Join(" | ", failures));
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
                ["RawArchive:SyntheticFixtureArchive"] = "true",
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
        new("replay-gate6-six-test", new string('a', 64), "owner", Now.AddHours(-1), Now.AddHours(12), ReplayPhase.Rehearsal, ToolCommit, null,
            RehearsalTarget, FakePort.BaselineDigest, SyntheticBackupPath, 4096, new string('d', 64), null, null, null, null);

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

        /// <summary>F8.22: failures injected into the pre-consumption verification (backup identity, committed evidence).</summary>
        public IReadOnlyList<string> PreconsumptionFailures { get; init; } = [];

        /// <summary>The order of consumption-relevant calls: "preconsumption", "marker", "invoke:&lt;symbol&gt;".</summary>
        public List<string> Events { get; } = [];

        /// <summary>F8.24: a production pre-consumption verifier (ReplayPreconsumption) used instead of injected failures.</summary>
        public Func<IReadOnlyList<string>>? PreconsumptionVerifier { get; init; }

        /// <summary>Runs inside each invocation, while the member's writes would be happening.</summary>
        public Action? OnInvoke { get; init; }

        public Task<IReadOnlyList<string>> VerifyBeforeConsumptionAsync()
        {
            Events.Add("preconsumption");
            MaybeThrow("preconsumption");

            return Task.FromResult(PreconsumptionVerifier?.Invoke() ?? PreconsumptionFailures);
        }

        public Task WriteStartMarkerAsync()
        {
            Events.Add("marker");
            Markers++;

            return Task.CompletedTask;
        }

        public Task<ReplayInvocationFacts> InvokeAsync(ReplayMember member)
        {
            Events.Add("invoke:" + member.Symbol);
            OnInvoke?.Invoke();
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
