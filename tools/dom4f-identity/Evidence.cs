using System.Globalization;
using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;

namespace AI.Investment.Tools.Dom4fIdentity;

/// <summary>
/// The DOM-4F evidence declaration: one closed outcome per member, one verdict per split candidate.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Held and acquired evidence are judged together and recorded apart.</strong> A member may be
/// proven by an anchor DOM-4B fetched for another question and one DOM-4F fetched for this one, so the
/// verdict composes both; every document still records which stage acquired it and which contract read
/// it, because "where did this come from" must stay answerable.
/// </para>
/// <para>
/// <strong>Per candidate, never per member.</strong> An issuer with four events can have one proven
/// and three refused, and widening an interval to cover the others is exactly the inference the
/// two-anchor rule exists to prevent.
/// </para>
/// </remarks>
internal static class Evidence
{
    /// <summary>The closed outcome set. Nothing outside this list is ever written.</summary>
    internal static readonly string[] Outcomes =
    [
        "IdentityProven",
        "PartiallyProvenSomeEvents",
        "InsufficientHistoricalValidity",
        "NoUsableStructuredCoverTable",
        "NoSecuritiesRegisteredUnderSection12b",
        "InstrumentEvidenceConflict",
        "AmbiguousInstrument",
        "SymbolChangedWithoutContinuity",
        "NoContinuityStatement",
        "MarketSuffixNotRename",
        "NoRelevantFiling",
        "RequestFailed",
        "OtherExplicitRefusal",
    ];

    internal static async Task WriteAsync(
        string repository,
        string externalRoot,
        string targetManifestDigest,
        string executionManifestDigest,
        int maxDispatches,
        int dispatches,
        int httpObserved,
        IReadOnlyList<AcquiredDocument> acquired,
        IReadOnlyList<(PlannedRequest Request, string Reason)> failures,
        StoragePreflightResult? storage)
    {
        var candidates = Gap.Candidates(repository);
        var members = Gap.Members(repository, candidates);

        var acquiredBySymbol = acquired
            .GroupBy(document => document.Request.VendorSymbol, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var failedBySymbol = failures
            .GroupBy(failure => failure.Request.VendorSymbol, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var claims = new List<object>();
        var proven = 0;
        var partially = 0;
        var resolvedCandidates = 0;

        foreach (var member in members)
        {
            var reading = Held.ReadMember(externalRoot, member, Program.ObservedAtUtc);
            var mineDocuments = acquiredBySymbol.TryGetValue(member.VendorSymbol, out var extra) ? extra : [];

            // An acquired document is judged exactly as a held one: same contracts, same shape.
            var readings = reading.Readings
                .Concat(mineDocuments.Select(document => new DocumentReading(
                    new HeldDocument(
                        document.Request.Cik,
                        document.Request.Accession,
                        document.Request.Document,
                        document.Request.Form,
                        document.Request.FilingDate,
                        document.Sha256,
                        document.RelativeObjectPath,
                        "DOM-4F"),
                    document.Claims,
                    document.Contract,
                    document.TableRefusal,
                    document.Conflicted,
                    document.Detail)))
                .ToList();

            var all = readings
                .SelectMany(document => document.Claims)
                .OrderBy(claim => claim.FilingDate)
                .ToList();

            var conflicted = readings.Any(document => document.Conflicted);

            var verdicts = Held.JudgeAll(member, readings, all);

            var provenCount = verdicts.Count(verdict => verdict.Proven);

            resolvedCandidates += provenCount;

            var outcome = conflicted
                ? "InstrumentEvidenceConflict"
                : provenCount == verdicts.Count && verdicts.Count > 0
                    ? "IdentityProven"
                    : provenCount > 0
                        ? "PartiallyProvenSomeEvents"
                        : Settled(verdicts, failedBySymbol.ContainsKey(member.VendorSymbol));

            if (outcome == "IdentityProven")
            {
                proven++;
            }
            else if (outcome == "PartiallyProvenSomeEvents")
            {
                partially++;
            }

            if (!Outcomes.Contains(outcome, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"{outcome} is outside the closed DOM-4F outcome set.");
            }

            claims.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["VendorSymbol"] = member.VendorSymbol,
                ["VendorTicker"] = member.VendorTicker,
                ["Cik"] = member.Cik,
                ["IssuerNameAtSeal"] = member.IssuerName,
                ["UnresolvedEventsBefore"] = member.UnresolvedEvents.Select(Gap.Text).ToList(),
                ["Outcome"] = outcome,
                ["PriorOutcome"] = member.PriorOutcome,
                ["Classification"] = reading.Classification,
                ["Disposition"] = reading.Disposition,
                ["DispositionDetail"] = reading.DispositionDetail,
                ["ResolvedEventDates"] = verdicts.Where(verdict => verdict.Proven).Select(verdict => Gap.Text(verdict.EventDate)).ToList(),
                ["ResolvedEventCount"] = provenCount,
                ["EventVerdicts"] = verdicts.Select(verdict => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["EventDate"] = Gap.Text(verdict.EventDate),
                    ["Proven"] = verdict.Proven,
                    ["Outcome"] = verdict.Outcome,
                    ["Detail"] = verdict.Detail,
                    ["EarlierAnchor"] = Anchor(verdict.Earlier),
                    ["LaterAnchor"] = Anchor(verdict.Later),
                }).ToList(),
                ["InstrumentClaims"] = all.Where(claim => string.Equals(InstrumentEvidenceClaim.Canonical(claim.TradingSymbol), InstrumentEvidenceClaim.Canonical(member.VendorTicker), StringComparison.Ordinal)).Select(claim => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RawEvidenceHash"] = claim.RawEvidenceHash.Value,
                    ["Source"] = claim.Source,
                    ["Cik"] = claim.Cik,
                    ["FilingDate"] = Gap.Text(claim.FilingDate),
                    ["Accession"] = claim.Accession,
                    ["Document"] = claim.Document,
                    ["ExtractionContract"] = claim.ExtractionContract.ToString(),
                    ["RuleVersion"] = claim.RuleVersion,
                    ["TradingSymbol"] = claim.TradingSymbol,
                    ["SecurityTitle"] = claim.SecurityTitle,
                    ["ClassMember"] = claim.ClassMember,
                    ["Exchange"] = claim.Exchange,
                    ["ObservedAtUtc"] = claim.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                }).ToList(),
                ["AcquiredDocuments"] = mineDocuments
                    .Select(document => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Form"] = document.Request.Form,
                        ["FilingDate"] = Gap.Text(document.Request.FilingDate),
                        ["Accession"] = document.Request.Accession,
                        ["Document"] = document.Request.Document,
                        ["Side"] = document.Request.Side,
                        ["ForEvent"] = Gap.Text(document.Request.ForEvent),
                        ["Sha256"] = document.Sha256,
                        ["ByteLength"] = document.ByteLength,
                        ["StorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),
                        ["RelativeObjectPath"] = document.RelativeObjectPath,
                        ["ExtractionContract"] = document.Contract.ToString(),
                        ["TableRefusal"] = document.TableRefusal.ToString(),
                        ["Conflicted"] = document.Conflicted,
                        ["Detail"] = document.Detail,
                    }).ToList(),
                ["FailedRequests"] = (failedBySymbol.TryGetValue(member.VendorSymbol, out var failed) ? failed : [])
                    .Select(failure => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Accession"] = failure.Request.Accession,
                        ["Document"] = failure.Request.Document,
                        ["Reason"] = failure.Reason,
                    }).ToList(),
            });
        }

        var claimDigest = new StringBuilder();

        claimDigest.Append("dom4f-identity-evidence@1").Append('\n');
        claimDigest.Append(resolvedCandidates.ToString(CultureInfo.InvariantCulture)).Append('\n');
        claimDigest.Append(string.Join('\n', members
            .SelectMany(member => Held
                .ReadMember(externalRoot, member, Program.ObservedAtUtc)
                .Verdicts
                .Select(verdict => string.Join('\t', member.VendorSymbol, Gap.Text(verdict.EventDate))))));

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "security-identity-evidence-dom4f@1",
            ["Stage"] = "DOM-4F",
            ["Purpose"] = "Instrument-level identity for the sealed-universe split candidates the gate refused, from "
                + "held evidence re-read under a row-level contract and from a bounded set of SEC requests.",
            ["Source"] = "sec-edgar",
            ["ExtractionContracts"] = new[] { SecCoverPageInstrumentReader.InlineContractId, SecCoverPageTableParser.ContractId },
            ["IdentityStandard"] = "instrument-level. A CIK identifies a Company and never a Security; a ticker is "
                + "never resolved to a CIK; and a row's title, symbol and exchange are one statement about one "
                + "instrument, never recombined across rows.",
            ["TwoAnchorRule"] = "EarlierAnchor <= event <= LaterAnchor, both naming the same instrument. One anchor on "
                + "either side is a point observation and proves nothing about the other side of it, whichever "
                + "contract read it.",
            ["ClassMemberNote"] = "The XBRL class member is recorded on every tagged claim and compared by nothing. A "
                + "filer agent can change it between two filings that print an identical class title, symbol and "
                + "exchange, and refusing an interval over that would discard a real issuer statement.",
            ["DOM4FTargetManifestDigest"] = targetManifestDigest,
            ["DOM4FExecutionManifestDigest"] = executionManifestDigest,
            ["MaximumAuthorisedDispatches"] = maxDispatches,
            ["HardDispatchCeiling"] = Program.HardDispatchCeiling,
            ["DispatchesSent"] = dispatches,
            ["HttpRequestsObserved"] = httpObserved,
            ["Retries"] = 0,
            ["DocumentsAcquired"] = acquired.Count,
            ["BytesAcquired"] = acquired.Sum(document => (long)document.ByteLength),
            ["RequestFailures"] = failures.Count,
            ["StoragePreflightPassed"] = storage?.Passed ?? true,
            ["StoragePreflightChecks"] = (storage?.Checks ?? []).Select(check => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Name"] = check.Name,
                ["Passed"] = check.Passed,
            }).ToList(),
            ["MembersConsidered"] = members.Count,
            ["MembersIdentityProven"] = proven,
            ["MembersPartiallyProven"] = partially,
            ["CandidatesNewlyProven"] = resolvedCandidates,
            ["ClaimDigestRule"] = "SHA-256, lower-case hex, over UTF-8 bytes of: the literal "
                + "\"dom4f-identity-evidence@1\", the newly proven candidate count in decimal, then one tab-separated "
                + "line per considered candidate of VendorSymbol and EventDate, members ordered by symbol and events "
                + "ascending. Lines joined with \"\\n\", no trailing newline.",
            ["DOM4FEvidenceDigest"] = Gap.Digest(claimDigest.ToString()),
            ["Claims"] = claims,
        };

        await Program.WriteAsync(repository, Acquire.EvidenceDeclaration, payload);
    }

    private static string? Anchor(InstrumentEvidenceClaim? claim) => claim is null
        ? null
        : string.Create(
            CultureInfo.InvariantCulture,
            $"{Gap.Text(claim.FilingDate)}|{claim.Accession}|{claim.ExtractionContract}");

    /// <summary>
    /// The member's outcome when nothing was proven: its events' own reasons, when they agree.
    /// </summary>
    /// <remarks>
    /// Derived from the verdicts rather than restated, so a member can never be filed under a reason
    /// none of its events gives. Events that disagree leave the member at
    /// <c>InsufficientHistoricalValidity</c> and the per-event reasons carry the detail, because
    /// collapsing two different causes into one is precisely what §15 forbids.
    /// </remarks>
    private static string Settled(IReadOnlyList<EventVerdict> verdicts, bool anyRequestFailed)
    {
        if (anyRequestFailed)
        {
            return "RequestFailed";
        }

        var reasons = verdicts
            .Select(verdict => verdict.Outcome)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return reasons.Count == 1 ? reasons[0] : "InsufficientHistoricalValidity";
    }
}
