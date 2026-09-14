using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Opportunities.Equity;

namespace AI.Investment.Api.Tests;

/// <summary>What the evaluation read, identified well enough to find and reproduce it.</summary>
/// <param name="Kind"><see cref="GateSixFaultTwoReport.StoreSource"/> or <see cref="GateSixFaultTwoReport.FixtureSource"/>.</param>
/// <param name="Description">What the inputs were, in words.</param>
/// <param name="Database">For a store evaluation, the database name the open connection reports. No password.</param>
/// <param name="Server">For a store evaluation, the server the open connection reports (host and port).</param>
/// <param name="MembershipIdentitySha256">SHA-256 of <c>artifacts/universe/identity-sample400.json</c> as read.</param>
/// <param name="MembershipManifestSha256">SHA-256 of <c>declarations/universe-sample400-2021-2026.json</c> as read.</param>
/// <param name="Counts">Store row counts and mapping diagnostics, by name. Provenance only, never part of a digest.</param>
/// <param name="ReadOnlySessionVerified">
/// For a store evaluation: the opened session was verified by <see cref="GateSixStoreTargetGuard.VerifySession"/> as the
/// explicit database on the explicit server with <c>transaction_read_only = on</c>. A store result is refused without it.
/// </param>
internal sealed record GateSixEvaluationSource(
    string Kind,
    string Description,
    string? Database,
    string? Server,
    string? MembershipIdentitySha256,
    string? MembershipManifestSha256,
    IReadOnlyList<KeyValuePair<string, long>> Counts,
    bool ReadOnlySessionVerified = false);

/// <summary>Where a Fault[2]-faithful evaluation came from, stated on the result itself.</summary>
/// <param name="EvaluatedAtUtc">When the evaluation ran. Provenance only: excluded from both digests.</param>
/// <param name="Source">What was read.</param>
/// <param name="DeclarationSha256">SHA-256 of <c>declarations/coverage-gate6.json</c> at evaluation.</param>
/// <param name="CoverageEvaluationSha256">SHA-256 of <c>CoverageEvaluation.cs</c> at evaluation.</param>
/// <param name="SplitAdjustmentSha256">SHA-256 of <c>SplitAdjustment.cs</c> at evaluation.</param>
/// <param name="SealedRecordSha256">SHA-256 of the sealed <c>post-batch-review.md</c>, referenced and never replaced.</param>
internal sealed record GateSixEvaluationContext(
    DateTime EvaluatedAtUtc,
    GateSixEvaluationSource Source,
    string DeclarationSha256,
    string CoverageEvaluationSha256,
    string SplitAdjustmentSha256,
    string SealedRecordSha256);

/// <summary>A result that has passed every check and been rendered, but not yet written.</summary>
internal sealed record GateSixPreparedResult(string MarkdownPath, string JsonPath, string Markdown, string Json);

/// <summary>
/// Checks, renders and writes a Fault[2]-faithful Gate 6 evaluation as a new, immutable, timestamped result.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every check before any byte is written.</strong> <see cref="Prepare"/> verifies the contract identity, the
/// sealed declaration and sealed record identities, the source identity, that Fault[2] is wired and that no refusal
/// is silent, renders both documents and refuses any existing target - and writes nothing. <see cref="Commit"/> only
/// creates the two new files. A result that fails a check never reaches disk.
/// </para>
/// <para>
/// <strong>Never the sealed record.</strong> The sealed 24 / 130 result lives in <c>post-batch-review.md</c>. Outputs
/// are named <c>gate6-v1-fault2-faithful-evaluation-&lt;UTC stamp&gt;</c>, created with <see cref="FileMode.CreateNew"/>,
/// and never overwrite anything.
/// </para>
/// </remarks>
internal static class GateSixFaultTwoReport
{
    public const string SealedRecordFileName = "post-batch-review.md";

    public const string DeclarationFileName = "coverage-gate6.json";

    public const string FilePrefix = "gate6-v1-fault2-faithful-evaluation-";

    /// <summary>The sealed Gate 6 declaration, as F6v's contract binds it (<c>binds.gate6-declaration-sha256</c>).</summary>
    public const string SealedDeclarationSha256 = "23a4db2c5cadded0e030fced47457e3e461fc536fbf45580a761074e987f53d9";

    /// <summary>The sealed historical Gate 6 result record (24 fault members / 130 events), written 2026-09-05.</summary>
    public const string SealedRecordSha256 = "bd76c0f83a757b38fbf5830211d55c5cd0482133911c20be436237bb9ca3dcb0";

    public const string StoreSource = "store";

    public const string FixtureSource = "fixture";

    public static string Stamp(DateTime evaluatedAtUtc) =>
        evaluatedAtUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    public static (string Markdown, string Json) FileNames(DateTime evaluatedAtUtc) =>
        (FilePrefix + Stamp(evaluatedAtUtc) + ".md", FilePrefix + Stamp(evaluatedAtUtc) + ".json");

    /// <summary>Runs every check and renders both documents. Writes nothing.</summary>
    public static GateSixPreparedResult Prepare(string directory, GateSixFaultTwoResult result, GateSixEvaluationContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        Validate(result, context);

        var (mdName, jsonName) = FileNames(context.EvaluatedAtUtc);

        foreach (var name in new[] { mdName, jsonName })
        {
            if (string.Equals(name, SealedRecordFileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, DeclarationFileName, StringComparison.OrdinalIgnoreCase)
                || !name.StartsWith(FilePrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"'{name}' is not a new-result name.");
            }
        }

        var mdPath = Path.Combine(directory, mdName);
        var jsonPath = Path.Combine(directory, jsonName);

        if (File.Exists(mdPath) || File.Exists(jsonPath))
        {
            throw new IOException($"A result for {Stamp(context.EvaluatedAtUtc)} already exists; results are never overwritten.");
        }

        return new GateSixPreparedResult(mdPath, jsonPath, Markdown(result, context), Json(result, context));
    }

    /// <summary>Creates the two new files of a prepared result. Never overwrites.</summary>
    public static void Commit(GateSixPreparedResult prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        CreateNew(prepared.MarkdownPath, prepared.Markdown);
        CreateNew(prepared.JsonPath, prepared.Json);
    }

    public static (string MarkdownPath, string JsonPath) WriteNew(
        string directory,
        GateSixFaultTwoResult result,
        GateSixEvaluationContext context)
    {
        var prepared = Prepare(directory, result, context);
        Commit(prepared);
        return (prepared.MarkdownPath, prepared.JsonPath);
    }

    public static string Markdown(GateSixFaultTwoResult result, GateSixEvaluationContext context)
    {
        Validate(result, context);

        var md = new StringBuilder();
        md.AppendLine("# Gate 6 V1 — Fault[2]-faithful evaluation (NEW RESULT)");
        md.AppendLine();
        md.AppendLine("**This is a new Gate 6 evaluation. It is not, and does not replace, the sealed historical result** in");
        md.AppendLine(Inv($"`artifacts/verify/{SealedRecordFileName}` (SHA-256 `{context.SealedRecordSha256}`), which is referenced only."));
        md.AppendLine("The sealed declaration is unchanged; Fault[2] is evaluated as sealed, with `refusedAsDiscontinuous` computed by");
        md.AppendLine("`SplitAdjustment.Apply` over each member's stored closes and stored splits.");
        md.AppendLine();
        md.AppendLine("## Identity");
        md.AppendLine();
        md.AppendLine("| | |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(Inv($"| Result kind | `{GateSixFaultTwoEvaluation.ResultKind}` |"));
        md.AppendLine(Inv($"| Rule | `{GateSixFaultTwoEvaluation.Rule}` version {GateSixFaultTwoEvaluation.RuleVersion} |"));
        md.AppendLine(Inv($"| Declaration SHA-256 | `{context.DeclarationSha256}` |"));
        md.AppendLine(Inv($"| `CoverageEvaluation.cs` SHA-256 | `{context.CoverageEvaluationSha256}` |"));
        md.AppendLine(Inv($"| `SplitAdjustment.cs` SHA-256 | `{context.SplitAdjustmentSha256}` |"));
        md.AppendLine(Inv($"| Evaluated at (UTC) | `{context.EvaluatedAtUtc.ToString("O", CultureInfo.InvariantCulture)}` |"));
        md.AppendLine(Inv($"| Source kind | `{context.Source.Kind}` |"));
        md.AppendLine(Inv($"| Source | {context.Source.Description} |"));
        md.AppendLine(Inv($"| Database | `{context.Source.Database ?? "-"}` |"));
        md.AppendLine(Inv($"| Server | `{context.Source.Server ?? "-"}` |"));
        md.AppendLine(Inv($"| Membership identity SHA-256 | `{context.Source.MembershipIdentitySha256 ?? "-"}` |"));
        md.AppendLine(Inv($"| Membership manifest SHA-256 | `{context.Source.MembershipManifestSha256 ?? "-"}` |"));
        md.AppendLine(Inv($"| Read-only session verified | {(context.Source.ReadOnlySessionVerified ? "yes" : "no")} |"));
        md.AppendLine(Inv($"| Inputs digest | `{result.InputsDigest}` |"));
        md.AppendLine(Inv($"| Result digest | `{result.ResultDigest}` |"));

        foreach (var count in context.Source.Counts)
        {
            md.AppendLine(Inv($"| Source count: {count.Key} | {count.Value} |"));
        }

        md.AppendLine();
        md.AppendLine("## Counts");
        md.AppendLine();
        md.AppendLine("| Measure | Value |");
        md.AppendLine("| --- | ---: |");

        foreach (var (name, value) in Counts(result))
        {
            md.AppendLine(Inv($"| {name} | {value} |"));
        }

        md.AppendLine();
        md.AppendLine("## Fault[2] coverage events");
        md.AppendLine();

        if (result.FaultTwoEvents == 0)
        {
            md.AppendLine("None: no stored series was refused by `SplitAdjustment` as an unexplained discontinuity.");
        }
        else
        {
            md.AppendLine("| CIK | Symbol | Session 1 | Session 2 | Close 1 (restated) | Close 2 (restated) | Move | Reason |");
            md.AppendLine("| --- | --- | --- | --- | ---: | ---: | ---: | --- |");

            foreach (var e in result.Members.Where(m => m.FaultTwo is not null).Select(m => m.FaultTwo!))
            {
                md.AppendLine(Inv($"| `{e.Cik}` | `{e.Symbol}` | {e.PreviousSessionDate:yyyy-MM-dd} | {e.CurrentSessionDate:yyyy-MM-dd} | {e.PreviousClose} | {e.CurrentClose} | {e.Move} | {e.Reason} |"));
            }
        }

        md.AppendLine();
        md.AppendLine("## Member faults");
        md.AppendLine();
        md.AppendLine("| CIK | Symbol | Faults | Sessions | Expected | Refusal | Reason |");
        md.AppendLine("| --- | --- | --- | ---: | ---: | --- | --- |");

        foreach (var m in result.Members.Where(m => m.Verdict.IsFault))
        {
            md.AppendLine(Inv($"| `{m.Member.Cik}` | `{m.Member.Symbol ?? "-"}` | {string.Join(", ", m.Verdict.Faults.Distinct(StringComparer.Ordinal))} | {m.Verdict.Sessions} | {m.Verdict.Expected} | {m.Refusal} | {m.Verdict.Reason} |"));
        }

        md.AppendLine();
        md.AppendLine("## Canonical lines");
        md.AppendLine();
        md.AppendLine("The result digest is SHA-256 over these lines joined by LF. The inputs digest is SHA-256 over the member");
        md.AppendLine("input lines (CIK, symbol, readiness, span, request state and the fingerprint of sessions, closes and splits)");
        md.AppendLine("joined by LF; the evaluation time and the source counts are in neither.");
        md.AppendLine();
        md.AppendLine("```");

        foreach (var line in result.CanonicalLines)
        {
            md.AppendLine(line);
        }

        md.AppendLine("```");

        return md.ToString();
    }

    public static string Json(GateSixFaultTwoResult result, GateSixEvaluationContext context)
    {
        Validate(result, context);

        var document = new
        {
            ResultKind = GateSixFaultTwoEvaluation.ResultKind,
            IsSealedHistoricalResult = false,
            ReplacesSealedResult = false,
            SealedRecord = new { File = "artifacts/verify/" + SealedRecordFileName, Sha256 = context.SealedRecordSha256 },
            Rule = GateSixFaultTwoEvaluation.Rule,
            RuleVersion = GateSixFaultTwoEvaluation.RuleVersion,
            context.DeclarationSha256,
            context.CoverageEvaluationSha256,
            context.SplitAdjustmentSha256,
            EvaluatedAtUtc = context.EvaluatedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            Source = new
            {
                context.Source.Kind,
                context.Source.Description,
                context.Source.Database,
                context.Source.Server,
                context.Source.MembershipIdentitySha256,
                context.Source.MembershipManifestSha256,
                context.Source.ReadOnlySessionVerified,
                Counts = context.Source.Counts.Select(c => new { Name = c.Key, c.Value }),
            },
            result.InputsDigest,
            result.ResultDigest,
            Counts = Counts(result).Select(c => new { c.Name, c.Value }),
            FaultTwoEvents = result.Members.Where(m => m.FaultTwo is not null).Select(m => m.FaultTwo!).Select(e => new
            {
                e.Cik,
                e.Symbol,
                PreviousSessionDate = e.PreviousSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                CurrentSessionDate = e.CurrentSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                PreviousSessionCloseUtc = e.PreviousSessionCloseUtc.ToString("O", CultureInfo.InvariantCulture),
                CurrentSessionCloseUtc = e.CurrentSessionCloseUtc.ToString("O", CultureInfo.InvariantCulture),
                PreviousClose = e.PreviousClose.ToString(CultureInfo.InvariantCulture),
                CurrentClose = e.CurrentClose.ToString(CultureInfo.InvariantCulture),
                Move = e.Move.ToString(CultureInfo.InvariantCulture),
                MaxUnexplainedMove = e.MaxUnexplainedMove.ToString(CultureInfo.InvariantCulture),
                e.Reason,
            }),
            MemberFaults = result.Members.Where(m => m.Verdict.IsFault).Select(m => new
            {
                m.Member.Cik,
                m.Member.Symbol,
                Faults = m.Verdict.Faults,
                m.Verdict.Sessions,
                m.Verdict.Expected,
                Refusal = m.Refusal.ToString(),
                m.Verdict.Reason,
                m.InputFingerprint,
            }),
            MemberInputLines = result.Members.Select(m => m.InputLine),
            result.CanonicalLines,
        };

        return JsonSerializer.Serialize(document, JsonOptions);
    }

    /// <summary>Every fail-closed check a result must pass before it may be rendered or written.</summary>
    public static void Validate(GateSixFaultTwoResult result, GateSixEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Source);

        // Contract identity: the sealed rule, its version and the executable tolerance it inherits.
        if (GateSixFaultTwoEvaluation.ResultKind != "gate6-v1-fault2-faithful-evaluation"
            || GateSixFaultTwoEvaluation.Rule != "gate6-coverage"
            || GateSixFaultTwoEvaluation.RuleVersion != 1
            || SplitAdjustment.DefaultMaxUnexplainedMove != 0.5m
            || !result.CanonicalLines.Take(5).SequenceEqual(
            [
                "result-kind=gate6-v1-fault2-faithful-evaluation",
                "rule=gate6-coverage@1",
                "unexplained-move.ratio=0.5",
                "unexplained-move.refusal=strictly-greater-than-ratio",
                "fault2.wired=true",
            ]))
        {
            throw new InvalidOperationException("The result does not carry the Gate 6 V1 Fault[2] contract identity.");
        }

        if (!result.FaultTwoWired)
        {
            throw new InvalidOperationException("An unwired evaluation is not a Fault[2]-faithful Gate 6 evaluation and is never rendered.");
        }

        if (result.SilentRefusals != 0 || result.FaultTwoEvents != result.DiscontinuityRefusals
            || result.UnexplainedDiscontinuityMembers != result.FaultTwoEvents)
        {
            throw new InvalidOperationException("MustNotBeSilent: every discontinuity refusal must be one recorded event and one fault.");
        }

        if (result.ResultDigest != GateSixFaultTwoEvaluation.Sha256(string.Join('\n', result.CanonicalLines))
            || result.InputsDigest != GateSixFaultTwoEvaluation.Sha256(string.Join('\n', result.Members.Select(m => m.InputLine))))
        {
            throw new InvalidOperationException("The result's digests do not match its own lines.");
        }

        // The sealed identities this evaluation stands beside.
        if (context.DeclarationSha256 != SealedDeclarationSha256)
        {
            throw new InvalidOperationException("The Gate 6 declaration is not the sealed one; no result is written against it.");
        }

        if (context.SealedRecordSha256 != SealedRecordSha256)
        {
            throw new InvalidOperationException("The sealed historical result is not the recorded one; no result is written beside it.");
        }

        if (!IsSha256(context.CoverageEvaluationSha256) || !IsSha256(context.SplitAdjustmentSha256))
        {
            throw new InvalidOperationException("The evaluator and adjuster source hashes must be stated.");
        }

        if (context.EvaluatedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new InvalidOperationException("The evaluation instant must be UTC.");
        }

        // Source identity: a store evaluation must say exactly what it read.
        var source = context.Source;

        if (source.Kind == StoreSource)
        {
            if (string.IsNullOrWhiteSpace(source.Database) || string.IsNullOrWhiteSpace(source.Server)
                || !IsSha256(source.MembershipIdentitySha256) || !IsSha256(source.MembershipManifestSha256)
                || source.Counts.Count == 0)
            {
                throw new InvalidOperationException(
                    "A store evaluation must state its database, server, membership input hashes and store counts.");
            }

            if (!source.ReadOnlySessionVerified)
            {
                throw new InvalidOperationException(
                    "A store evaluation must come from a session verified as the explicit target with read-only transactions.");
            }
        }
        else if (source.Kind != FixtureSource)
        {
            throw new InvalidOperationException($"Unknown source kind '{source.Kind}'.");
        }
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void CreateNew(string path, string text)
    {
        // FileMode.CreateNew: an existing result is never overwritten, including an earlier run at the same second.
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static List<(string Name, int Value)> Counts(GateSixFaultTwoResult r) =>
    [
        ("Members", r.MemberCount),
        ("Acquisition-ready members", r.Acquirable),
        ("Members holding a series", r.WithSeries),
        ("Fault members", r.FaultMembers),
        ("Fault events", r.FaultEvents),
        ("no-series members", r.NoSeriesMembers),
        ("no-series events", r.NoSeriesEvents),
        ("interior-gap members", r.InteriorGapMembers),
        ("interior-gap events", r.InteriorGapEvents),
        ("unexplained-discontinuity members", r.UnexplainedDiscontinuityMembers),
        ("unexplained-discontinuity events", r.UnexplainedDiscontinuityEvents),
        ("Fault[2] coverage events recorded", r.FaultTwoEvents),
        ("SplitAdjustment discontinuity refusals", r.DiscontinuityRefusals),
        ("Silent refusals", r.SilentRefusals),
        ("Unusable split ratio (reported, not a fault)", r.UnusableSplitRatio),
        ("Not yet acquired (pending, not a fault)", r.NotYetAcquired),
        ("Passes with acquisition incomplete (1 = yes)", r.PassesWithAcquisitionIncomplete ? 1 : 0),
        ("Passes with acquisition complete (1 = yes)", r.PassesWithAcquisitionComplete ? 1 : 0),
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string Inv(FormattableString text) => FormattableString.Invariant(text);
}
