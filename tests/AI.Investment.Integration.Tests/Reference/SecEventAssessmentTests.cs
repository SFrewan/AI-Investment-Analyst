using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;
using static AI.Investment.Integration.Tests.Reference.ListingSourceAssessmentTests;

namespace AI.Investment.Integration.Tests.Reference;

/// <summary>
/// SEC-EVENT-AND-STATUS-CONTRACTS-1 §5-12: applies the three contracts to held SEC documents and states all 55 securities.
/// Every transcribed line is checked against the bytes first. Gated (AIINV_SEC_EVENTS=1); no network and no database.
/// </summary>
public sealed partial class SecEventAssessmentTests(ITestOutputHelper output)
{
    private sealed record Change(string Accession, string Filed, string Form, string[] Items, DateOnly From, string Result);

    private static DateOnly Date(string d) => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Day(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-";

    private static string Text(byte[] bytes) =>
        Space().Replace(WebUtility.HtmlDecode(Tag().Replace(Encoding.UTF8.GetString(bytes), " ")), " ").Replace('’', '\'').Replace('“', '"').Replace('”', '"');

    private static async Task<byte[]> HeldAsync(string sha)
    {
        var bytes = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, sha));
        Assert.Equal(sha, HeldRegistrationCorpus.Hex(bytes));
        Assert.False(EvidenceQuarantine.Contains(sha));
        return bytes;
    }

    [SkippableFact]
    public async Task Apply_the_event_and_status_contracts_to_all_55()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("AIINV_SEC_EVENTS") == "1", "Gated: AIINV_SEC_EVENTS=1 under scripts/run-isolated-suite.ps1.");
        var declarations = Path.Combine(HeldRegistrationCorpus.Repo(), "declarations");
        async Task<JsonElement> Json(params string[] path) { using var d = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine([declarations, .. path]))); return d.RootElement.Clone(); }
        static List<string[]> Lines(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!.Split('|')).ToList();

        var (v1, ciks, corpus) = await LoadAsync();
        var declared = await Json("reference", "sec-event-evidence-1.json");
        var cutoff = Utc(declared.GetProperty("CutoffUtc").GetString()!);
        var today = DateOnly.FromDateTime(cutoff);
        var documents = Lines(await Json("reference", "sec-acquisition-1.json"), "Documents");
        var specifications = Lines(await Json("reference", "sec-acquisition-2.json"), "Documents");
        var before = (await Json("reference", "identity-refresh-3.json")).GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!));
        var earlier = (await Json("reference", "identity-refresh-2.json")).GetProperty("Coverage").EnumerateArray()
            .ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!), x => x.GetProperty("LaterFactDates").GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Date).ToList());
        var exhibits = Lines(await Json("shar-data-1a-double-prime-constitutional-content.json"), "Documents").ToLookup(f => f[1], StringComparer.Ordinal);
        var effective = Lines(declared, "CharterEffectiveDates").ToDictionary(f => f[0], StringComparer.Ordinal);
        var forms25 = Lines(declared, "Form25");
        var cancellations = Lines(declared, "Cancellations");
        var statuses = Lines(declared, "IssuerStatus");

        SecEvidence Evidence(string reference, string sha, DateTime published) => new(reference, sha, true, published, cutoff);

        // The rule the Form 25 contract states is the one in the held release and the current form.
        foreach (var s in specifications) { await HeldAsync(s[0]); }
        Assert.Contains(specifications, s => s[0] == Form25Contract.ReleaseSha256);

        var covers = new List<(string Cik, string Symbol, DateOnly On, string Title, string? Exchange, SecEvidence Evidence)>();
        void AddCovers(byte[] b, string sha, string cik, DateOnly on, string accession, DateTime? published)
        {
            if (published is null) { return; }
            covers.AddRange(SecCoverPageInstrumentReader.Read(b, ContentHash.Compute(b), cik, on, accession, "primary", cutoff).Claims
                .Select(c => (cik, c.TradingSymbol, on, c.SecurityTitle, c.Exchange, Evidence(accession, sha, published.Value))));
        }

        foreach (var d in corpus.Docs.Values) { AddCovers(await HeldAsync(d.Sha256), d.Sha256, d.Cik, d.FilingDate, d.Accession, d.AcceptedAtUtc); }
        foreach (var d in documents.Where(d => d[6].TrimEnd('/', 'A') is "8-K" or "10-Q" or "10-K")) { AddCovers(await HeldAsync(d[0]), d[0], d[4], Date(d[7]), d[5], Utc(d[8])); }

        var rows = new List<object>();
        var blocked = new List<object>();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Count(string key, int by = 1) => counts[key] = counts.GetValueOrDefault(key) + by;

        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var id = new SecurityId(s.SecurityId);
            var was = before[s.SecurityId];
            var label = was.GetProperty("Label").GetString()!;
            var bound = was.GetProperty("IdentityBound").GetBoolean();
            var changes = new List<Change>();
            var facts = new List<DateOnly>();
            var removals = new List<object>();
            var terminations = new List<string>();
            string? title = null;
            var mine = new List<RegistrationCover>();

            if (bound)
            {
                var cik = ciks[s.CompanyId];
                var current = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").OrderBy(t => t.ValidFrom).Last();
                var through = current.ValidTo!.Value;

                // Every possible change the issuer filed since the interval, and what the held exhibits show.
                using var index = JsonDocument.Parse(await HeldAsync(Assert.Single(documents, d => d[4] == cik && d[6] == "index")[0]));
                var recent = index.RootElement.GetProperty("filings").GetProperty("recent");
                string[] Column(string name) => recent.GetProperty(name).EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                var (form, items, filed, reported, accession, accepted) = (Column("form"), Column("items"), Column("filingDate"), Column("reportDate"), Column("accessionNumber"), Column("acceptanceDateTime"));
                foreach (var i in Enumerable.Range(0, form.Length).Where(i => MayChangeInstrument(form[i], items[i]) && Date(filed[i]) > through).OrderBy(i => filed[i], StringComparer.Ordinal).ThenBy(i => accession[i], StringComparer.Ordinal))
                {
                    changes.Add(new(accession[i], filed[i], form[i], items[i].Split(','), new[] { filed[i], reported[i] }.Where(x => x.Length > 0).Select(Date).Min(),
                        await ReadChangeAsync(id, form[i], items[i].Split(','), accession[i], Utc(accepted[i]))));
                }

                // A filing refused only for those changes becomes a one-day fact when every one of them is explained.
                foreach (var f in was.GetProperty("Filings").EnumerateArray())
                {
                    var on = Date(f.GetProperty("FilingDate").GetString()!);
                    var disposition = f.GetProperty("Disposition").GetString();
                    if (disposition == "PointFactAccepted") { facts.Add(on); }
                    if (disposition != "PossibleInstrumentChangeUnreviewed") { continue; }
                    var relevant = changes.Where(c => c.From <= on).ToList();
                    Assert.NotEmpty(relevant);
                    var cleared = relevant.All(c => c.Result.StartsWith(nameof(CorporateActionOutcome.InstrumentUnchanged), StringComparison.Ordinal));
                    Count(cleared ? "BlockedFilingsCleared" : "BlockedFilingsRetained");
                    if (cleared) { facts.Add(on); Count("NewPointFacts"); }
                    blocked.Add(new { Label = label, FilingDate = Day(on), Accession = f.GetProperty("Accession").GetString(), Result = cleared ? "Cleared: one-day fact" : "Barrier retained", Events = relevant.Select(Describe) });
                }

                // Covers count only on dates the identity rules accepted.
                var dates = facts.Concat(earlier[s.SecurityId]).ToHashSet();
                var usable = covers.Where(c => c.Cik == cik && c.Symbol == current.Value && (dates.Contains(c.On) || (current.ValidFrom <= c.On && c.On <= through))).OrderBy(c => c.On).ToList();
                title = usable.FirstOrDefault().Title;
                mine.AddRange(usable.GroupBy(c => c.Evidence).Select(g => new RegistrationCover(id, g.First().On, g.Select(c => c.Exchange).OfType<string>().Distinct(StringComparer.Ordinal).ToList(), g.Key)));
            }

            string? Unbound(DateOnly on) => !bound ? "NoIdentityBinding" : title is null ? "NoAnchorForCurrentTicker"
                : changes.Any(c => c.From < on && !c.Result.StartsWith(nameof(CorporateActionOutcome.InstrumentUnchanged), StringComparison.Ordinal)) ? "UnresolvedChangeBeforeEvent" : null;

            foreach (var f in forms25.Where(f => f[0] == label))
            {
                var d = documents.Single(x => x[5] == f[1]);
                var classes = f[2].Split(" ; ");
                var text = Text(await HeldAsync(d[0]));
                Assert.All(classes.Append(f[3]).Append(f[5]), x => Assert.Contains(x, text, StringComparison.OrdinalIgnoreCase));
                Assert.Contains("12d2-2" + f[4], text, StringComparison.Ordinal);
                if (d[6] == "25") { Assert.Contains(f[6] + " certifies", text, StringComparison.OrdinalIgnoreCase); }
                var filing = new Form25Filing(id, classes, f[3], f[4], Date(d[7]), f[5], f[6], Evidence(d[5], d[0], Utc(d[8])));
                var a = Form25Contract.Assess(filing, id, title ?? "Common Stock", true, today, cutoff, [], mine);
                var unbound = a.Outcome == Form25Outcome.OtherClass ? null : Unbound(filing.FiledOn);
                var outcome = unbound is null ? a.Outcome : Form25Outcome.Refused;
                Count("Form25" + outcome);
                removals.Add(new
                {
                    Form = d[6], Accession = d[5], FiledOn = d[7], Exchange = f[3], Classes = f[2], Outcome = outcome.ToString(), Reason = unbound is null ? a.Reason : unbound + " (class result: " + a.Outcome + " " + a.Reason + ")",
                    ScheduledRemoval = Day(a.ScheduledRemoval), ScheduledDeregistration = Day(a.ScheduledDeregistration), RemovedNoLaterThan = outcome == Form25Outcome.RemovedBy ? Day(a.RemovedBy) : "-",
                    DeregisteredNoLaterThan = outcome == Form25Outcome.RemovedBy ? Day(a.DeregisteredBy) : "-", ThenNamed = outcome == Form25Outcome.RemovedBy ? string.Join(", ", a.LaterExchanges!) : "-",
                });

                // Evidence held today changes nothing at the earlier snapshot.
                Assert.Equal(Form25Outcome.Refused, Form25Contract.Assess(filing, id, title ?? "Common Stock", true, today, v1.AsOfUtc, [], mine).Outcome);
            }

            foreach (var c in cancellations.Where(c => c[0] == label))
            {
                var d = documents.Single(x => x[5] == c[1]);
                Assert.Contains(c[4], Text(await HeldAsync(d[0])), StringComparison.Ordinal);
                var a = CorporateActionContract.Assess(new(id, CorporateActionKind.ShareCancellation, CorporateActionStage.Completed, InstrumentEffect.Extinguished, c[2], c[4], Date(c[3]), Evidence(d[5], d[0], Utc(d[8]))),
                    id, title ?? c[2], today, cutoff);
                Assert.Equal(CorporateActionOutcome.Terminated, a.Outcome);
                var unbound = Unbound(Date(c[3]));
                Count(unbound is null ? "SecurityTerminationsProven" : "IssuerClassCancelledButNotBoundToSecurityId");
                terminations.Add($"{c[3]} issuer class cancelled ({c[2]}); " + (unbound is null ? "SecurityId terminated" : "not applied to this SecurityId: " + unbound));
            }

            var stated = new List<IssuerStatusStatement>();
            foreach (var x in statuses.Where(x => x[0] == label))
            {
                Assert.Contains(x[7], Text(await HeldAsync(x[6])), StringComparison.Ordinal);
                stated.Add(new(Enum.Parse<IssuerStatus>(x[1]), IssuerStatusBasis.SelfDescription, x[3], x[7], Evidence(x[4], x[6], Utc(x[5]))));
            }

            var (issuerFacts, issuerReason) = IssuerStatusContract.Assess(stated, cutoff);
            var (pass, gate) = IssuerStatusPolicy.Judge(issuerFacts, cutoff);
            Assert.NotEqual(true, pass);
            Assert.Empty(IssuerStatusContract.Assess(stated, v1.AsOfUtc).Facts);
            Count(issuerFacts.Count > 0 ? "IssuerStatusEstablishedRestricted" : "IssuerStatusUnknown");

            var later = facts.Concat(earlier[s.SecurityId]).Distinct().Order().ToList();
            Count("SecuritiesWithLaterFact", bound && later.Count > 0 ? 1 : 0);
            Count("FactOnAssessmentDate", later.Contains(today) ? 1 : 0);
            var open = changes.Where(c => !c.Result.StartsWith(nameof(CorporateActionOutcome.InstrumentUnchanged), StringComparison.Ordinal)).ToList();
            var latest = was.GetProperty("LatestIdentityDateAfter").GetString()!;
            rows.Add(new
            {
                Label = label, SecurityId = s.SecurityId.ToString("D"), IdentityBound = bound, CurrentIdentityValid = false, HistoricalLaterFacts = later.Count,
                LatestIdentityDateBefore = latest, LatestIdentityDateAfter = facts.Count == 0 ? latest : Day(facts.Append(Date(latest)).Max()),
                BarriersResolved = changes.Except(open).Select(Describe), BarriersRemaining = open.Select(Describe), SecurityTerminations = terminations, Form25 = removals,
                AuthoritativeListingStatus = "Unknown", IssuerStatus = issuerFacts.Count > 0 ? statuses.First(x => x[0] == label)[2] : "Unknown", IssuerStatusReason = issuerReason, IssuerGate = gate,
                InstrumentStructure = was.GetProperty("InstrumentStructure").GetString(), ShariahGate = "Fail: qualified external approval pending", FinalEligibility = "Not eligible",
                EvidenceGaps = (bound ? "Identity continuity to today; a current listing source with venue mapping" : "An approved identity binding; then identity continuity and a listing source")
                    + (issuerFacts.Count > 0 ? "" : "; an issuer-status statement that also excludes every restricted status") + (open.Count > 0 ? "; the bodies or exhibits of the remaining event filings" : ""),
            });
        }

        Assert.Equal((55, 18), (rows.Count, blocked.Count));
        await WriteNewAsync("sec-event-assessment-1.json", new
        {
            Schema = "sec-event-assessment@1",
            Stage = "SEC-EVENT-AND-STATUS-CONTRACTS-1",
            Meaning = "Historical events and issuer status read from held SEC documents, for all 55 securities. A removal is about one exchange. No fact here is a current state, a Security Master change or a permission to trade.",
            Contracts = new[] { CorporateActionContract.ContractId, Form25Contract.ContractId, IssuerStatusContract.ContractId },
            SnapshotDigest = v1.ContentDigest, CutoffUtc = Iso(cutoff), Totals = counts, BlockedFilings = blocked, Records = rows,
        });
        output.WriteLine(JsonSerializer.Serialize(counts));

        async Task<string> ReadChangeAsync(SecurityId id, string form, string[] items, string accession, DateTime accepted)
        {
            string Retained(string reason) => CorporateActionOutcome.BarrierRetained + ": " + reason;
            var held = exhibits[accession].ToList();
            if (form != "8-K") { return Retained("FilingBodyNotHeld"); }
            var listed = held.Count == 0 ? [] : ExhibitType().Matches(Encoding.UTF8.GetString(await HeldAsync(held[0][7]))).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
            if (CorporateActionContract.FilingRefusal(items, listed, held.Select(h => h[5]).ToList()) is { } refusal) { return Retained(refusal); }

            var read = new List<string>();
            foreach (var h in held)
            {
                var text = Text(await HeldAsync(h[6]));
                var (kind, reason) = CharterAmendmentReader.Read(text);
                if (kind == CorporateActionKind.Unresolved) { return Retained(reason); }
                var stated = effective.GetValueOrDefault(accession);
                if (stated is not null) { Assert.Contains(stated[2], text, StringComparison.Ordinal); }
                var a = CorporateActionContract.Assess(new(id, kind, CorporateActionStage.Completed, InstrumentEffect.None, null, reason, stated is null ? null : Date(stated[1]), Evidence(accession, h[6], accepted)),
                    id, string.Empty, today, cutoff);
                if (a.Outcome != CorporateActionOutcome.InstrumentUnchanged) { return Retained(a.Reason + " (" + reason + ")"); }
                read.Add(reason + " effective " + stated![1]);
            }

            return CorporateActionOutcome.InstrumentUnchanged + ": " + string.Join(", ", read);
        }
    }

    private static string Describe(Change c) => $"{c.Filed} {c.Form} {string.Join(',', c.Items)} {c.Accession} | {c.Result}";

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@">\s*(EX-3\.[0-9A-Za-z.()]*)\s*<")]
    private static partial Regex ExhibitType();
}
