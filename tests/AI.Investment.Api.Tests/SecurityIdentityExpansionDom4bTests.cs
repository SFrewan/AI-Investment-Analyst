using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That DOM-4B expanded the identity base on evidence, and refused precisely where evidence ran out.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Twenty-five of forty-three symbols proved, and the eighteen refusals are the more
/// interesting half.</strong> Eight issuers file cover pages that carry no tagged class facts at all;
/// five state a symbol that is not the vendor's key; four are identified but not on both sides of
/// their events; one changes class between anchors. Each is a different fact about the evidence, and
/// collapsing them into "failed" would have thrown away what a later stage needs.
/// </para>
/// <para>
/// <strong>The five renames are the finding.</strong> BGDE.US, CLSDQ.US, DVLT.US, LGMK.US and
/// SNDA.US resolve to MIGI, CLSD, WISA, NXTD and CSU in the issuer's own dated filings. The vendor
/// key is the later name carried backwards over the whole series, which is what a survivor-keyed feed
/// does after a rename. SNDA/CSU is the case Stage F2 recorded as "the forensic example, left
/// forensic"; it is forensic no longer, and it is still refused, because a rename is not evidence
/// that two symbols denote one security.
/// </para>
/// </remarks>
public sealed class SecurityIdentityExpansionDom4bTests
{
    private const string EvidencePath = "declarations/security-identity-evidence-dom4b.json";
    private const string TargetPath = "declarations/security-identity-acquisition-dom4b.json";
    private const string Dom4aEvidencePath = "declarations/security-identity-evidence-dom4a.json";
    private const string CorpusPath = "declarations/split-candidate-corpus-2021-2026.json";
    private const string IdentityPath = "declarations/security-identity-sample400-2021-2026-v2.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    /// <summary>The closed outcome set DOM-4B §23 defines.</summary>
    private static readonly string[] Outcomes =
    [
        "IdentityProven",
        "PartiallyProvenSomeEvents",
        "InsufficientHistoricalValidity",
        "IssuerOnly",
        "AmbiguousInstrument",
        "ClassChangedAcrossAnchors",
        "SymbolChangedAcrossAnchors",
        "NoUsableTaggedFacts",
        "RequestFailed",
        "OtherExplicitRefusal",
    ];

    private static readonly string[] ProvenOutcomes = ["IdentityProven", "PartiallyProvenSomeEvents"];

    private static string Path_(string relative) =>
        Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement Read(string relative)
    {
        var path = Path_(relative);

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Claims() => [.. Read(EvidencePath).GetProperty("Claims").EnumerateArray()];

    private static List<JsonElement> Targets() => [.. Read(TargetPath).GetProperty("Targets").EnumerateArray()];

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    // ---- population ----------------------------------------------------------------------------

    /// <summary>
    /// The baseline is re-derived from the corpus and the evidence, not read from a prior report.
    /// </summary>
    /// <remarks>
    /// DOM-4A's report said "the remaining 54 eligible symbols", which described the population before
    /// its own canary ran. Recomputing it here is the check that stops a stale prose number becoming
    /// an execution count.
    /// </remarks>
    [Fact]
    public void The_pre_expansion_population_is_derived_from_evidence()
    {
        var corpus = Read(CorpusPath).GetProperty("Candidates").EnumerateArray()
            .Select(entry => (
                Symbol: entry.GetProperty("VendorSymbol").GetString()!,
                Event: Date(entry.GetProperty("EventDate").GetString()!)))
            .ToList();

        Assert.Equal(95, corpus.Count);

        // Resolved before DOM-4B: DOM-3A's standard, plus DOM-4A's dated intervals.
        var dom3a = Read(IdentityPath).GetProperty("Members").EnumerateArray()
            .Where(member => member.GetProperty("IdentityClass").GetString() == "issuer-stated-security-identity"
                && member.TryGetProperty("VendorSeriesEvidence", out var series)
                && series.ValueKind == JsonValueKind.Object
                && series.TryGetProperty("Value", out var value)
                && value.ValueKind == JsonValueKind.String)
            .Select(member => member.GetProperty("VendorSeriesEvidence").GetProperty("Value").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var dom4a = Read(Dom4aEvidencePath).GetProperty("Claims").EnumerateArray()
            .Where(claim => ProvenOutcomes.Contains(claim.GetProperty("Outcome").GetString()))
            .ToDictionary(
                claim => claim.GetProperty("VendorSymbol").GetString()!,
                claim => (
                    From: Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!),
                    To: Date(claim.GetProperty("IssuerStatedValidTo").GetString()!)),
                StringComparer.Ordinal);

        var resolved = corpus.Count(entry =>
            dom3a.Contains(entry.Symbol)
            || (dom4a.TryGetValue(entry.Symbol, out var interval)
                && entry.Event >= interval.From
                && entry.Event <= interval.To));

        var target = Read(TargetPath);

        Assert.Equal(33, resolved);
        Assert.Equal(resolved, target.GetProperty("BaselineResolvedCandidates").GetInt32());
        Assert.Equal(95 - resolved, target.GetProperty("BaselineUnresolvedCandidates").GetInt32());
        Assert.Equal(0, target.GetProperty("BaselineAmbiguousCandidates").GetInt32());

        // 43 eligible, not 54. The declaration must not carry the stale figure.
        Assert.Equal(43, target.GetProperty("EligibleSymbols").GetInt32());
        Assert.Equal(43, Targets().Count);
    }

    /// <summary>
    /// No symbol DOM-4A proved was requested again.
    /// </summary>
    /// <remarks>
    /// The intersection test DOM-4B §5 asks for, from both sides: a proven symbol appears in no
    /// DOM-4B target, and no DOM-4B claim carries one.
    /// </remarks>
    [Fact]
    public void Already_proven_dom4a_identities_were_never_requested_again()
    {
        var provenByDom4a = Read(Dom4aEvidencePath).GetProperty("Claims").EnumerateArray()
            .Where(claim => ProvenOutcomes.Contains(claim.GetProperty("Outcome").GetString()))
            .Select(claim => claim.GetProperty("VendorSymbol").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(11, provenByDom4a.Count);

        var networkTargets = Targets()
            .Select(target => target.GetProperty("VendorSymbol").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(provenByDom4a.Intersect(networkTargets, StringComparer.Ordinal));
        Assert.Empty(provenByDom4a.Intersect(
            Claims().Select(claim => claim.GetProperty("VendorSymbol").GetString()!),
            StringComparer.Ordinal));

        // The declaration also names them, so the exclusion is legible and not merely true.
        Assert.Equal(
            provenByDom4a,
            Read(TargetPath).GetProperty("Dom4aProvenSymbolsExcluded").EnumerateArray()
                .Select(value => value.GetString()!)
                .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The one reconsidered refusal carries a different request, not a repeat.
    /// </summary>
    [Fact]
    public void A_reconsidered_refusal_asks_something_new()
    {
        var aimd = Claims().Single(claim => claim.GetProperty("VendorSymbol").GetString() == "AIMD.US");

        var dom4aAccessions = Read(Dom4aEvidencePath).GetProperty("Claims").EnumerateArray()
            .Single(claim => claim.GetProperty("VendorSymbol").GetString() == "AIMD.US")
            .GetProperty("EvidenceDocuments").EnumerateArray()
            .Select(document => document.GetProperty("Accession").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var dom4bAccessions = aimd.GetProperty("EvidenceDocuments").EnumerateArray()
            .Select(document => document.GetProperty("Accession").GetString()!)
            .ToList();

        // Something genuinely new was asked.
        Assert.NotEmpty(dom4bAccessions.Except(dom4aAccessions, StringComparer.Ordinal));

        // And a document DOM-4A already held was reused rather than requested a second time.
        Assert.Contains(
            aimd.GetProperty("EvidenceDocuments").EnumerateArray(),
            document => document.GetProperty("ObjectWasAlreadyHeld").GetBoolean());
    }

    /// <summary>The four symbols with no CIK were excluded, and the exclusion is verified.</summary>
    [Fact]
    public void Symbols_without_an_evidence_backed_cik_are_excluded()
    {
        var blocked = Read(TargetPath).GetProperty("BlockedNoAuthorisedIssuerIdentity").EnumerateArray()
            .Select(value => value.GetString()!)
            .ToList();

        Assert.Equal(["AMZN.US", "GOOGL.US", "NVDA.US", "TSLA.US"], blocked.Order(StringComparer.Ordinal).ToList());

        // Verified from the declaration rather than asserted: no member matches them by either key.
        var members = Read(IdentityPath).GetProperty("Members").EnumerateArray().ToList();

        foreach (var symbol in blocked)
        {
            var bare = symbol[..^3];

            Assert.DoesNotContain(members, member =>
                (member.TryGetProperty("VendorSeriesEvidence", out var series)
                    && series.ValueKind == JsonValueKind.Object
                    && series.TryGetProperty("Value", out var vendor)
                    && vendor.ValueKind == JsonValueKind.String
                    && vendor.GetString() == symbol)
                || (member.TryGetProperty("SecurityIdentifierEvidence", out var identifier)
                    && identifier.ValueKind == JsonValueKind.Object
                    && identifier.TryGetProperty("Value", out var ticker)
                    && ticker.ValueKind == JsonValueKind.String
                    && ticker.GetString() == bare));
        }

        // And none of them was requested.
        Assert.Empty(blocked.Intersect(
            Claims().Select(claim => claim.GetProperty("VendorSymbol").GetString()!),
            StringComparer.Ordinal));
    }

    // ---- the two-anchor rule ---------------------------------------------------------------------

    /// <summary>Every outcome is in the closed set, and each refusal names a fact.</summary>
    [Fact]
    public void Every_outcome_is_in_the_closed_set_and_refusals_name_a_reason()
    {
        foreach (var claim in Claims())
        {
            var outcome = claim.GetProperty("Outcome").GetString()!;

            Assert.Contains(outcome, Outcomes);

            if (ProvenOutcomes.Contains(outcome))
            {
                continue;
            }

            // A refusal carries a note, no interval, and no instrument identity.
            Assert.NotEmpty(claim.GetProperty("Notes").EnumerateArray().ToList());
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("IssuerStatedValidFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("InstrumentIdentity").ValueKind);
            Assert.Equal(0, claim.GetProperty("ResolvedEventCount").GetInt32());

            // "OtherExplicitRefusal" is never generic: it carries the specific detail.
            if (outcome == "OtherExplicitRefusal")
            {
                Assert.NotEqual(JsonValueKind.Null, claim.GetProperty("RefusalDetail").ValueKind);
            }
        }
    }

    /// <summary>Both bounds are dated filings, and every counted event falls inside them.</summary>
    [Fact]
    public void Validity_is_two_dated_filings_and_covers_only_the_events_it_reaches()
    {
        foreach (var claim in Claims().Where(claim => ProvenOutcomes.Contains(claim.GetProperty("Outcome").GetString())))
        {
            var from = Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!);
            var to = Date(claim.GetProperty("IssuerStatedValidTo").GetString()!);

            Assert.True(from <= to);

            var filingDates = claim.GetProperty("EvidenceDocuments").EnumerateArray()
                .Select(document => Date(document.GetProperty("FilingDate").GetString()!))
                .ToList();

            Assert.Contains(from, filingDates);
            Assert.Contains(to, filingDates);

            var events = claim.GetProperty("SplitEventDates").EnumerateArray()
                .Select(value => Date(value.GetString()!))
                .ToList();

            var covered = claim.GetProperty("ResolvedEventDates").EnumerateArray()
                .Select(value => Date(value.GetString()!))
                .ToList();

            // Exactly the events inside the interval, and no others.
            Assert.Equal(events.Where(date => date >= from && date <= to).ToList(), covered);
            Assert.Equal(covered.Count, claim.GetProperty("ResolvedEventCount").GetInt32());

            // A fully proven symbol covers all of its events; a partial one covers some, never none.
            if (claim.GetProperty("Outcome").GetString() == "IdentityProven")
            {
                Assert.Equal(events.Count, covered.Count);
            }
            else
            {
                Assert.InRange(covered.Count, 1, events.Count - 1);
            }
        }
    }

    /// <summary>
    /// Anchors that disagree about the instrument are refused, never bridged.
    /// </summary>
    [Fact]
    public void Disagreeing_anchors_are_refused()
    {
        foreach (var claim in Claims())
        {
            var outcome = claim.GetProperty("Outcome").GetString()!;

            var stated = claim.GetProperty("EvidenceDocuments").EnumerateArray()
                .SelectMany(document => document.GetProperty("ClassesStated").EnumerateArray())
                .ToList();

            var bare = claim.GetProperty("VendorSymbol").GetString()![..^3];
            var matching = stated.Where(entry => entry.GetProperty("TradingSymbol").GetString() == bare).ToList();

            if (outcome == "ClassChangedAcrossAnchors")
            {
                // The refusal is real: the class carrying this symbol genuinely differs.
                var classes = matching
                    .Select(entry => entry.GetProperty("XbrlMember").GetString() + "|" + entry.GetProperty("Security12bTitle").GetString())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                Assert.True(classes.Count > 1, claim.GetProperty("VendorSymbol").GetString());
            }

            if (!ProvenOutcomes.Contains(outcome))
            {
                continue;
            }

            // An accepted symbol is stated by exactly one class, consistently, wherever it appears.
            var accepted = claim.GetProperty("InstrumentIdentity").GetProperty("XbrlClassMember").GetString();

            Assert.All(matching, entry => Assert.Equal(accepted, entry.GetProperty("XbrlMember").GetString()));
        }
    }

    /// <summary>
    /// A vendor key the issuer never stated is refused, and the issuer's own symbol is recorded.
    /// </summary>
    [Fact]
    public void A_vendor_key_the_issuer_never_stated_is_refused_and_named()
    {
        var renames = Claims()
            .Where(claim => claim.GetProperty("RefusalDetail").ValueKind != JsonValueKind.Null
                && claim.GetProperty("RefusalDetail").GetString() == "VendorSymbolNotIssuerStatedAtEvent")
            .ToList();

        Assert.Equal(5, renames.Count);

        foreach (var claim in renames)
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;
            var stated = claim.GetProperty("IssuerStatedSymbolAtAnchors").GetString()!;

            Assert.NotEmpty(stated);
            Assert.NotEqual(symbol[..^3], stated);

            // Every class fact in every anchor names that one symbol, and never the vendor key.
            var symbols = claim.GetProperty("EvidenceDocuments").EnumerateArray()
                .SelectMany(document => document.GetProperty("ClassesStated").EnumerateArray())
                .Select(entry => entry.GetProperty("TradingSymbol").GetString()!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            Assert.Equal([stated], symbols);

            // Nothing is asserted for it.
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("InstrumentIdentity").ValueKind);
        }

        // SNDA/CSU specifically: the case Stage F2 left forensic.
        var snda = renames.Single(claim => claim.GetProperty("VendorSymbol").GetString() == "SNDA.US");

        Assert.Equal("CSU", snda.GetProperty("IssuerStatedSymbolAtAnchors").GetString());
    }

    /// <summary>An untagged filing is refused rather than read out of its prose.</summary>
    [Fact]
    public void An_untagged_filing_is_never_read_by_guesswork()
    {
        foreach (var claim in Claims().Where(claim => claim.GetProperty("Outcome").GetString() == "NoUsableTaggedFacts"))
        {
            // Documents were obtained and none carried a class fact. Nothing was asserted anyway.
            Assert.All(
                claim.GetProperty("EvidenceDocuments").EnumerateArray(),
                document => Assert.Empty(document.GetProperty("ClassesStated").EnumerateArray()));

            Assert.Equal(JsonValueKind.Null, claim.GetProperty("InstrumentIdentity").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("IssuerStatedValidFrom").ValueKind);
        }
    }

    // ---- network -------------------------------------------------------------------------------

    /// <summary>Inside the sealed plan, inside the hard ceiling, and nothing retried.</summary>
    [Fact]
    public void Dispatches_stayed_inside_the_sealed_plan_and_nothing_was_retried()
    {
        var evidence = Read(EvidencePath);
        var target = Read(TargetPath);

        var ceiling = target.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        // The ceiling is the sum of the per-symbol plans, not a number beside them.
        Assert.Equal(
            ceiling,
            Targets().Sum(entry => entry.GetProperty("MaxDispatchesForSymbol").GetInt32()));

        Assert.Equal(180, target.GetProperty("HardSafetyCeiling").GetInt32());
        Assert.True(ceiling <= 180, "the sealed plan must fit the hard ceiling");

        Assert.Equal(ceiling, evidence.GetProperty("MaximumAuthorisedDispatches").GetInt32());
        Assert.InRange(evidence.GetProperty("ActualDispatches").GetInt32(), 0, ceiling);
        Assert.Equal(0, evidence.GetProperty("RetryCount").GetInt32());
        Assert.Equal(0, evidence.GetProperty("FailedResponses").GetInt32());
        Assert.True(evidence.GetProperty("StoragePreflightPassed").GetBoolean());
    }

    /// <summary>Every acquired document is external-durable and manifest-bound, once.</summary>
    [Fact]
    public void Every_acquired_document_is_external_durable_and_manifest_bound()
    {
        var manifest = Read(ManifestPath);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .GroupBy(entry => entry.GetProperty("Sha256").GetString()!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        foreach (var claim in Claims())
        {
            var documents = claim.GetProperty("SubmissionsDocuments").EnumerateArray()
                .Select(document => document.GetProperty("Sha256").GetString()!)
                .Concat(claim.GetProperty("EvidenceDocuments").EnumerateArray()
                    .Select(document => document.GetProperty("SourceDocumentSha256").GetString()!));

            foreach (var hash in documents)
            {
                Assert.True(held.ContainsKey(hash), hash);
                Assert.Single(held[hash]);
                Assert.Equal("ExternalDurable", held[hash][0].GetProperty("StorageClass").GetString());
            }
        }

        // Pinned to the value DOM-4B recorded, NOT the manifest's live digest. This assertion has
        // now been written and broken five stages running - DOM-3I, DOM-3J, DOM-4A, DOM-4B and here -
        // because "my after-digest is the manifest" is only true until the next stage acquires
        // anything. The chain is the invariant: DOM-4C asserts its own before against this after, and
        // its own after against the live manifest, and hands the same duty to its successor.
        Assert.Equal(
            "f71ce15b8f01f07e76742b555584dc3cdc45250a9a9d2f3a8d56800e92280dd0",
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestAfter").GetString());

        // The chain from DOM-4A holds.
        Assert.Equal(
            Read(Dom4aEvidencePath).GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestBefore").GetString());

        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
    }

    // ---- the paused recovery campaign --------------------------------------------------------------

    /// <summary>Twenty more lost originals came back and none was credited.</summary>
    [Fact]
    public void Incidentally_held_lost_originals_are_recorded_and_not_credited()
    {
        var evidence = Read(EvidencePath);

        Assert.Equal("PAUSED", evidence.GetProperty("RecoveryCampaignStatus").GetString());
        Assert.Equal(20, evidence.GetProperty("IncidentallyHeldLostOriginalCount").GetInt32());

        var lost = Read(LedgerPath).GetProperty("Entries").EnumerateArray()
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        // Each named hash really is a ledger hash, and really is still recorded as missing.
        foreach (var entry in evidence.GetProperty("IncidentallyHeldLostOriginals").EnumerateArray())
        {
            Assert.Contains(entry.GetProperty("Sha256").GetString()!, lost);
        }

        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            Read(LedgerPath).GetProperty("LossLedgerDigest").GetString());

        // The category remainders DOM-3J left are untouched.
        var categories = Read("declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json")
            .GetProperty("StillMissingByCategory").EnumerateArray()
            .ToDictionary(row => row.GetProperty("Category").GetString()!, row => row.GetProperty("StillMissing").GetInt32(), StringComparer.Ordinal);

        Assert.Equal(755, categories["sec-edgar/CompanyProfile"]);
        Assert.Equal(1291, categories.Values.Sum());
    }

    /// <summary>The evidence digest reproduces, and nothing leaks.</summary>
    [Fact]
    public void The_evidence_digest_reproduces_and_nothing_leaks()
    {
        var evidence = Read(EvidencePath);

        var ordered = evidence.GetProperty("Claims").EnumerateArray()
            .OrderBy(claim => claim.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("dom4b-identity-evidence@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var from = ordered[index].GetProperty("IssuerStatedValidFrom");
            var to = ordered[index].GetProperty("IssuerStatedValidTo");

            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(from.ValueKind == JsonValueKind.Null ? string.Empty : from.GetString()).Append('\t')
                .Append(to.ValueKind == JsonValueKind.Null ? string.Empty : to.GetString()).Append('\t')
                .Append(ordered[index].GetProperty("ResolvedEventCount").GetInt32().ToString(CultureInfo.InvariantCulture));

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            evidence.GetProperty("DOM4BIdentityEvidenceDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

        foreach (var relative in new[] { EvidencePath, TargetPath, CorpusPath, ManifestPath })
        {
            var text = File.ReadAllText(Path_(relative));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
        }
    }

    /// <summary>The sealed corpus is the 95, and its digest reproduces.</summary>
    [Fact]
    public void The_split_candidate_corpus_is_ninety_five_and_reproduces()
    {
        var corpus = Read(CorpusPath);
        var candidates = corpus.GetProperty("Candidates").EnumerateArray().ToList();

        Assert.Equal(95, candidates.Count);
        Assert.Equal(95, corpus.GetProperty("CandidateCount").GetInt32());
        Assert.Equal(
            73,
            candidates.Select(entry => entry.GetProperty("VendorSymbol").GetString()!).Distinct(StringComparer.Ordinal).Count());

        var ordered = candidates
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ThenBy(entry => entry.GetProperty("EventDate").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("split-candidate-corpus@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("EventDate").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("VendorRatio").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            corpus.GetProperty("SplitCandidateCorpusDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());
    }
}
