using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Opportunities.Equity;

namespace AI.Investment.Api.Tests;

/// <summary>One member's evaluation input: the member, its stored closes and splits, and whether it was requested.</summary>
/// <param name="Member">The member, from <see cref="GateSixMembership"/>.</param>
/// <param name="Closes">Its stored closes, one per session instant, as the production reader resolves them.</param>
/// <param name="Splits">Every split stored for the same subject, resolved the same way.</param>
/// <param name="WasRequested">Whether a MarketPrices request for its symbol succeeded.</param>
/// <param name="Sessions">
/// The session dates the sealed review holds for the member (<see cref="GateSixStoreInputMapper"/>). When null they are
/// the distinct dates of <paramref name="Closes"/>, which is the same set whenever every stored close is a number.
/// </param>
internal sealed record GateSixSeriesInput(
    GateSixMember Member,
    IReadOnlyList<ClosingPrice> Closes,
    IReadOnlyList<ShareSplit> Splits,
    bool WasRequested,
    IReadOnlyList<DateOnly>? Sessions = null);

/// <summary>
/// One Fault[2] coverage event, carrying exactly what the sealed rule names: "the member CIK, the symbol, both
/// session dates, the move, and the reason".
/// </summary>
/// <remarks>Every value is <see cref="SeriesDiscontinuity"/>'s or <see cref="AdjustedSeries.Explanation"/>'s, verbatim.</remarks>
internal sealed record GateSixFaultTwoEvent(
    string Cik,
    string Symbol,
    DateOnly PreviousSessionDate,
    DateOnly CurrentSessionDate,
    DateTime PreviousSessionCloseUtc,
    DateTime CurrentSessionCloseUtc,
    decimal PreviousClose,
    decimal CurrentClose,
    decimal Move,
    decimal MaxUnexplainedMove,
    string Reason);

/// <summary>One member's outcome.</summary>
/// <param name="InputLine">
/// The member's canonical input line: every value that decides its verdict - CIK, symbol, readiness, span, request
/// state - and the fingerprint of the data it was judged on.
/// </param>
/// <param name="InputFingerprint">SHA-256 over the member's session dates, closes and splits.</param>
internal sealed record GateSixMemberOutcome(
    GateSixMember Member,
    CoverageVerdict Verdict,
    SeriesRefusal Refusal,
    GateSixFaultTwoEvent? FaultTwo,
    string InputFingerprint,
    string InputLine);

/// <summary>A whole evaluation: every member's outcome, the counts and the digests.</summary>
internal sealed record GateSixFaultTwoResult(
    IReadOnlyList<GateSixMemberOutcome> Members,
    bool FaultTwoWired,
    IReadOnlyList<string> CanonicalLines,
    string InputsDigest,
    string ResultDigest)
{
    public int MemberCount => Members.Count;

    public int Acquirable => Members.Count(m => m.Member.Ready);

    public int WithSeries => Members.Count(m => m.Verdict.Sessions > 0);

    public int FaultMembers => Members.Count(m => m.Verdict.IsFault);

    public int FaultEvents => Members.Sum(m => m.Verdict.Faults.Count);

    public int NotYetAcquired => Members.Count(m => m.Verdict.NotYetAcquired);

    public int NoSeriesMembers => MembersWith(CoverageEvaluation.NoSeries);

    public int NoSeriesEvents => EventsOf(CoverageEvaluation.NoSeries);

    public int InteriorGapMembers => MembersWith(CoverageEvaluation.InteriorGap);

    public int InteriorGapEvents => EventsOf(CoverageEvaluation.InteriorGap);

    public int UnexplainedDiscontinuityMembers => MembersWith(CoverageEvaluation.UnexplainedDiscontinuity);

    public int UnexplainedDiscontinuityEvents => EventsOf(CoverageEvaluation.UnexplainedDiscontinuity);

    public int FaultTwoEvents => Members.Count(m => m.FaultTwo is not null);

    /// <summary>Series <see cref="SplitAdjustment"/> refused as an unexplained discontinuity, recorded or not.</summary>
    public int DiscontinuityRefusals => Members.Count(m => m.Refusal == SeriesRefusal.UnexplainedDiscontinuity);

    /// <summary>Refusals the evaluation did not record. Zero whenever Fault[2] is wired; that is the rule.</summary>
    public int SilentRefusals => Members.Count(m => m.Refusal == SeriesRefusal.UnexplainedDiscontinuity && m.FaultTwo is null);

    /// <summary>Reported, never a fault: V1 names no such fault and the stored splits cannot produce one.</summary>
    public int UnusableSplitRatio => Members.Count(m => m.Refusal == SeriesRefusal.UnusableSplitRatio);

    public bool PassesWithAcquisitionIncomplete => CoverageEvaluation.Passes(FaultMembers, NotYetAcquired, acquisitionComplete: false);

    public bool PassesWithAcquisitionComplete => CoverageEvaluation.Passes(FaultMembers, NotYetAcquired, acquisitionComplete: true);

    private int MembersWith(string fault) => Members.Count(m => m.Verdict.Faults.Contains(fault));

    private int EventsOf(string fault) => Members.Sum(m => m.Verdict.Faults.Count(f => f == fault));
}

/// <summary>
/// Gate 6 V1, with Fault[2] reachable: the sealed rule evaluated with the refusal it names actually computed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What changes, and what does not.</strong> <see cref="CoverageEvaluation.Evaluate"/> is called exactly as the
/// sealed post-batch review calls it - same member, same sessions, same span, same request flag - with one argument
/// the review never supplied: <c>refusedAsDiscontinuous</c>, set from <see cref="SplitAdjustment.Apply"/> over the
/// member's stored closes and stored splits at the domain's own tolerance. Nothing else is decided here: no threshold,
/// no comparator, no precedence and no fault kind is restated.
/// </para>
/// <para>
/// <strong>MustNotBeSilent, enforced.</strong> With Fault[2] wired, every unexplained-discontinuity refusal must
/// become both an <c>unexplained-discontinuity</c> fault and exactly one coverage event carrying the structured step.
/// If either is missing the evaluation throws rather than returning a result that drops a refusal.
/// </para>
/// <para>
/// <strong>A new result, never the sealed one.</strong> The unwired mode exists only to prove that wiring changes
/// nothing but Fault[2]; it cannot be rendered as a Gate 6 evaluation. Pure: no store, no provider, no replay, no file.
/// </para>
/// </remarks>
internal static class GateSixFaultTwoEvaluation
{
    public const string ResultKind = "gate6-v1-fault2-faithful-evaluation";

    public const string Rule = "gate6-coverage";

    public const int RuleVersion = 1;

    public static GateSixFaultTwoResult Evaluate(IEnumerable<GateSixSeriesInput> inputs, bool faultTwoWired = true)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var outcomes = new List<GateSixMemberOutcome>();

        foreach (var input in inputs
            .OrderBy(i => i.Member.Cik, StringComparer.Ordinal)
            .ThenBy(i => i.Member.Symbol ?? string.Empty, StringComparer.Ordinal))
        {
            outcomes.Add(EvaluateMember(input, faultTwoWired));
        }

        var duplicate = outcomes
            .GroupBy(o => (o.Member.Cik, o.Member.Symbol))
            .FirstOrDefault(g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new ArgumentException($"Member {duplicate.Key.Cik} appears more than once.", nameof(inputs));
        }

        var lines = CanonicalLines(outcomes, faultTwoWired);

        // Every evaluation input, and no volatile value: the digest changes exactly when what is judged changes.
        var inputsDigest = Sha256(string.Join('\n', outcomes.Select(o => o.InputLine)));

        return new GateSixFaultTwoResult(outcomes, faultTwoWired, lines, inputsDigest, Sha256(string.Join('\n', lines)));
    }

    private static GateSixMemberOutcome EvaluateMember(GateSixSeriesInput input, bool faultTwoWired)
    {
        var member = input.Member;

        // Exactly as the sealed review: only a ready member's symbol is looked up; anyone else holds nothing.
        var symbol = member.Ready ? member.Symbol : null;

        IReadOnlyList<ClosingPrice> closes = symbol is null ? [] : Ordered(input.Closes, member.Cik);
        IReadOnlyList<ShareSplit> splits = symbol is null ? [] : input.Splits;

        var closeDates = closes.Select(c => DateOnly.FromDateTime(c.SessionCloseUtc)).Distinct().ToList();

        List<DateOnly> sessions = symbol is null
            ? []
            : (input.Sessions ?? closeDates).Distinct().OrderBy(d => d).ToList();

        // A close is always a held session; a supplied session list that omits one is not the sealed review's.
        if (closeDates.Except(sessions).Any())
        {
            throw new ArgumentException(
                $"Member {member.Cik}: a close falls on a date the supplied sessions do not hold.", nameof(input));
        }

        var adjustment = SplitAdjustment.Apply(closes, splits, SplitAdjustment.DefaultMaxUnexplainedMove);

        var refused = adjustment.Refusal == SeriesRefusal.UnexplainedDiscontinuity;

        var verdict = CoverageEvaluation.Evaluate(
            member.Ready,
            sessions,
            member.SpanFrom,
            member.SpanTo,
            refusedAsDiscontinuous: faultTwoWired && refused,
            wasRequested: symbol is not null && input.WasRequested);

        GateSixFaultTwoEvent? faultTwo = null;

        if (faultTwoWired && refused)
        {
            var step = adjustment.Discontinuity
                ?? throw new InvalidOperationException(
                    $"Member {member.Cik}: SplitAdjustment refused the series as an unexplained discontinuity without "
                    + "the structured step. The refusal cannot be recorded, so no result is returned.");

            faultTwo = new GateSixFaultTwoEvent(
                member.Cik,
                symbol!,
                step.PreviousSessionDate,
                step.CurrentSessionDate,
                step.PreviousSessionCloseUtc,
                step.CurrentSessionCloseUtc,
                step.PreviousClose,
                step.CurrentClose,
                step.Move,
                step.MaxUnexplainedMove,
                adjustment.Explanation);

            // MustNotBeSilent: the refusal is a fault of exactly this kind, and it is recorded.
            if (!verdict.IsFault || !verdict.Faults.Contains(CoverageEvaluation.UnexplainedDiscontinuity))
            {
                throw new InvalidOperationException(
                    $"Member {member.Cik}: a discontinuity refusal did not become an unexplained-discontinuity fault.");
            }
        }

        var fingerprint = Fingerprint(sessions, closes, splits);

        var inputLine = string.Join('|',
            "input",
            member.Cik,
            member.Symbol ?? "-",
            member.Ready ? "ready" : "not-ready",
            Date(member.SpanFrom),
            Date(member.SpanTo),
            symbol is not null && input.WasRequested ? "requested" : "not-requested",
            fingerprint);

        return new GateSixMemberOutcome(member, verdict, adjustment.Refusal, faultTwo, fingerprint, inputLine);
    }

    private static List<ClosingPrice> Ordered(IReadOnlyList<ClosingPrice> closes, string cik)
    {
        var ordered = closes.OrderBy(c => c.SessionCloseUtc).ToList();

        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].SessionCloseUtc == ordered[i - 1].SessionCloseUtc)
            {
                throw new ArgumentException(
                    $"Member {cik}: two closes share the session instant {Instant(ordered[i].SessionCloseUtc)}. "
                    + "Inputs must be resolved one close per session, as the production reader resolves them.");
            }
        }

        return ordered;
    }

    private static List<string> CanonicalLines(IReadOnlyList<GateSixMemberOutcome> outcomes, bool faultTwoWired)
    {
        var lines = new List<string>
        {
            "result-kind=" + ResultKind,
            "rule=" + Rule + "@" + RuleVersion.ToString(CultureInfo.InvariantCulture),
            "unexplained-move.ratio=" + Number(SplitAdjustment.DefaultMaxUnexplainedMove),
            "unexplained-move.refusal=strictly-greater-than-ratio",
            "fault2.wired=" + (faultTwoWired ? "true" : "false"),
        };

        foreach (var o in outcomes)
        {
            lines.Add(string.Join('|',
                "member",
                o.Member.Cik,
                o.Member.Symbol ?? "-",
                o.Member.Ready ? "ready" : "not-ready",
                Date(o.Member.SpanFrom),
                Date(o.Member.SpanTo),
                o.Verdict.Sessions.ToString(CultureInfo.InvariantCulture),
                o.Verdict.Expected.ToString(CultureInfo.InvariantCulture),
                o.Verdict.IsFault ? "fault" : "no-fault",
                o.Verdict.Faults.Count == 0 ? "-" : string.Join(',', o.Verdict.Faults),
                o.Verdict.NotYetAcquired ? "not-yet-acquired" : "-",
                o.Refusal.ToString(),
                o.InputFingerprint));
        }

        foreach (var e in outcomes.Where(o => o.FaultTwo is not null).Select(o => o.FaultTwo!))
        {
            lines.Add(string.Join('|',
                "fault2",
                e.Cik,
                e.Symbol,
                Date(e.PreviousSessionDate),
                Date(e.CurrentSessionDate),
                Instant(e.PreviousSessionCloseUtc),
                Instant(e.CurrentSessionCloseUtc),
                Number(e.PreviousClose),
                Number(e.CurrentClose),
                Number(e.Move),
                Number(e.MaxUnexplainedMove),
                e.Reason));
        }

        return lines;
    }

    /// <summary>SHA-256 over the member's sessions, closes and splits, so a result names the exact data it judged.</summary>
    private static string Fingerprint(IReadOnlyList<DateOnly> sessions, IReadOnlyList<ClosingPrice> closes, IReadOnlyList<ShareSplit> splits)
    {
        var text = new StringBuilder();

        foreach (var d in sessions)
        {
            text.Append("session|").Append(Date(d)).Append('\n');
        }

        foreach (var c in closes)
        {
            text.Append("close|").Append(Instant(c.SessionCloseUtc)).Append('|').Append(Number(c.Close)).Append('\n');
        }

        foreach (var s in splits.OrderBy(s => s.EffectiveAtUtc))
        {
            text.Append("split|").Append(Instant(s.EffectiveAtUtc)).Append('|').Append(Number(s.Ratio)).Append('\n');
        }

        return Sha256(text.ToString());
    }

    public static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Instant(DateTime instant) => instant.ToString("O", CultureInfo.InvariantCulture);

    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
