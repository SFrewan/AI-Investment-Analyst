using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Infrastructure.Normalization;

namespace AI.Investment.Tools.Dom4fIdentity;

/// <summary>One filing DOM-4F is authorised to request, and the question it answers.</summary>
internal sealed record PlannedRequest(
    string VendorSymbol,
    string Cik,
    string Accession,
    string Document,
    string Form,
    DateOnly FilingDate,
    string Side,
    DateOnly ForEvent,
    string Question);

internal static class Program
{
    /// <summary>The independent stop, above whatever the sealed plan computes for itself.</summary>
    internal const int HardDispatchCeiling = 80;

    /// <summary>At most this many documents for any one member, so no issuer's history is trawled.</summary>
    internal const int PerMemberRequestCeiling = 4;

    /// <summary>The instant every claim this stage reads is observed at. Fixed, so declarations reproduce.</summary>
    internal static readonly DateTime ObservedAtUtc = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    internal const string GapDeclaration = "declarations/security-identity-gap-dom4f-gate6.json";

    internal const string TargetDeclaration = "declarations/security-identity-acquisition-dom4f-gate6-gap.json";

    private static async Task<int> Main(string[] args)
    {
        var mode = args.FirstOrDefault(argument => argument is "--held" or "--acquire" or "--rebuild" or "--manifest");
        var repository = Path.GetFullPath(Value(args, "--repository") ?? Directory.GetCurrentDirectory());
        var externalRoot = Value(args, "--external-root");

        Console.WriteLine("dom4f-identity: Gate 6-relevant identity gap. No EODHD. No recovery. No ticker lookup.");

        if (mode is null || externalRoot is null)
        {
            Console.WriteLine("usage: dom4f-identity --held --repository <root> --external-root <path>");
            Console.WriteLine("       dom4f-identity --acquire --repository <root> --external-root <path> [--execute]");

            return 2;
        }

        if (!Directory.Exists(externalRoot))
        {
            Console.WriteLine("STOPPING. The external durable root does not exist. Nothing is read and nothing is fetched.");

            return 3;
        }

        return mode switch
        {
            "--held" => await HeldAsync(repository, externalRoot),
            "--rebuild" => await Acquire.RebuildAsync(repository, externalRoot),
            "--manifest" => await Manifest.RunAsync(repository, externalRoot),
            _ => await Acquire.RunAsync(repository, externalRoot, args.Contains("--execute")),
        };
    }

    internal static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    // ---- the held pass, and the sealed plan it produces ----------------------------------------------------------

    private static async Task<int> HeldAsync(string repository, string externalRoot)
    {
        var candidates = Gap.Candidates(repository);
        var members = Gap.Members(repository, candidates);

        var resolvedGlobal = candidates.Count(candidate => candidate.Resolved);
        var unresolvedGlobal = candidates.Count - resolvedGlobal;
        var sealedCandidates = candidates.Where(candidate => candidate.InSealedUniverse).ToList();
        var outside = candidates.Where(candidate => !candidate.InSealedUniverse).ToList();

        Console.WriteLine();
        Console.WriteLine("=== 3. global versus Gate 6-relevant coverage ===");
        Console.WriteLine($"  candidates                     : {candidates.Count}");
        Console.WriteLine($"  ResolvedGlobal                 : {resolvedGlobal}");
        Console.WriteLine($"  UnresolvedGlobal               : {unresolvedGlobal}");
        Console.WriteLine($"  sealed-universe candidates     : {sealedCandidates.Count}");
        Console.WriteLine($"  ResolvedInSealedUniverse       : {sealedCandidates.Count(candidate => candidate.Resolved)}");
        Console.WriteLine($"  UnresolvedInSealedUniverse     : {sealedCandidates.Count(candidate => !candidate.Resolved)}");
        Console.WriteLine($"  UnresolvedOutsideSealedUniverse: {outside.Count(candidate => !candidate.Resolved)}");
        Console.WriteLine($"  AffectedMembers                : {members.Count}");
        Console.WriteLine($"  OutsideUniverseDeferred        : "
            + string.Join(", ", outside.Select(candidate => candidate.VendorSymbol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

        Console.WriteLine();
        Console.WriteLine("=== 7. held-evidence pass ===");

        var readings = new List<MemberReading>();


        foreach (var member in members)
        {
            var reading = Held.ReadMember(externalRoot, member, ObservedAtUtc);

            readings.Add(reading);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  {member.VendorSymbol,-10} events={member.UnresolvedEvents.Count} docs={member.HeldDocuments.Count,-2} "
                + $"prior={member.PriorOutcome,-30} -> {reading.Classification,-38} {reading.Disposition}"));

            foreach (var verdict in reading.Verdicts)
            {
                Console.WriteLine($"      {Gap.Text(verdict.EventDate)}  {(verdict.Proven ? "PROVEN " : "unproven")}  {verdict.Detail}");
            }
        }

        // ---- 16-18. the sealed target population -----------------------------------------------------------------

        var requests = new List<PlannedRequest>();
        var submissions = Gap.Submissions(repository);
        var planned = new List<MemberReading>();

        foreach (var reading in readings)
        {
            if (reading.Disposition != "NetworkEligible")
            {
                planned.Add(reading);

                continue;
            }

            var member = reading.Member;

            if (!submissions.TryGetValue(member.Cik, out var index))
            {
                planned.Add(reading with
                {
                    Classification = "NoRelevantFiling",
                    Disposition = "SettledRefusal",
                    DispositionDetail = "no submissions index is held for this issuer, so no filing pointer exists to plan from",
                });

                continue;
            }

            var filings = Held.Filings(externalRoot, index);
            var heldAccessions = member.HeldDocuments.Select(document => document.Accession).ToHashSet(StringComparer.Ordinal);
            var reachable = filings.Count == 0 ? DateOnly.MaxValue : filings.Min(filing => filing.FilingDate);
            var forMember = new List<PlannedRequest>();
            var unreachable = new List<string>();

            var refined = new List<EventVerdict>();

            foreach (var verdict in reading.Verdicts)
            {
                if (verdict.Proven || Held.IsSettled(verdict))
                {
                    refined.Add(verdict);

                    continue;
                }

                // A held statement already on this side is a floor: a filing further from the event
                // than one the issuer has already made cannot improve the bound, so it is not sent.
                var statedBefore = reading.AllClaims
                    .Where(claim => claim.FilingDate <= verdict.EventDate)
                    .Select(claim => (DateOnly?)claim.FilingDate)
                    .DefaultIfEmpty(null)
                    .Max();

                var statedAfter = reading.AllClaims
                    .Where(claim => claim.FilingDate >= verdict.EventDate)
                    .Select(claim => (DateOnly?)claim.FilingDate)
                    .DefaultIfEmpty(null)
                    .Min();

                var before = verdict.Earlier is not null ? null : filings
                    .Where(filing => filing.FilingDate <= verdict.EventDate
                        && !heldAccessions.Contains(filing.Accession)
                        && (statedBefore is null || filing.FilingDate > statedBefore))
                    .OrderByDescending(filing => filing.FilingDate)
                    .FirstOrDefault();

                var after = verdict.Later is not null ? null : filings
                    .Where(filing => filing.FilingDate >= verdict.EventDate
                        && !heldAccessions.Contains(filing.Accession)
                        && (statedAfter is null || filing.FilingDate < statedAfter))
                    .OrderBy(filing => filing.FilingDate)
                    .FirstOrDefault();

                // An interval needs both ends. A request that could only ever supply one is not sent:
                // it would cost a dispatch and still leave the event exactly as unproven as it is now.
                if ((verdict.Earlier is null && before is null) || (verdict.Later is null && after is null))
                {
                    var nearest = reading.AllClaims
                        .Where(claim => claim.FilingDate <= verdict.EventDate)
                        .OrderByDescending(claim => claim.FilingDate)
                        .FirstOrDefault();

                    // The issuer's own most recent statement before the event named a different
                    // instrument, and nothing closer can be asked for. That is a rename, and a rename
                    // is DOM-4C's contract rather than this one's.
                    if (verdict.Earlier is null && nearest is not null)
                    {
                        refined.Add(verdict with
                        {
                            Outcome = "SymbolChangedWithoutContinuity",
                            Detail = $"the issuer's latest statement before the event, on {Gap.Text(nearest.FilingDate)}, "
                                + $"names {nearest.TradingSymbol}; no held or requestable filing on that side names this "
                                + "symbol, and continuity is a separate contract",
                        });

                        unreachable.Add(Gap.Text(verdict.EventDate) + " (the issuer said "
                            + nearest.TradingSymbol + " immediately before it)");

                        continue;
                    }

                    refined.Add(verdict);

                    unreachable.Add(Gap.Text(verdict.EventDate)
                        + (verdict.EventDate < reachable
                            ? " (the held submissions page begins " + Gap.Text(reachable) + ", after the event)"
                            : " (no cover-bearing filing exists on the missing side)"));

                    continue;
                }

                refined.Add(verdict);

                Add(forMember, member, before, "earlier", verdict.EventDate,
                    "the nearest cover-bearing filing on or before the event, to give the interval a lower bound");

                Add(forMember, member, after, "later", verdict.EventDate,
                    "the nearest cover-bearing filing on or after the event, to give the interval an upper bound");
            }

            var refinedReading = reading with { Verdicts = refined };

            var capped = forMember
                .GroupBy(request => request.Accession, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(request => request.FilingDate)
                .Take(PerMemberRequestCeiling)
                .ToList();

            if (capped.Count == 0)
            {
                var archive = Held.OlderArchives(externalRoot, index)
                    .FirstOrDefault(entry => refinedReading.Verdicts
                        .Any(verdict => !verdict.Proven && verdict.EventDate >= entry.From && verdict.EventDate <= entry.To));

                planned.Add(refinedReading with
                {
                    Classification = refinedReading.Verdicts.Any(verdict => verdict.Proven)
                        ? "PartiallyProvenSomeEvents"
                        : refinedReading.Verdicts
                            .Select(verdict => verdict.Outcome)
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal)
                            .First(),
                    Disposition = "SettledRefusal",
                    DispositionDetail = "no authorised request could complete an interval: "
                        + string.Join("; ", unreachable)
                        + (archive.Name is null
                            ? string.Empty
                            : $". The pointer lies in the issuer's older submissions archive {archive.Name}, which the "
                                + "SEC connector has no endpoint for; adding one is a successor stage's decision, not this one's"),
                });

                continue;
            }

            requests.AddRange(capped);

            planned.Add(unreachable.Count == 0
                ? refinedReading
                : refinedReading with
                {
                    DispositionDetail = refinedReading.DispositionDetail
                        + "; unreachable even with a request: " + string.Join("; ", unreachable),
                });
        }

        readings = planned;

        var total = requests.Count;

        Console.WriteLine();
        Console.WriteLine("=== 16-18. sealed plan ===");
        Console.WriteLine($"  HeldEvidenceIdentityProven : {readings.Count(reading => reading.Disposition == "HeldEvidenceIdentityProven")}");
        Console.WriteLine($"  SettledRefusals            : {readings.Count(reading => reading.Disposition == "SettledRefusal")}");
        Console.WriteLine($"  NetworkEligibleMembers     : {readings.Count(reading => reading.Disposition == "NetworkEligible")}");
        Console.WriteLine($"  filing documents           : {requests.Count}");
        Console.WriteLine($"  MaximumAuthorisedDispatches: {total} (hard ceiling {HardDispatchCeiling})");

        foreach (var request in requests)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"    {request.VendorSymbol,-10} {request.Side,-7} {Gap.Text(request.ForEvent)} -> {request.Form,-6} "
                + $"{Gap.Text(request.FilingDate)} {request.Accession} {request.Document}"));
        }

        if (total > HardDispatchCeiling)
        {
            Console.WriteLine($"STOPPING. The sealed plan needs {total} dispatches against a hard ceiling of {HardDispatchCeiling}.");

            return 4;
        }

        await WriteGapAsync(repository, candidates, members, readings, outside);
        await WriteTargetsAsync(repository, readings, requests, total);

        return 0;
    }

    private static void Add(
        List<PlannedRequest> planned,
        MemberGap member,
        Held.IndexedFiling? filing,
        string side,
        DateOnly forEvent,
        string question)
    {
        if (filing is null)
        {
            return;
        }

        planned.Add(new PlannedRequest(
            member.VendorSymbol,
            member.Cik,
            filing.Accession,
            filing.Document,
            filing.Form,
            filing.FilingDate,
            side,
            forEvent,
            question));
    }

    // ---- declarations --------------------------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal static async Task WriteAsync(string repository, string relative, object payload)
    {
        var path = Path.Combine(repository, relative.Replace('/', Path.DirectorySeparatorChar));

        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, Indented) + Environment.NewLine);

        Console.WriteLine($"  wrote {relative}");
    }

    private static async Task WriteGapAsync(
        string repository,
        IReadOnlyList<Candidate> candidates,
        IReadOnlyList<MemberGap> members,
        IReadOnlyList<MemberReading> readings,
        IReadOnlyList<Candidate> outside)
    {
        var sealedCandidates = candidates.Where(candidate => candidate.InSealedUniverse).ToList();

        var baseline = new StringBuilder();

        baseline.Append("dom4f-global-identity-baseline@1").Append('\n');
        baseline.Append(candidates.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        baseline.Append(string.Join('\n', candidates.Select(candidate => string.Join(
            '\t',
            candidate.VendorSymbol,
            Gap.Text(candidate.EventDate),
            candidate.Resolved ? "resolved" : "unresolved"))));

        var gapDigestText = new StringBuilder();

        gapDigestText.Append("dom4f-gate6-relevant-gap@1").Append('\n');
        gapDigestText.Append(sealedCandidates.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        gapDigestText.Append(string.Join('\n', sealedCandidates.Select(candidate => string.Join(
            '\t',
            candidate.VendorSymbol,
            Gap.Text(candidate.EventDate),
            candidate.MemberCik ?? "-",
            candidate.Resolved ? "resolved" : "unresolved"))));

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "security-identity-gap-dom4f-gate6@1",
            ["Stage"] = "DOM-4F",
            ["StartingCommit"] = "b660d9941525e9c755b829f46e85b00bd0ae2151",
            ["Purpose"] = "Separate the global known-split identity gap from the Gate 6-relevant one, and classify "
                + "every sealed-universe refusal by a factual reason rather than by 'unresolved'.",
            ["TotalCandidates"] = candidates.Count,
            ["ResolvedGlobal"] = candidates.Count(candidate => candidate.Resolved),
            ["UnresolvedGlobal"] = candidates.Count(candidate => !candidate.Resolved),
            ["AmbiguousGlobal"] = 0,
            ["SealedUniverseCandidates"] = sealedCandidates.Count,
            ["ResolvedInSealedUniverse"] = sealedCandidates.Count(candidate => candidate.Resolved),
            ["UnresolvedInSealedUniverse"] = sealedCandidates.Count(candidate => !candidate.Resolved),
            ["UnresolvedOutsideSealedUniverse"] = outside.Count(candidate => !candidate.Resolved),
            ["AffectedMembers"] = members.Count,
            ["MembershipRule"] = "a candidate belongs to the sealed universe when its vendor symbol equals a member's "
                + "ticker upper-cased with '.US' appended unless the ticker already carries a market suffix - the "
                + "universe's own AcquisitionPlanning.SymbolFor rule",
            ["OutsideUniverseDeferred"] = outside
                .Where(candidate => !candidate.Resolved)
                .Select(candidate => candidate.VendorSymbol)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList(),
            ["OutsideUniverseNote"] = "Not DOM-4F targets and not looked up. Their identity debt is not retired; it "
                + "simply does not block the sealed-400 Gate 6 cutover question.",
            ["BaselineDigestRule"] = "SHA-256, lower-case hex, over UTF-8 bytes of: the literal "
                + "\"dom4f-global-identity-baseline@1\", the candidate count in decimal, then one line per candidate "
                + "ordered by VendorSymbol then EventDate of VendorSymbol, EventDate and resolved/unresolved separated "
                + "by tabs. Lines joined with \"\\n\", no trailing newline.",
            ["DOM4FGlobalIdentityBaselineDigest"] = Gap.Digest(baseline.ToString()),
            ["GapDigestRule"] = "SHA-256, lower-case hex, over UTF-8 bytes of: the literal "
                + "\"dom4f-gate6-relevant-gap@1\", the sealed-universe candidate count in decimal, then one line per "
                + "candidate ordered by VendorSymbol then EventDate of VendorSymbol, EventDate, member CIK and "
                + "resolved/unresolved separated by tabs. Lines joined with \"\\n\", no trailing newline.",
            ["DOM4FGate6RelevantGapDigest"] = Gap.Digest(gapDigestText.ToString()),
            ["ReasonDistribution"] = readings
                .GroupBy(reading => reading.Classification, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Reason"] = group.Key,
                    ["Members"] = group.Count(),
                    ["Candidates"] = group.Sum(reading => reading.Member.UnresolvedEvents.Count),
                    ["Symbols"] = group.Select(reading => reading.Member.VendorSymbol).Order(StringComparer.Ordinal).ToList(),
                })
                .ToList(),
            ["Members"] = readings.Select(reading => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["VendorSymbol"] = reading.Member.VendorSymbol,
                ["VendorTicker"] = reading.Member.VendorTicker,
                ["Cik"] = reading.Member.Cik,
                ["IssuerNameAtSeal"] = reading.Member.IssuerName,
                ["UnresolvedEvents"] = reading.Member.UnresolvedEvents.Select(Gap.Text).ToList(),
                ["PriorOutcome"] = reading.Member.PriorOutcome,
                ["PriorRefusalDetail"] = reading.Member.PriorRefusalDetail,
                ["PriorContinuityOutcome"] = reading.Member.PriorContinuityOutcome,
                ["IssuerStatedSymbolAtAnchors"] = reading.Member.IssuerStatedSymbolAtAnchors,
                ["HeldDocuments"] = reading.Readings.Select(document => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Form"] = document.Document.Form,
                    ["FilingDate"] = Gap.Text(document.Document.FilingDate),
                    ["Accession"] = document.Document.Accession,
                    ["Document"] = document.Document.Document,
                    ["Sha256"] = document.Document.Sha256,
                    ["AcquiredBy"] = document.Document.Stage,
                    ["ExtractionContract"] = document.Contract.ToString(),
                    ["TableRefusal"] = document.TableRefusal.ToString(),
                    ["Conflicted"] = document.Conflicted,
                    ["Detail"] = document.Detail,
                    ["Rows"] = document.Claims.Select(claim => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["SecurityTitle"] = claim.SecurityTitle,
                        ["TradingSymbol"] = claim.TradingSymbol,
                        ["Exchange"] = claim.Exchange,
                        ["ClassMember"] = claim.ClassMember,
                    }).ToList(),
                }).ToList(),
                ["EventVerdicts"] = reading.Verdicts.Select(verdict => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["EventDate"] = Gap.Text(verdict.EventDate),
                    ["ProvenFromHeldEvidence"] = verdict.Proven,
                    ["Outcome"] = verdict.Outcome,
                    ["Detail"] = verdict.Detail,
                    ["EarlierAnchor"] = verdict.Earlier is null ? null : Gap.Text(verdict.Earlier.FilingDate),
                    ["LaterAnchor"] = verdict.Later is null ? null : Gap.Text(verdict.Later.FilingDate),
                }).ToList(),
                ["Classification"] = reading.Classification,
                ["Disposition"] = reading.Disposition,
                ["DispositionDetail"] = reading.DispositionDetail,
            }).ToList(),
        };

        await WriteAsync(repository, GapDeclaration, payload);
    }

    private static async Task WriteTargetsAsync(
        string repository,
        IReadOnlyList<MemberReading> readings,
        IReadOnlyList<PlannedRequest> requests,
        int total)
    {
        var manifest = new StringBuilder();

        manifest.Append("dom4f-target-manifest@1").Append('\n');
        manifest.Append(total.ToString(CultureInfo.InvariantCulture)).Append('\n');
        manifest.Append(string.Join('\n', requests
            .OrderBy(request => request.VendorSymbol, StringComparer.Ordinal)
            .ThenBy(request => request.FilingDate)
            .Select(request => string.Join(
                '\t',
                request.VendorSymbol,
                request.Cik,
                "filing-document",
                request.Accession,
                request.Document,
                request.Form,
                Gap.Text(request.FilingDate),
                request.Side,
                Gap.Text(request.ForEvent)))));

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "security-identity-acquisition-dom4f-gate6-gap@1",
            ["Stage"] = "DOM-4F",
            ["Purpose"] = "The only SEC requests DOM-4F is authorised to send, each bound to one unresolved "
                + "sealed-universe split candidate and to the exact evidence question it answers.",
            ["Source"] = "sec-edgar",
            ["ForbiddenSources"] = new[] { "eodhd-eod", "eodhd-splits", "company_tickers", "frames", "search engines" },
            ["ExtractionContracts"] = new[] { SecCoverPageInstrumentReader.InlineContractId, SecCoverPageTableParser.ContractId },
            ["CoverBearingForms"] = Held.CoverBearingForms,
            ["ExcludedFormNote"] = "Form 6-K carries no Section 12(b) cover registration table, so it is never "
                + "requested to prove a trading symbol however close to an event it falls.",
            ["MaximumAuthorisedDispatches"] = total,
            ["HardDispatchCeiling"] = HardDispatchCeiling,
            ["PerMemberRequestCeiling"] = PerMemberRequestCeiling,
            ["Retries"] = 0,
            ["HeldOnlyResolvedMembers"] = readings
                .Where(reading => reading.Disposition == "HeldEvidenceIdentityProven")
                .Select(reading => reading.Member.VendorSymbol)
                .Order(StringComparer.Ordinal)
                .ToList(),
            ["SettledRefusalMembers"] = readings
                .Where(reading => reading.Disposition == "SettledRefusal")
                .Select(reading => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["VendorSymbol"] = reading.Member.VendorSymbol,
                    ["Reason"] = reading.Classification,
                    ["Detail"] = reading.DispositionDetail,
                })
                .OrderBy(entry => entry["VendorSymbol"] as string, StringComparer.Ordinal)
                .ToList(),
            ["NetworkEligibleMembers"] = readings
                .Where(reading => reading.Disposition == "NetworkEligible")
                .Select(reading => reading.Member.VendorSymbol)
                .Order(StringComparer.Ordinal)
                .ToList(),
            ["Requests"] = requests
                .OrderBy(request => request.VendorSymbol, StringComparer.Ordinal)
                .ThenBy(request => request.FilingDate)
                .Select(request => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["VendorSymbol"] = request.VendorSymbol,
                    ["Cik"] = request.Cik,
                    ["Accession"] = request.Accession,
                    ["Document"] = request.Document,
                    ["Form"] = request.Form,
                    ["FilingDate"] = Gap.Text(request.FilingDate),
                    ["Side"] = request.Side,
                    ["ForEvent"] = Gap.Text(request.ForEvent),
                    ["Question"] = request.Question,
                    ["ExtractionContract"] = "InlineXbrlInstrumentClaim or StructuredCoverPageTable@1, whichever the "
                        + "document supports; a disagreement between them refuses",
                })
                .ToList(),
            ["ManifestDigestRule"] = "SHA-256, lower-case hex, over UTF-8 bytes of: the literal "
                + "\"dom4f-target-manifest@1\", the dispatch count in decimal, then one tab-separated line per "
                + "authorised filing-document request ordered by symbol then filing date. Lines joined with \"\\n\", no trailing newline.",
            ["DOM4FTargetManifestDigest"] = Gap.Digest(manifest.ToString()),
        };

        await WriteAsync(repository, TargetDeclaration, payload);
    }
}
