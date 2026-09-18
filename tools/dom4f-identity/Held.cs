using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;

namespace AI.Investment.Tools.Dom4fIdentity;

/// <summary>One held document after both contracts have been asked of it.</summary>
internal sealed record DocumentReading(
    HeldDocument Document,
    IReadOnlyList<InstrumentEvidenceClaim> Claims,
    InstrumentExtractionContract Contract,
    CoverPageTableRefusal TableRefusal,
    bool Conflicted,
    string Detail);

/// <summary>What the held evidence proves, or fails to, for one split event.</summary>
internal sealed record EventVerdict(
    DateOnly EventDate,
    bool Proven,
    string Outcome,
    string Detail,
    InstrumentEvidenceClaim? Earlier,
    InstrumentEvidenceClaim? Later);

/// <summary>One member after the held pass.</summary>
internal sealed record MemberReading(
    MemberGap Member,
    IReadOnlyList<DocumentReading> Readings,
    IReadOnlyList<InstrumentEvidenceClaim> AllClaims,
    IReadOnlyList<EventVerdict> Verdicts,
    string Classification,
    string Disposition,
    string DispositionDetail)
{
    internal bool AnyProven => Verdicts.Any(verdict => verdict.Proven);

    internal bool AllProven => Verdicts.Count > 0 && Verdicts.All(verdict => verdict.Proven);
}

/// <summary>
/// Re-reads everything already held for the sixteen members, under both contracts, before any request.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The point is that new evidence is the last resort, not the first.</strong> DOM-4A, DOM-4B
/// and DOM-4C fetched documents for questions of their own, and some of those documents answer
/// DOM-4F's question as they stand - either because the row-level contract asks something the class
/// member did not, or because a neighbouring stage happened to fetch the anchor this one needed.
/// </para>
/// <para>
/// <strong>A settled refusal is an answer.</strong> An issuer whose cover pages bracket the event and
/// state that nothing is registered under Section 12(b) has answered; so has one whose cover pages
/// bracket the event and print no registration table at all. Neither is a gap waiting for a request,
/// and treating them as one would spend dispatches confirming what the held bytes already say.
/// </para>
/// </remarks>
internal static class Held
{
    /// <summary>Forms whose cover page carries the Section 12(b) registration table.</summary>
    /// <remarks>
    /// Form 6-K is deliberately absent: a foreign private issuer's report of foreign information has
    /// no cover registration table, so requesting one to prove a trading symbol asks a question the
    /// form cannot answer. Form 20-F is present, because its cover page does carry the table - which
    /// is what makes a foreign private issuer reachable at all.
    /// </remarks>
    internal static readonly string[] CoverBearingForms =
    [
        "8-K", "8-K/A", "10-K", "10-K/A", "10-Q", "10-Q/A", "20-F", "20-F/A",
    ];

    internal static byte[] Bytes(string externalRoot, HeldDocument document)
    {
        var path = Path.Combine(externalRoot, document.RelativeObjectPath.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The held object {document.RelativeObjectPath} is not in the durable store.", path);
        }

        return File.ReadAllBytes(path);
    }

    internal static DocumentReading ReadDocument(string externalRoot, HeldDocument document, DateTime observedAtUtc)
    {
        var bytes = Bytes(externalRoot, document);

        var reading = SecCoverPageInstrumentReader.Read(
            bytes,
            ContentHash.Create(document.Sha256),
            document.Cik,
            document.FilingDate,
            document.Accession,
            document.Document,
            observedAtUtc);

        return new DocumentReading(
            document,
            reading.Claims,
            reading.Contract,
            reading.TableRefusal,
            reading.Conflicted,
            reading.Detail);
    }

    /// <summary>The held pass for one member: read every document, then judge every event.</summary>
    internal static MemberReading ReadMember(string externalRoot, MemberGap member, DateTime observedAtUtc)
    {
        var readings = member.HeldDocuments
            .Select(document => ReadDocument(externalRoot, document, observedAtUtc))
            .ToList();

        var all = readings.SelectMany(reading => reading.Claims).OrderBy(claim => claim.FilingDate).ToList();
        var verdicts = JudgeAll(member, readings, all);
        var (classification, disposition, detail) = Classify(readings, verdicts);

        return new MemberReading(member, readings, all, verdicts, classification, disposition, detail);
    }

    /// <summary>
    /// Every unresolved event judged against one claim set, then settled where held evidence answers it.
    /// </summary>
    /// <remarks>
    /// Called once with the held claims alone, to plan; and once with the held and acquired claims
    /// together, to record. Both callers go through this so a verdict cannot be computed two ways.
    /// </remarks>
    internal static List<EventVerdict> JudgeAll(
        MemberGap member,
        IReadOnlyList<DocumentReading> readings,
        IReadOnlyList<InstrumentEvidenceClaim> claims)
    {
        var ticker = InstrumentEvidenceClaim.Canonical(member.VendorTicker);

        var matching = claims
            .Where(claim => string.Equals(
                InstrumentEvidenceClaim.Canonical(claim.TradingSymbol), ticker, StringComparison.Ordinal))
            .OrderBy(claim => claim.FilingDate)
            .ToList();

        var otherSymbols = claims
            .Select(claim => claim.TradingSymbol)
            .Where(symbol => !string.Equals(
                InstrumentEvidenceClaim.Canonical(symbol), ticker, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        return [.. member.UnresolvedEvents.Select(date => Settle(member, readings, matching, otherSymbols, Judge(date, matching)))];
    }

    /// <summary>
    /// Whether the held evidence already answers this event, even though it does not prove it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Per event, because an issuer can be two different answers.</strong> One member's 2022
    /// split falls while the issuer traded under a symbol it has since abandoned - settled, and a
    /// continuity question rather than an instrument one - while its 2026 split falls inside the
    /// current symbol's life and is simply missing an anchor. Settling the member as a whole would
    /// either spend requests on the first or abandon the second.
    /// </para>
    /// <para>
    /// <strong>Every settlement points at bracketing held documents.</strong> A statement made only
    /// before the event, or only after it, says nothing about the event; that is the same two-anchor
    /// discipline the proofs use, applied to the refusals so they are evidence too.
    /// </para>
    /// </remarks>
    private static EventVerdict Settle(
        MemberGap member,
        IReadOnlyList<DocumentReading> readings,
        IReadOnlyList<InstrumentEvidenceClaim> matching,
        IReadOnlyList<string> otherSymbols,
        EventVerdict verdict)
    {
        if (verdict.Proven)
        {
            return verdict;
        }

        // The issuer names a different symbol for its registered class, on both sides of the event.
        if (matching.Count == 0 && otherSymbols.Count > 0)
        {
            var stated = readings
                .Where(reading => reading.Claims.Count > 0)
                .Select(reading => reading.Document.FilingDate)
                .ToList();

            if (Brackets(stated, verdict.EventDate))
            {
                var first = otherSymbols[0];

                var suffix = member.VendorTicker.Length == first.Length + 1
                    && member.VendorTicker.StartsWith(first, StringComparison.OrdinalIgnoreCase);

                return verdict with
                {
                    Outcome = suffix ? "MarketSuffixNotRename" : "SymbolChangedWithoutContinuity",
                    Detail = suffix
                        ? $"the issuer states {first} on both sides of the event; the vendor key adds a single "
                            + "market-convention letter the issuer never said, which is not a rename"
                        : $"the issuer states {string.Join(", ", otherSymbols)} on both sides of the event and never "
                            + "this symbol; continuity is a separate contract and DOM-4C found no statement",
                };
            }
        }

        // The issuer states that nothing is registered under Section 12(b), on both sides of the event.
        var none = readings
            .Where(reading => reading.TableRefusal == CoverPageTableRefusal.NoSecuritiesRegistered)
            .Select(reading => reading.Document.FilingDate)
            .ToList();

        if (Brackets(none, verdict.EventDate))
        {
            return verdict with
            {
                Outcome = "NoSecuritiesRegisteredUnderSection12b",
                Detail = "held cover pages on both sides of the event state that no securities are registered under "
                    + "Section 12(b), so no SEC cover page can carry this symbol",
            };
        }

        // Cover pages bracket the event and none prints a canonical registration table at all.
        var noTable = readings
            .Where(reading => reading.Claims.Count == 0
                && reading.TableRefusal is CoverPageTableRefusal.NoCanonicalHeaderRow or CoverPageTableRefusal.NoDataRows)
            .Select(reading => reading.Document.FilingDate)
            .ToList();

        if (matching.Count == 0 && otherSymbols.Count == 0 && Brackets(noTable, verdict.EventDate))
        {
            return verdict with
            {
                Outcome = "NoUsableStructuredCoverTable",
                Detail = "held cover pages on both sides of the event print no Section 12(b) registration table under "
                    + "canonical headers, and tag no cover class fact",
            };
        }

        return verdict;
    }

    /// <summary>Whether a settled reason has already answered this event without proving it.</summary>
    internal static bool IsSettled(EventVerdict verdict) => verdict.Outcome is
        "MarketSuffixNotRename"
        or "SymbolChangedWithoutContinuity"
        or "NoSecuritiesRegisteredUnderSection12b"
        or "NoUsableStructuredCoverTable";

    /// <summary>
    /// Two anchors, both naming this instrument, one on each side of the event.
    /// </summary>
    /// <remarks>
    /// The historical rule is unchanged by the new contract: <c>earlier &lt;= event &lt;= later</c>,
    /// and the two anchors must describe the same instrument. One anchor on either side is a point
    /// observation and proves nothing about the other side of it, whichever contract read it.
    /// </remarks>
    internal static EventVerdict Judge(DateOnly date, IReadOnlyList<InstrumentEvidenceClaim> matching)
    {
        var earlier = matching.Where(claim => claim.FilingDate <= date).OrderByDescending(claim => claim.FilingDate).FirstOrDefault();

        // Two anchors means two filings. One filing cannot bound both sides of an event, even when it
        // falls on the event date itself: a single statement is a point observation, and DOM-4B refused
        // exactly that shape. The nearest LATER anchor is therefore the nearest one from a different
        // accession, which is usually the same filing the naive rule would have picked anyway.
        var later = matching
            .Where(claim => claim.FilingDate >= date
                && (earlier is null || !string.Equals(claim.Accession, earlier.Accession, StringComparison.Ordinal)))
            .OrderBy(claim => claim.FilingDate)
            .FirstOrDefault();

        if (earlier is null && later is null)
        {
            return new EventVerdict(date, false, "InsufficientHistoricalValidity", "no anchor names this instrument at all", null, null);
        }

        if (earlier is null)
        {
            return new EventVerdict(
                date, false, "InsufficientHistoricalValidity",
                $"no anchor on or before the event; the earliest is {Gap.Text(later!.FilingDate)}", null, later);
        }

        if (later is null)
        {
            return new EventVerdict(
                date, false, "InsufficientHistoricalValidity",
                $"no anchor on or after the event; the latest is {Gap.Text(earlier.FilingDate)}", earlier, null);
        }

        if (!InstrumentEvidenceClaim.SameInstrument(earlier, later))
        {
            return new EventVerdict(
                date, false, "AmbiguousInstrument",
                "the two anchors name this symbol for different instruments", earlier, later);
        }

        return new EventVerdict(
            date, true, "IdentityProven",
            $"{Gap.Text(earlier.FilingDate)} <= {Gap.Text(date)} <= {Gap.Text(later.FilingDate)}", earlier, later);
    }

    /// <summary>
    /// The member's refusal class, and whether any request could change it.
    /// </summary>
    /// <remarks>
    /// Disposition is one of <c>HeldEvidenceIdentityProven</c>, <c>SettledRefusal</c> or
    /// <c>NetworkEligible</c>, and every settlement names the held documents that settle it. A
    /// classification that could not point at bracketing evidence is never settled - it becomes a
    /// target, because the honest answer is that nobody has looked.
    /// </remarks>
    private static (string Classification, string Disposition, string Detail) Classify(
        IReadOnlyList<DocumentReading> readings,
        IReadOnlyList<EventVerdict> verdicts)
    {
        if (readings.Any(reading => reading.Conflicted))
        {
            return ("InstrumentEvidenceConflict", "SettledRefusal",
                "a held document's tagged facts and printed table disagree about a class title; neither is chosen");
        }

        if (verdicts.All(verdict => verdict.Proven))
        {
            return ("IdentityProven", "HeldEvidenceIdentityProven", "every unresolved event is bracketed by held anchors");
        }

        var open = verdicts.Where(verdict => !verdict.Proven && !IsSettled(verdict)).ToList();

        if (open.Count == 0)
        {
            var reasons = verdicts
                .Where(verdict => !verdict.Proven)
                .Select(verdict => verdict.Outcome)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            return (
                verdicts.Any(verdict => verdict.Proven) ? "PartiallyProvenSomeEvents" : reasons[0],
                "SettledRefusal",
                "held evidence on both sides of every remaining event already answers it: " + string.Join(", ", reasons));
        }

        return (
            verdicts.Any(verdict => verdict.Proven) ? "PartiallyProvenSomeEvents" : "InsufficientHistoricalValidity",
            "NetworkEligible",
            $"{open.Count} event(s) still need an anchor that is not held");
    }

    /// <summary>Whether the dates include one at or before and one at or after the event.</summary>
    private static bool Brackets(IReadOnlyList<DateOnly> dates, DateOnly date) =>
        dates.Any(value => value <= date) && dates.Any(value => value >= date);

    // ---- the held submissions index ------------------------------------------------------------------------------

    /// <summary>One filing the issuer's own submissions index names.</summary>
    internal sealed record IndexedFiling(string Form, DateOnly FilingDate, string Accession, string Document);

    /// <summary>Every cover-bearing filing in a held submissions index, newest first.</summary>
    internal static List<IndexedFiling> Filings(string externalRoot, string sha256)
    {
        var path = Path.Combine(
            externalRoot,
            "sha256",
            sha256[..2],
            sha256.Substring(2, 2),
            sha256 + ".raw");

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The held submissions index {sha256} is not in the durable store.", path);
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));

        var recent = document.RootElement.GetProperty("filings").GetProperty("recent");

        var forms = recent.GetProperty("form").EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToList();
        var dates = recent.GetProperty("filingDate").EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToList();
        var accessions = recent.GetProperty("accessionNumber").EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToList();
        var documents = recent.GetProperty("primaryDocument").EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToList();

        var filings = new List<IndexedFiling>();

        for (var index = 0; index < forms.Count; index++)
        {
            if (!CoverBearingForms.Contains(forms[index], StringComparer.Ordinal))
            {
                continue;
            }

            if (dates[index].Length == 0 || accessions[index].Length == 0 || documents[index].Length == 0)
            {
                continue;
            }

            filings.Add(new IndexedFiling(forms[index], Gap.Date(dates[index]), accessions[index], documents[index]));
        }

        return [.. filings.OrderByDescending(filing => filing.FilingDate)];
    }

    /// <summary>The older submissions archives the index points at, when the recent page does not reach back far enough.</summary>
    internal static List<(string Name, DateOnly From, DateOnly To)> OlderArchives(string externalRoot, string sha256)
    {
        var path = Path.Combine(externalRoot, "sha256", sha256[..2], sha256.Substring(2, 2), sha256 + ".raw");

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));

        var archives = new List<(string, DateOnly, DateOnly)>();

        if (!document.RootElement.GetProperty("filings").TryGetProperty("files", out var files))
        {
            return archives;
        }

        foreach (var file in files.EnumerateArray())
        {
            archives.Add((
                file.GetProperty("name").GetString()!,
                Gap.Date(file.GetProperty("filingFrom").GetString()!),
                Gap.Date(file.GetProperty("filingTo").GetString()!)));
        }

        return archives;
    }

    internal static string Instant(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);
}
