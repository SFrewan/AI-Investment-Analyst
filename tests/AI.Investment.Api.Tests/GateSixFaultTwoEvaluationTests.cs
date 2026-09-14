using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Opportunities.Equity;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That Gate 6 V1's Fault[2] is reachable, recorded with every field the sealed rule names, never silent, never
/// falsely promoted, and written only as a new result - all in memory, with no store, provider or replay.
/// </summary>
public sealed class GateSixFaultTwoEvaluationTests
{
    private static readonly DateOnly SpanFrom = new(2024, 1, 1);
    private static readonly DateOnly SpanTo = new(2024, 1, 31);

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public GateSixFaultTwoEvaluationTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    // ---- reachability and recording -------------------------------------------------------------------------------

    [Fact]
    public void A_stored_series_the_adjuster_refuses_is_an_unexplained_discontinuity_fault()
    {
        var input = Member("0000000001", "AAA.US", Closes(("2024-01-02", 10m), ("2024-01-03", 10.2m), ("2024-01-04", 30m), ("2024-01-05", 30.5m)));

        var result = GateSixFaultTwoEvaluation.Evaluate([input]);

        var outcome = Assert.Single(result.Members);
        Assert.True(outcome.Verdict.IsFault);
        Assert.Equal([CoverageEvaluation.UnexplainedDiscontinuity], outcome.Verdict.Faults);
        Assert.Equal(SeriesRefusal.UnexplainedDiscontinuity, outcome.Refusal);
        Assert.NotNull(outcome.FaultTwo);
        Assert.Equal(1, result.UnexplainedDiscontinuityMembers);
        Assert.Equal(1, result.FaultTwoEvents);
    }

    [Fact]
    public void The_event_carries_every_sealed_field_as_the_adjuster_decided_it()
    {
        var closes = Closes(("2024-01-02", 10m), ("2024-01-03", 10.2m), ("2024-01-04", 30m), ("2024-01-05", 30.5m));
        var input = Member("0000000001", "AAA.US", closes);

        var result = GateSixFaultTwoEvaluation.Evaluate([input]);
        var adjusted = SplitAdjustment.Apply(closes, [], SplitAdjustment.DefaultMaxUnexplainedMove);
        var step = Assert.IsType<SeriesDiscontinuity>(adjusted.Discontinuity);

        var e = Assert.IsType<GateSixFaultTwoEvent>(Assert.Single(result.Members).FaultTwo);

        // "the member CIK, the symbol, both session dates, the move, and the reason"
        Assert.Equal("0000000001", e.Cik);
        Assert.Equal("AAA.US", e.Symbol);
        Assert.Equal(new DateOnly(2024, 1, 3), e.PreviousSessionDate);
        Assert.Equal(new DateOnly(2024, 1, 4), e.CurrentSessionDate);
        Assert.Equal(step.Move, e.Move);
        Assert.Equal(Math.Abs(30m - 10.2m) / 10.2m, e.Move);
        Assert.Equal(adjusted.Explanation, e.Reason);
        Assert.False(string.IsNullOrWhiteSpace(e.Reason));
        Assert.Equal(step.PreviousSessionCloseUtc, e.PreviousSessionCloseUtc);
        Assert.Equal(step.CurrentSessionCloseUtc, e.CurrentSessionCloseUtc);
        Assert.Equal(10.2m, e.PreviousClose);
        Assert.Equal(30m, e.CurrentClose);
        Assert.Equal(SplitAdjustment.DefaultMaxUnexplainedMove, e.MaxUnexplainedMove);
    }

    [Fact]
    public void Only_the_first_refused_step_is_the_event_because_the_adjuster_refuses_a_series_once()
    {
        var input = Member("0000000001", "AAA.US", Closes(("2024-01-02", 10m), ("2024-01-03", 30m), ("2024-01-04", 30m), ("2024-01-05", 5m)));

        var e = Assert.IsType<GateSixFaultTwoEvent>(Assert.Single(GateSixFaultTwoEvaluation.Evaluate([input]).Members).FaultTwo);

        Assert.Equal(new DateOnly(2024, 1, 2), e.PreviousSessionDate);
        Assert.Equal(new DateOnly(2024, 1, 3), e.CurrentSessionDate);
    }

    // ---- MustNotBeSilent --------------------------------------------------------------------------------------------

    [Fact]
    public void Every_refusal_is_one_fault_and_one_event_and_none_is_silent()
    {
        var result = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse());

        Assert.Equal(0, result.SilentRefusals);
        Assert.Equal(result.DiscontinuityRefusals, result.FaultTwoEvents);
        Assert.Equal(result.DiscontinuityRefusals, result.UnexplainedDiscontinuityMembers);
        Assert.Equal(result.DiscontinuityRefusals, result.UnexplainedDiscontinuityEvents);
        Assert.True(result.DiscontinuityRefusals > 0);

        foreach (var m in result.Members.Where(m => m.Refusal == SeriesRefusal.UnexplainedDiscontinuity))
        {
            Assert.NotNull(m.FaultTwo);
            Assert.Contains(CoverageEvaluation.UnexplainedDiscontinuity, m.Verdict.Faults);
        }

        var unwired = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse(), faultTwoWired: false);

        foreach (var (label, r) in new[] { ("wired", result), ("unwired", unwired) })
        {
            _output.WriteLine(FormattableString.Invariant(
                $"fixture-census {label}: members={r.MemberCount} ready={r.Acquirable} withSeries={r.WithSeries} faultMembers={r.FaultMembers} faultEvents={r.FaultEvents} noSeries={r.NoSeriesMembers}/{r.NoSeriesEvents} interiorGap={r.InteriorGapMembers}/{r.InteriorGapEvents} unexplainedDiscontinuity={r.UnexplainedDiscontinuityMembers}/{r.UnexplainedDiscontinuityEvents} fault2Events={r.FaultTwoEvents} refusals={r.DiscontinuityRefusals} silent={r.SilentRefusals} unusableRatio={r.UnusableSplitRatio} notYetAcquired={r.NotYetAcquired} inputsDigest={r.InputsDigest} resultDigest={r.ResultDigest}"));
        }

        foreach (var line in result.CanonicalLines)
        {
            _output.WriteLine(line);
        }
    }

    /// <summary>The mutation check: with the refusal not passed, the same data is silent - and that is detected.</summary>
    [Fact]
    public void Without_the_refusal_passed_the_same_data_is_silent_and_cannot_be_rendered()
    {
        var unwired = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse(), faultTwoWired: false);

        Assert.True(unwired.SilentRefusals > 0);
        Assert.Equal(0, unwired.FaultTwoEvents);
        Assert.Equal(0, unwired.UnexplainedDiscontinuityMembers);
        Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Markdown(unwired, Context()));
        Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Json(unwired, Context()));
    }

    // ---- no false promotion ----------------------------------------------------------------------------------------

    [Fact]
    public void An_empty_series_that_was_requested_is_no_series_not_fault_two()
    {
        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000002", "EMP.US", [])]).Members);

        Assert.Equal([CoverageEvaluation.NoSeries], outcome.Verdict.Faults);
        Assert.Null(outcome.FaultTwo);
        Assert.Equal(SeriesRefusal.None, outcome.Refusal);
    }

    [Fact]
    public void An_empty_series_never_requested_is_pending_not_a_fault()
    {
        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000003", "PND.US", [], requested: false)]).Members);

        Assert.False(outcome.Verdict.IsFault);
        Assert.True(outcome.Verdict.NotYetAcquired);
        Assert.Null(outcome.FaultTwo);
    }

    [Fact]
    public void A_member_that_is_not_ready_is_never_judged_even_if_closes_are_supplied()
    {
        var steep = Closes(("2024-01-02", 10m), ("2024-01-03", 40m));
        var member = new GateSixMember("0000000004", false, null, null, SpanFrom, SpanTo);

        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([new GateSixSeriesInput(member, steep, [], true)]).Members);

        Assert.False(outcome.Verdict.IsFault);
        Assert.Null(outcome.FaultTwo);
        Assert.Equal(SeriesRefusal.None, outcome.Refusal);
    }

    [Fact]
    public void Ordinary_missing_coverage_is_an_interior_gap_not_fault_two()
    {
        var gapped = Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m), ("2024-01-15", 10.2m), ("2024-01-16", 10.3m));

        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000005", "GAP.US", gapped)]).Members);

        Assert.Equal([CoverageEvaluation.InteriorGap], outcome.Verdict.Faults);
        Assert.Null(outcome.FaultTwo);
    }

    [Fact]
    public void A_non_positive_close_is_skipped_by_the_adjuster_and_never_becomes_fault_two()
    {
        var withZero = Closes(("2024-01-02", 10m), ("2024-01-03", 0m), ("2024-01-04", 30m), ("2024-01-05", 30.1m));

        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000006", "ZRO.US", withZero)]).Members);

        Assert.Equal(SeriesRefusal.None, outcome.Refusal);
        Assert.DoesNotContain(CoverageEvaluation.UnexplainedDiscontinuity, outcome.Verdict.Faults);
        Assert.Null(outcome.FaultTwo);
    }

    [Fact]
    public void A_step_explained_by_a_stored_split_is_not_fault_two()
    {
        // A one-for-eight reverse split effective on the session of the step: the SHPW 2023-06-23 pattern.
        var closes = Closes(("2024-01-02", 1m), ("2024-01-03", 1.01m), ("2024-01-04", 8.1m), ("2024-01-05", 8.2m));
        var split = new ShareSplit(closes[2].SessionCloseUtc, 0.125m);

        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000007", "SPL.US", closes, splits: [split])]).Members);

        Assert.Equal(SeriesRefusal.None, outcome.Refusal);
        Assert.False(outcome.Verdict.IsFault);
        Assert.Null(outcome.FaultTwo);
    }

    [Fact]
    public void A_move_of_exactly_half_is_not_refused_under_the_executable_comparator()
    {
        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000008", "HLF.US", Closes(("2024-01-02", 10m), ("2024-01-03", 15m)))]).Members);

        Assert.False(outcome.Verdict.IsFault);
        Assert.Null(outcome.FaultTwo);
    }

    [Fact]
    public void An_unusable_split_ratio_is_reported_and_is_not_a_fault_two()
    {
        var closes = Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m));
        var outcome = Assert.Single(GateSixFaultTwoEvaluation.Evaluate([Member("0000000009", "RAT.US", closes, splits: [new ShareSplit(closes[1].SessionCloseUtc, 0m)])]).Members);

        Assert.Equal(SeriesRefusal.UnusableSplitRatio, outcome.Refusal);
        Assert.DoesNotContain(CoverageEvaluation.UnexplainedDiscontinuity, outcome.Verdict.Faults);
        Assert.Null(outcome.FaultTwo);
    }

    // ---- unaffected behaviour --------------------------------------------------------------------------------------

    /// <summary>
    /// Every member is judged exactly as the sealed review judges it - same call, same arguments - except that a
    /// refused series now carries the refusal. Nothing else moves.
    /// </summary>
    [Fact]
    public void Wiring_changes_only_the_members_the_adjuster_refuses()
    {
        var inputs = MixedUniverse();

        var wired = GateSixFaultTwoEvaluation.Evaluate(inputs);
        var unwired = GateSixFaultTwoEvaluation.Evaluate(inputs, faultTwoWired: false);

        foreach (var (w, u) in wired.Members.Zip(unwired.Members))
        {
            Assert.Equal(w.Member, u.Member);

            // The sealed review's call, reproduced independently for every member.
            var input = inputs.Single(i => i.Member == w.Member);
            var symbol = input.Member.Ready ? input.Member.Symbol : null;
            var review = CoverageEvaluation.Evaluate(
                input.Member.Ready,
                symbol is null ? [] : input.Closes.Select(c => DateOnly.FromDateTime(c.SessionCloseUtc)).Distinct().ToList(),
                input.Member.SpanFrom,
                input.Member.SpanTo,
                wasRequested: symbol is not null && input.WasRequested);

            Assert.Equal(review.Faults, u.Verdict.Faults);
            Assert.Equal(review.IsFault, u.Verdict.IsFault);
            Assert.Equal(review.Reason, u.Verdict.Reason);

            if (w.Refusal == SeriesRefusal.UnexplainedDiscontinuity)
            {
                Assert.Equal([CoverageEvaluation.UnexplainedDiscontinuity], w.Verdict.Faults);
            }
            else
            {
                Assert.Equal(review.Faults, w.Verdict.Faults);
                Assert.Equal(review.Reason, w.Verdict.Reason);
                Assert.Equal(review.NotYetAcquired, w.Verdict.NotYetAcquired);
            }
        }
    }

    // ---- determinism, identity and separation ---------------------------------------------------------------------

    [Fact]
    public void Identical_inputs_give_identical_lines_and_digests_in_any_order()
    {
        var inputs = MixedUniverse();

        var first = GateSixFaultTwoEvaluation.Evaluate(inputs);
        var second = GateSixFaultTwoEvaluation.Evaluate(inputs.AsEnumerable().Reverse().ToList());

        Assert.Equal(first.CanonicalLines, second.CanonicalLines);
        Assert.Equal(first.ResultDigest, second.ResultDigest);
        Assert.Equal(first.InputsDigest, second.InputsDigest);
        Assert.Equal(GateSixFaultTwoEvaluation.Sha256(string.Join('\n', first.CanonicalLines)), first.ResultDigest);
        Assert.Equal(64, first.ResultDigest.Length);
    }

    [Fact]
    public void A_single_changed_close_changes_the_input_fingerprint_and_the_result_digest()
    {
        var inputs = MixedUniverse();
        var changed = inputs
            .Select(i => i.Member.Cik == "0000000005"
                ? i with { Closes = [.. i.Closes.Take(i.Closes.Count - 1), i.Closes[^1] with { Close = i.Closes[^1].Close + 0.01m }] }
                : i)
            .ToList();

        var a = GateSixFaultTwoEvaluation.Evaluate(inputs);
        var b = GateSixFaultTwoEvaluation.Evaluate(changed);

        Assert.NotEqual(a.InputsDigest, b.InputsDigest);
        Assert.NotEqual(a.ResultDigest, b.ResultDigest);
    }

    /// <summary>D1: every material evaluation input moves the inputs digest; nothing volatile does.</summary>
    [Fact]
    public void Every_material_input_changes_the_inputs_digest_and_the_evaluation_time_does_not()
    {
        var inputs = MixedUniverse();
        var baseline = GateSixFaultTwoEvaluation.Evaluate(inputs).InputsDigest;

        List<GateSixSeriesInput> Change(Func<GateSixSeriesInput, GateSixSeriesInput> edit) =>
            [.. inputs.Select(i => i.Member.Cik == "0000000006" ? edit(i) : i)];

        var variants = new Dictionary<string, List<GateSixSeriesInput>>
        {
            ["request state"] = Change(i => i with { WasRequested = false }),
            ["readiness"] = Change(i => i with { Member = i.Member with { Ready = false } }),
            ["span start"] = Change(i => i with { Member = i.Member with { SpanFrom = SpanFrom.AddDays(1) } }),
            ["span end"] = Change(i => i with { Member = i.Member with { SpanTo = SpanTo.AddDays(-1) } }),
            ["symbol"] = Change(i => i with { Member = i.Member with { Symbol = "OTHER.US" } }),
            ["an extra session"] = Change(i => i with { Sessions = [.. i.Closes.Select(c => DateOnly.FromDateTime(c.SessionCloseUtc)), new DateOnly(2024, 1, 5)] }),
            ["a split"] = Change(i => i with { Splits = [new ShareSplit(i.Closes[1].SessionCloseUtc, 2m)] }),
        };

        foreach (var (name, variant) in variants)
        {
            Assert.True(GateSixFaultTwoEvaluation.Evaluate(variant).InputsDigest != baseline, $"{name} did not change the inputs digest");
        }

        // The evaluation instant and the source are context, not input: the same result renders at any time.
        var result = GateSixFaultTwoEvaluation.Evaluate(inputs);
        var later = Context() with { EvaluatedAtUtc = Context().EvaluatedAtUtc.AddHours(5) };

        Assert.Equal(baseline, result.InputsDigest);
        Assert.Contains(result.InputsDigest, GateSixFaultTwoReport.Markdown(result, later), StringComparison.Ordinal);
    }

    [Fact]
    public void Supplied_sessions_are_used_as_the_sealed_review_holds_them_and_must_contain_every_close()
    {
        var closes = Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m));
        var member = new GateSixMember("0000000011", true, "SES.US", "Common Stock", SpanFrom, SpanTo);

        // A session without a close (a non-numeric stored row) is still a held session, exactly as the sealed review.
        var withExtra = Assert.Single(GateSixFaultTwoEvaluation.Evaluate(
            [new GateSixSeriesInput(member, closes, [], true, [new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), new DateOnly(2024, 1, 4)])]).Members);

        Assert.Equal(3, withExtra.Verdict.Sessions);

        Assert.Throws<ArgumentException>(() => GateSixFaultTwoEvaluation.Evaluate(
            [new GateSixSeriesInput(member, closes, [], true, [new DateOnly(2024, 1, 2)])]));
    }

    // ---- D3: every check before any byte is written -----------------------------------------------------------------

    [Fact]
    public void Prepare_refuses_a_result_against_anything_but_the_sealed_declaration_and_record_and_writes_nothing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gate6-fault2-prepare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var result = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse());
            var other = GateSixFaultTwoEvaluation.Sha256("not the sealed file");

            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { DeclarationSha256 = other }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { SealedRecordSha256 = other }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { Source = StoreSource(database: null) }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { Source = StoreSource(server: " ") }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { Source = Context().Source with { Kind = "database" } }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { EvaluatedAtUtc = DateTime.SpecifyKind(Context().EvaluatedAtUtc, DateTimeKind.Unspecified) }));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, result with { ResultDigest = other }, Context()));
            Assert.Throws<InvalidOperationException>(() => GateSixFaultTwoReport.Prepare(directory, GateSixFaultTwoEvaluation.Evaluate(MixedUniverse(), faultTwoWired: false), Context()));

            Assert.Empty(Directory.GetFiles(directory));

            // A valid store source prepares, still writes nothing, and names what it read.
            var prepared = GateSixFaultTwoReport.Prepare(directory, result, Context() with { Source = StoreSource() });

            Assert.Empty(Directory.GetFiles(directory));
            Assert.Contains("`ai_investment`", prepared.Markdown, StringComparison.Ordinal);
            Assert.Contains("tcp://127.0.0.1:5432", prepared.Json, StringComparison.Ordinal);

            GateSixFaultTwoReport.Commit(prepared);
            Assert.Equal(2, Directory.GetFiles(directory).Length);

            // An existing result is refused at preparation, before anything is rendered or written.
            Assert.Throws<IOException>(() => GateSixFaultTwoReport.Prepare(directory, result, Context() with { Source = StoreSource() }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Duplicate_session_instants_are_refused_rather_than_resolved_silently()
    {
        var closes = Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m));
        IReadOnlyList<ClosingPrice> duplicated = [.. closes, closes[1] with { Close = 10.2m }];

        Assert.Throws<ArgumentException>(() => GateSixFaultTwoEvaluation.Evaluate([Member("0000000010", "DUP.US", duplicated)]));
    }

    [Fact]
    public void The_result_names_itself_a_new_evaluation_and_references_the_sealed_record_without_replacing_it()
    {
        var result = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse());
        var context = Context();

        var markdown = GateSixFaultTwoReport.Markdown(result, context);
        var json = GateSixFaultTwoReport.Json(result, context);

        Assert.Contains("NEW RESULT", markdown, StringComparison.Ordinal);
        Assert.Contains(GateSixFaultTwoEvaluation.ResultKind, markdown, StringComparison.Ordinal);
        Assert.Contains(context.SealedRecordSha256, markdown, StringComparison.Ordinal);
        Assert.Contains(context.DeclarationSha256, markdown, StringComparison.Ordinal);
        Assert.Contains(result.ResultDigest, markdown, StringComparison.Ordinal);
        Assert.Contains(result.InputsDigest, json, StringComparison.Ordinal);
        Assert.Contains("\"IsSealedHistoricalResult\": false", json, StringComparison.Ordinal);
        Assert.Contains("\"ReplacesSealedResult\": false", json, StringComparison.Ordinal);

        var (md, js) = GateSixFaultTwoReport.FileNames(context.EvaluatedAtUtc);
        Assert.Equal("gate6-v1-fault2-faithful-evaluation-20260914T031500Z.md", md);
        Assert.Equal("gate6-v1-fault2-faithful-evaluation-20260914T031500Z.json", js);
        Assert.NotEqual(GateSixFaultTwoReport.SealedRecordFileName, md);
    }

    [Fact]
    public void A_result_is_written_as_new_files_and_an_existing_result_is_never_overwritten()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gate6-fault2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var result = GateSixFaultTwoEvaluation.Evaluate(MixedUniverse());

            var (mdPath, jsonPath) = GateSixFaultTwoReport.WriteNew(directory, result, Context());

            Assert.True(File.Exists(mdPath));
            Assert.True(File.Exists(jsonPath));
            Assert.Equal(2, Directory.GetFiles(directory).Length);
            Assert.DoesNotContain(Directory.GetFiles(directory), f => Path.GetFileName(f) == GateSixFaultTwoReport.SealedRecordFileName);

            var before = File.ReadAllBytes(mdPath);
            Assert.Throws<IOException>(() => GateSixFaultTwoReport.WriteNew(directory, result, Context()));
            Assert.Equal(before, File.ReadAllBytes(mdPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The evaluation core stays pure: no store, provider, network, replay or file access in its source.</summary>
    [Fact]
    public void The_evaluation_core_reaches_no_store_provider_network_or_replay()
    {
        foreach (var file in new[] { "GateSixFaultTwoEvaluation.cs", "GateSixStoreInputMapper.cs" })
        {
            var source = File.ReadAllText(Universe.RepositoryPath("tests", "AI.Investment.Api.Tests", file));

            foreach (var forbidden in new[]
            {
                "AI.Investment.Infrastructure", "AppDbContext", "Microsoft.EntityFrameworkCore", "System.Net", "HttpClient",
                "IArchivedPayloadReplay", "ArchivedPayloadReplayService", "IActionGateway", "AcquisitionAuthorization",
                "File.", "Directory.", "post-batch-review", "Environment.", "DateTime.UtcNow", "DateTime.Now", "Random",
            })
            {
                Assert.False(source.Contains(forbidden, StringComparison.Ordinal), $"{file} contains '{forbidden}'");
            }
        }
    }

    // ---- fixtures --------------------------------------------------------------------------------------------------

    /// <summary>A small universe with one member of every kind, including two refusals. Counts are measured, not assumed.</summary>
    private static List<GateSixSeriesInput> MixedUniverse() =>
    [
        Member("0000000001", "AAA.US", Closes(("2024-01-02", 10m), ("2024-01-03", 10.2m), ("2024-01-04", 30m), ("2024-01-05", 30.5m))),
        Member("0000000002", "EMP.US", []),
        Member("0000000003", "PND.US", [], requested: false),
        new GateSixSeriesInput(new GateSixMember("0000000004", false, null, null, SpanFrom, SpanTo), [], [], false),
        Member("0000000005", "GAP.US", Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m), ("2024-01-15", 10.2m), ("2024-01-16", 10.3m))),
        Member("0000000006", "OK.US", Closes(("2024-01-02", 10m), ("2024-01-03", 10.1m), ("2024-01-04", 10.2m))),
        Member("0000000007", "BBB.US", Closes(("2024-01-02", 20m), ("2024-01-03", 5m), ("2024-01-15", 5.1m))),
    ];

    private static GateSixSeriesInput Member(
        string cik,
        string symbol,
        IReadOnlyList<ClosingPrice> closes,
        bool requested = true,
        IReadOnlyList<ShareSplit>? splits = null) =>
        new(new GateSixMember(cik, true, symbol, "Common Stock", SpanFrom, SpanTo), closes, splits ?? [], requested);

    private static List<ClosingPrice> Closes(params (string Date, decimal Close)[] rows) =>
        [.. rows.Select(r => new ClosingPrice(DateOnly.Parse(r.Date, System.Globalization.CultureInfo.InvariantCulture).ToDateTime(new TimeOnly(21, 0), DateTimeKind.Utc), r.Close))];

    private static GateSixEvaluationContext Context() => new(
        new DateTime(2026, 9, 14, 3, 15, 0, DateTimeKind.Utc),
        new GateSixEvaluationSource(GateSixFaultTwoReport.FixtureSource, "in-memory fixture", null, null, null, null, []),
        GateSixFaultTwoReport.SealedDeclarationSha256,
        GateSixFaultTwoEvaluation.Sha256("fixture-coverage-evaluation"),
        GateSixFaultTwoEvaluation.Sha256("fixture-split-adjustment"),
        GateSixFaultTwoReport.SealedRecordSha256);

    private static GateSixEvaluationSource StoreSource(string? database = "ai_investment", string? server = "tcp://127.0.0.1:5432") => new(
        GateSixFaultTwoReport.StoreSource,
        "store fixture",
        database,
        server,
        GateSixFaultTwoEvaluation.Sha256("identity"),
        GateSixFaultTwoEvaluation.Sha256("manifest"),
        [new("observations", 3)],
        ReadOnlySessionVerified: true);
}
